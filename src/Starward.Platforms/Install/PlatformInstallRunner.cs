using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Starward.Platforms.Install;

/// <summary>
/// Unified resumable multi-platform downloader, MD5 verifier, and archive extractor.
/// Supports HTTP Range resume (.part files), multi-CDN failover, concurrent file workers,
/// skip-if-verified incremental update/repair, and version marker persistence.
/// </summary>
public sealed class PlatformInstallRunner
{
    public const string VersionMarkerFile = "starward-platform-version.json";
    public const string PredownloadMarkerFile = "starward-platform-predownload.json";

    private readonly HttpClient _httpClient;
    private readonly ILogger<PlatformInstallRunner> _logger;

    public PlatformInstallRunner(HttpClient httpClient, ILogger<PlatformInstallRunner> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task ExecuteAsync(
        PlatformInstallPlan plan,
        string installDirectory,
        IProgress<PlatformInstallProgress>? progress = null,
        int maxConcurrency = 4,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            throw new ArgumentException("Install directory is required.", nameof(installDirectory));
        }

        Directory.CreateDirectory(installDirectory);
        string effectiveRoot = plan.IsPredownload
            ? (plan.Mode == PlatformInstallMode.ArchiveParts
                ? Path.Combine(installDirectory, "Diffs")
                : Path.Combine(installDirectory, ".starward_predownload", plan.TargetVersion))
            : installDirectory;
        Directory.CreateDirectory(effectiveRoot);
        string stagingDir = plan.IsPredownload && plan.Mode == PlatformInstallMode.ArchiveParts
            ? effectiveRoot
            : Path.Combine(effectiveRoot, ".starward_dl_cache");
        if (plan.Mode == PlatformInstallMode.ArchiveParts)
        {
            Directory.CreateDirectory(stagingDir);
        }

        long totalBytes = plan.TotalBytes;
        int totalFiles = plan.Items.Count;
        long completedBytes = 0;
        int completedFiles = 0;
        var speedWatch = Stopwatch.StartNew();
        long bytesSinceLastTick = 0;
        double currentSpeed = 0;
        long lastReportMs = 0;

        void Report(PlatformInstallPhase phase, string text, bool force = false)
        {
            if (progress is null) return;
            long nowMs = speedWatch.ElapsedMilliseconds;
            if (!force && nowMs - lastReportMs < 150) return;
            double dt = Math.Max(0.15, (nowMs - lastReportMs) / 1000.0);
            long delta = Interlocked.Exchange(ref bytesSinceLastTick, 0);
            currentSpeed = force ? currentSpeed : (currentSpeed * 0.6 + (delta / dt) * 0.4);
            lastReportMs = nowMs;
            progress.Report(new PlatformInstallProgress(
                phase,
                Interlocked.Read(ref completedBytes),
                totalBytes,
                Volatile.Read(ref completedFiles),
                totalFiles,
                currentSpeed,
                text));
        }

        Report(PlatformInstallPhase.Preparing, $"准备下载 {plan.GameName} v{plan.TargetVersion}（共 {totalFiles} 个文件）...", force: true);

        using var semaphore = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 8));
        var downloadedArchives = new List<string>();
        var archiveLock = new object();

        var tasks = plan.Items.Select(async item =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string destPath = plan.Mode == PlatformInstallMode.ArchiveParts
                    ? Path.Combine(stagingDir, Path.GetFileName(item.RelativePath))
                    : Path.GetFullPath(Path.Combine(effectiveRoot, item.RelativePath.Replace('/', Path.DirectorySeparatorChar)));

                // Prevent path traversal outside target root
                string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(effectiveRoot)) + Path.DirectorySeparatorChar;
                if (!destPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Unsafe target path: {item.RelativePath}");
                }

                string? parentDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                // Skip if file already exists and matches size & MD5
                if (await IsFileValidAsync(destPath, item.Size, item.Md5, cancellationToken).ConfigureAwait(false))
                {
                    Interlocked.Add(ref completedBytes, Math.Max(0, item.Size));
                    Interlocked.Increment(ref completedFiles);
                    Report(PlatformInstallPhase.Verifying, $"已校验跳过：{item.RelativePath}");
                    if (plan.Mode == PlatformInstallMode.ArchiveParts)
                    {
                        lock (archiveLock) downloadedArchives.Add(destPath);
                    }
                    return;
                }

                string downloadPath = item.IsSingleEntryZip ? destPath + ".zip.tmp" : destPath;
                await DownloadWithFailoverAsync(item, downloadPath, readBytes =>
                {
                    Interlocked.Add(ref completedBytes, readBytes);
                    Interlocked.Add(ref bytesSinceLastTick, readBytes);
                    Report(PlatformInstallPhase.Downloading, $"正在下载：{item.RelativePath}");
                }, cancellationToken).ConfigureAwait(false);

                if (item.IsSingleEntryZip)
                {
                    if (!string.IsNullOrWhiteSpace(item.ZipMd5))
                    {
                        string actualZipMd5 = await ComputeMd5Async(downloadPath, cancellationToken).ConfigureAwait(false);
                        if (!string.Equals(actualZipMd5, item.ZipMd5, StringComparison.OrdinalIgnoreCase))
                        {
                            File.Delete(downloadPath);
                            throw new InvalidDataException($"Zip MD5 mismatch for {item.RelativePath}: expected {item.ZipMd5}, actual {actualZipMd5}");
                        }
                    }
                    await Task.Run(() =>
                    {
                        using var archive = ZipFile.OpenRead(downloadPath);
                        var entry = archive.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Name))
                            ?? throw new InvalidDataException($"Empty zip archive for {item.RelativePath}");
                        entry.ExtractToFile(destPath, overwrite: true);
                    }, cancellationToken).ConfigureAwait(false);
                    try { File.Delete(downloadPath); } catch { }
                }

                if (!string.IsNullOrWhiteSpace(item.Md5))
                {
                    string actualMd5 = await ComputeMd5Async(destPath, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(actualMd5, item.Md5, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(destPath);
                        throw new InvalidDataException($"MD5 mismatch for {item.RelativePath}: expected {item.Md5}, actual {actualMd5}");
                    }
                }

                Interlocked.Increment(ref completedFiles);
                Report(PlatformInstallPhase.Downloading, $"已完成：{item.RelativePath}");

                if (plan.Mode == PlatformInstallMode.ArchiveParts)
                {
                    lock (archiveLock) downloadedArchives.Add(destPath);
                }
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (plan.Mode == PlatformInstallMode.ArchiveParts && !plan.IsPredownload && downloadedArchives.Count > 0)
        {
            Report(PlatformInstallPhase.Extracting, "正在解压安装包...", force: true);
            foreach (string archivePath in downloadedArchives.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Run(() => ZipFile.ExtractToDirectory(archivePath, effectiveRoot, overwriteFiles: true), cancellationToken).ConfigureAwait(false);
                }
            }
            try
            {
                Directory.Delete(stagingDir, recursive: true);
            }
            catch { }
        }

        if (plan.IsPredownload)
        {
            await WritePredownloadMarkerAsync(installDirectory, plan.GameId.Id, plan.TargetVersion, effectiveRoot, cancellationToken).ConfigureAwait(false);
            Report(PlatformInstallPhase.Completed, $"预下载完成：{plan.GameName} v{plan.TargetVersion}", force: true);
        }
        else
        {
            await WriteVersionMarkerAsync(installDirectory, plan.GameId.Id, plan.TargetVersion, cancellationToken).ConfigureAwait(false);
            try
            {
                string preMarker = Path.Combine(installDirectory, PredownloadMarkerFile);
                if (File.Exists(preMarker)) File.Delete(preMarker);
            }
            catch { }
            Report(PlatformInstallPhase.Completed, $"安装完成：{plan.GameName} v{plan.TargetVersion}", force: true);
        }
    }

    private async Task DownloadWithFailoverAsync(
        PlatformDownloadItem item,
        string destPath,
        Action<long> onBytesRead,
        CancellationToken cancellationToken)
    {
        var urls = new List<string> { item.PrimaryUrl };
        foreach (var b in item.BackupUrls)
        {
            if (!string.IsNullOrWhiteSpace(b) && !urls.Contains(b, StringComparer.OrdinalIgnoreCase))
            {
                urls.Add(b);
            }
        }

        string partPath = destPath + ".part";
        Exception? lastError = null;

        foreach (string url in urls)
        {
            try
            {
                long existingLength = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                if (item.Size > 0 && existingLength > item.Size)
                {
                    File.Delete(partPath);
                    existingLength = 0;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (existingLength > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(existingLength, null);
                }

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingLength > 0)
                {
                    File.Delete(partPath);
                    existingLength = 0;
                    using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
                    using var retryResp = await _httpClient.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    retryResp.EnsureSuccessStatusCode();
                    await StreamToFileAsync(retryResp, partPath, append: false, onBytesRead, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                    bool append = existingLength > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                    if (append)
                    {
                        onBytesRead(existingLength);
                    }
                    await StreamToFileAsync(response, partPath, append, onBytesRead, cancellationToken).ConfigureAwait(false);
                }

                File.Move(partPath, destPath, overwrite: true);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _logger.LogWarning(ex, "Download failed from {Url}, trying fallback if available.", url);
            }
        }

        throw lastError ?? new HttpRequestException($"Failed to download {item.RelativePath}");
    }

    private static async Task StreamToFileAsync(
        HttpResponseMessage response,
        string partPath,
        bool append,
        Action<long> onBytesRead,
        CancellationToken cancellationToken)
    {
        await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var fileStream = new FileStream(
            partPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            useAsync: true);

        byte[] buffer = new byte[128 * 1024];
        int read;
        while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            onBytesRead(read);
        }
    }

    private static async Task<bool> IsFileValidAsync(string path, long expectedSize, string? expectedMd5, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        var fi = new FileInfo(path);
        if (expectedSize > 0 && fi.Length != expectedSize)
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(expectedMd5))
        {
            string actual = await ComputeMd5Async(path, cancellationToken).ConfigureAwait(false);
            return string.Equals(actual, expectedMd5, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private static async Task<string> ComputeMd5Async(string path, CancellationToken cancellationToken)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        byte[] hash = await MD5.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task WriteVersionMarkerAsync(string installDir, string gameId, string version, CancellationToken cancellationToken = default)
    {
        var marker = new VersionMarker(gameId, version, DateTimeOffset.UtcNow);
        string path = Path.Combine(installDir, VersionMarkerFile);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(marker), cancellationToken).ConfigureAwait(false);
    }

    public static Version? ReadVersionMarker(string installDir)
    {
        string path = Path.Combine(installDir, VersionMarkerFile);
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            var marker = JsonSerializer.Deserialize<VersionMarker>(File.ReadAllText(path));
            if (BasePlatformClient.TryParseLooseVersion(marker?.Version, out var parsed))
            {
                return parsed;
            }
        }
        catch { }
        return null;
    }

    public static async Task WritePredownloadMarkerAsync(string installDir, string gameId, string version, string stagingDir, CancellationToken cancellationToken = default)
    {
        var marker = new PredownloadMarker(gameId, version, stagingDir, DateTimeOffset.UtcNow);
        string path = Path.Combine(installDir, PredownloadMarkerFile);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(marker), cancellationToken).ConfigureAwait(false);
    }

    public static Version? ReadPredownloadVersionMarker(string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir))
        {
            return null;
        }
        string path = Path.Combine(installDir, PredownloadMarkerFile);
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            var marker = JsonSerializer.Deserialize<PredownloadMarker>(File.ReadAllText(path));
            if (BasePlatformClient.TryParseLooseVersion(marker?.Version, out var parsed))
            {
                return parsed;
            }
        }
        catch { }
        return null;
    }

    private sealed record PredownloadMarker(string GameId, string Version, string StagingDir, DateTimeOffset CompletedAtUtc);

    private sealed record VersionMarker(string GameId, string Version, DateTimeOffset UpdatedAt);
}
