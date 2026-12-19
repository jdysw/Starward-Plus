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
public sealed partial class PlatformInstallRunner
{
    public const string VersionMarkerFile = "starward-platform-version.json";
    public const string PredownloadMarkerFile = "starward-platform-predownload.json";
    public const string ManifestCacheFile = "starward-platform-manifest.json";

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
        CancellationToken cancellationToken = default,
        bool forceFullMd5Verify = false,
        IReadOnlyDictionary<string, (long Size, string? Md5)>? baselineManifest = null)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            throw new ArgumentException("Install directory is required.", nameof(installDirectory));
        }

        Directory.CreateDirectory(installDirectory);
        string effectiveRoot = plan.IsPredownload
            ? GetPredownloadPath(installDirectory, plan)
            : installDirectory;
        Directory.CreateDirectory(effectiveRoot);
        string stagingDir = plan.IsPredownload && plan.Mode == PlatformInstallMode.ArchiveParts
            ? effectiveRoot
            : Path.Combine(effectiveRoot, ".starward_dl_cache");
        if (plan.Mode == PlatformInstallMode.ArchiveParts)
        {
            Directory.CreateDirectory(stagingDir);
        }

        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(effectiveRoot)) + Path.DirectorySeparatorChar;
        var speedWatch = Stopwatch.StartNew();
        long bytesSinceLastTick = 0;
        double currentSpeed = 0;
        long lastReportMs = 0;
        long completedBytes = 0;
        int completedFiles = 0;
        long totalBytes = plan.TotalBytes;
        int totalFiles = plan.Items.Count;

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

        Report(PlatformInstallPhase.Preparing, $"正在对比资源清单 {plan.GameName} v{plan.TargetVersion}...", force: true);

        // Build fast O(1) incremental diff map from cached manifest + provider baseline manifest
        var knownManifest = new Dictionary<string, (long Size, string? Md5)>(StringComparer.OrdinalIgnoreCase);
        if (!forceFullMd5Verify && plan.Mode == PlatformInstallMode.FileManifest && !plan.IsPredownload)
        {
            if (baselineManifest is not null)
            {
                foreach (var kv in baselineManifest)
                {
                    knownManifest[kv.Key.Replace('\\', '/').TrimStart('/')] = kv.Value;
                }
            }
            if (ReadManifestCache(installDirectory) is { } cached)
            {
                foreach (var kv in cached)
                {
                    knownManifest[kv.Key] = (kv.Value.Size, kv.Value.Md5);
                }
            }
        }

        // Pre-resolve destinations & filter out O(1)-verified unchanged files
        var itemsToProcess = new List<(PlatformDownloadItem Item, string DestPath)>(plan.Items.Count);
        var downloadedArchives = new List<string>();
        var archiveLock = new object();

        foreach (var item in plan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destPath = plan.Mode == PlatformInstallMode.ArchiveParts
                ? Path.Combine(stagingDir, Path.GetFileName(item.RelativePath))
                : Path.GetFullPath(Path.Combine(effectiveRoot, item.RelativePath.Replace('/', Path.DirectorySeparatorChar)));

            if (!destPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Unsafe target path: {item.RelativePath}");
            }

            string normalizedRel = item.RelativePath.Replace('\\', '/').TrimStart('/');
            if (!forceFullMd5Verify
                && plan.Mode == PlatformInstallMode.FileManifest
                && !plan.IsPredownload
                && knownManifest.TryGetValue(normalizedRel, out var prev)
                && prev.Size == item.Size
                && !string.IsNullOrWhiteSpace(item.Md5)
                && string.Equals(prev.Md5, item.Md5, StringComparison.OrdinalIgnoreCase)
                && File.Exists(destPath)
                && new FileInfo(destPath).Length == item.Size)
            {
                // Unchanged in manifest & size matches on disk -> instant O(1) skip
                continue;
            }

            itemsToProcess.Add((item, destPath));
        }

        // For repair or files without manifest history, run a parallel verify pass first so download bar shows ONLY bytes to download
        var itemsToDownload = new List<(PlatformDownloadItem Item, string DestPath)>();
        if (plan.Mode == PlatformInstallMode.FileManifest && itemsToProcess.Count > 0)
        {
            long verifyTotal = itemsToProcess.Sum(x => Math.Max(0, x.Item.Size));
            totalBytes = verifyTotal;
            totalFiles = itemsToProcess.Count;
            completedBytes = 0;
            completedFiles = 0;

            var downloadBag = new System.Collections.Concurrent.ConcurrentBag<(PlatformDownloadItem Item, string DestPath)>();
            int verifyWorkers = Math.Clamp(Environment.ProcessorCount, 4, 8);
            using var verifySem = new SemaphoreSlim(verifyWorkers);
            var verifyTasks = itemsToProcess.Select(async pair =>
            {
                await verifySem.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (await IsFileValidAsync(pair.DestPath, pair.Item.Size, pair.Item.Md5, cancellationToken).ConfigureAwait(false))
                    {
                        Interlocked.Add(ref completedBytes, Math.Max(0, pair.Item.Size));
                        Interlocked.Increment(ref completedFiles);
                        Report(PlatformInstallPhase.Verifying, $"已校验：{pair.Item.RelativePath}");
                    }
                    else
                    {
                        downloadBag.Add(pair);
                    }
                }
                finally
                {
                    verifySem.Release();
                }
            });
            await Task.WhenAll(verifyTasks).ConfigureAwait(false);
            itemsToDownload.AddRange(downloadBag);
        }
        else
        {
            itemsToDownload.AddRange(itemsToProcess);
        }

        // Reset counters to show ONLY the real incremental download bytes
        totalBytes = itemsToDownload.Sum(x => Math.Max(0, x.Item.Size));
        totalFiles = itemsToDownload.Count;
        completedBytes = 0;
        completedFiles = 0;
        bytesSinceLastTick = 0;
        currentSpeed = 0;
        lastReportMs = speedWatch.ElapsedMilliseconds;

        if (totalFiles > 0)
        {
            Report(PlatformInstallPhase.Downloading, $"准备下载 {plan.GameName} v{plan.TargetVersion}（增量 {totalFiles} 个文件）...", force: true);
        }

        using var semaphore = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 8));

        var tasks = itemsToDownload.Select(async pair =>
        {
            var (item, destPath) = pair;
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string? parentDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                // Skip if archive part already exists and matches size & MD5
                if (plan.Mode == PlatformInstallMode.ArchiveParts
                    && await IsFileValidAsync(destPath, item.Size, item.Md5, cancellationToken).ConfigureAwait(false))
                {
                    Interlocked.Add(ref completedBytes, Math.Max(0, item.Size));
                    Interlocked.Increment(ref completedFiles);
                    Report(PlatformInstallPhase.Verifying, $"已校验跳过：{item.RelativePath}");
                    lock (archiveLock) downloadedArchives.Add(destPath);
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

                if (item.SourceRange is null && !string.IsNullOrWhiteSpace(item.Md5))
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
            if (plan.Mode == PlatformInstallMode.FileManifest)
            {
                await WriteManifestCacheAsync(installDirectory, plan.Items, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                string preMarker = Path.Combine(installDirectory, PredownloadMarkerFile);
                if (File.Exists(preMarker)) File.Delete(preMarker);
            }
            catch { }
            Report(PlatformInstallPhase.Completed, $"安装完成：{plan.GameName} v{plan.TargetVersion}", force: true);
        }
    }
}
