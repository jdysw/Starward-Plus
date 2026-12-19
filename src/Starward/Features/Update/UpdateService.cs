using Microsoft.Extensions.Logging;
using NuGet.Versioning;
using Polly;
using Polly.Retry;
using Starward.Setup.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.Update;

internal class UpdateService
{

    private readonly ILogger<UpdateService> _logger;

    private readonly HttpClient _httpClient;

    private readonly ReleaseClient _releaseClient;

    private readonly ResiliencePipeline _polly;


    public UpdateService(ILogger<UpdateService> logger, HttpClient httpClient, ReleaseClient releaseClient)
    {
        _logger = logger;
        _httpClient = httpClient;
        _releaseClient = releaseClient;
        _polly = new ResiliencePipelineBuilder().AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 5,
            BackoffType = DelayBackoffType.Linear
        }).Build();
    }



    private string _targetPath;

    private string _updateCacheFolder;

    private ReleaseManifest _releaseManifest;

    private ConcurrentDictionary<string, string> _currentVersionFilesHash;



    public static bool UpdateFinished { get; private set; }

    public string? PendingApplyScriptPath { get; private set; }

    public UpdateState State { get; private set; }

    public long Progress_TotalBytes { get; private set; }

    private long _progress_DownloadBytes;
    public long Progress_DownloadBytes => _progress_DownloadBytes;

    public string? ErrorMessage { get; private set; }



    private bool _isUpdating;

    private CancellationTokenSource? _cancellationTokenSource;



    public async Task<ReleaseInfoDetail?> CheckUpdateAsync(bool disableIgnore = false)
    {
        if (AppConfig.IsScoopManaged)
        {
            _logger.LogInformation("Managed by Scoop; skipping built-in self-update check.");
            return null;
        }
        _ = NuGetVersion.TryParse(AppConfig.AppVersion, out var currentVersion);
        _ = NuGetVersion.TryParse(AppConfig.IgnoreVersion, out var ignoreVersion);
        var release = await GetLatestVersionAsync();
        _logger.LogInformation("Current version: {currentVersion}, latest version: {latestVersion}, ignore version: {ignoreVersion}.", AppConfig.AppVersion, release?.Version, ignoreVersion);
        _ = NuGetVersion.TryParse(release?.Version, out var newVersion);
        if (newVersion! > currentVersion!)
        {
            if (disableIgnore || newVersion! > ignoreVersion!)
            {
                return release;
            }
        }
        return null;
    }



    public async Task<ReleaseInfoDetail> GetLatestVersionAsync(CancellationToken cancellation = default)
    {
        string owner = ReleaseClient.GithubOwner;
        string repo = ReleaseClient.GithubRepo;
        bool isPreview = AppConfig.EnablePreviewRelease;
        string manifestFile = isPreview ? "latest-preview.json" : "latest.json";

        string[] rawMetadataUrls =
        [
            $"https://raw.githubusercontent.com/{owner}/{repo}/main/update/{manifestFile}",
            $"https://github.com/{owner}/{repo}/releases/latest/download/{manifestFile}",
        ];

        Exception? lastException = null;
        foreach (string rawUrl in rawMetadataUrls)
        {
            var candidates = GitHubProxyHelper.BuildCandidateUrls(rawUrl, AppConfig.EnableGitHubProxy, AppConfig.GitHubProxyUrl);
            foreach (string url in candidates)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    var detail = await _releaseClient.GetReleaseInfoDetailFromUrlAsync(url, cts.Token);
                    if (!string.IsNullOrWhiteSpace(detail.Version))
                    {
                        detail.Architecture = detail.Architecture == default ? RuntimeInformation.ProcessArchitecture : detail.Architecture;
                        detail.InstallType = InstallType.Portable;
                        return detail;
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    _logger.LogWarning(ex, "Fetch update metadata failed: {url}", url);
                }
            }
        }

        // Fallback to GitHub Releases API when update/latest.json is unavailable
        try
        {
            var releases = await _releaseClient.GetGithubReleaseAsync(1, 10, cancellation);
            var matched = releases.FirstOrDefault(r => !r.Draft && (isPreview || !r.Prerelease));
            if (matched is not null)
            {
                var detail = ConvertGithubReleaseToDetail(matched);
                if (detail is not null)
                {
                    return detail;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lastException = ex;
            _logger.LogWarning(ex, "Fallback to GitHub Releases API failed.");
        }

        throw lastException ?? new HttpRequestException("Failed to fetch latest release info from GitHub.");
    }



    private static ReleaseInfoDetail? ConvertGithubReleaseToDetail(Starward.Setup.Core.Github.GithubRelease release)
    {
        string version = (release.TagName ?? release.Name ?? "").Trim().TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }
        string archToken = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "win-arm64",
            _ => "win-x64",
        };
        var asset = release.Assets?.FirstOrDefault(a =>
            a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            && a.Name.Contains(archToken, StringComparison.OrdinalIgnoreCase))
            ?? release.Assets?.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

        string? sha256 = null;
        if (!string.IsNullOrWhiteSpace(release.Body))
        {
            var match = System.Text.RegularExpressions.Regex.Match(release.Body, @"\b([a-fA-F0-9]{64})\b");
            if (match.Success)
            {
                sha256 = match.Groups[1].Value.ToLowerInvariant();
            }
        }

        return new ReleaseInfoDetail
        {
            Version = version,
            Tag = release.TagName,
            Prerelease = release.Prerelease,
            Architecture = RuntimeInformation.ProcessArchitecture,
            InstallType = InstallType.Portable,
            BuildTime = release.PublishedAt != default ? release.PublishedAt : release.CreatedAt,
            DisableAutoUpdate = asset is null,
            ReleaseUrl = release.HtmlUrl,
            ReleaseNotes = release.Body,
            PackageUrl = asset?.BrowserDownloadUrl ?? "",
            PackageSize = asset?.Size ?? 0,
            PackageHash = sha256 ?? "",
        };
    }



    public async Task StartUpdateAsync(ReleaseInfoDetail release)
    {
        if (_isUpdating || UpdateFinished)
        {
            State = UpdateFinished ? UpdateState.Finish : State;
            return;
        }
        try
        {
            ClearState();
            _isUpdating = true;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = new CancellationTokenSource();
            State = UpdateState.Pending;
            if (AppConfig.IsScoopManaged)
            {
                ErrorMessage = "当前为 Scoop 托管安装，请运行 scoop update starward-plus 更新，避免影响 Scoop 持久化目录。";
                State = UpdateState.NotSupport;
                return;
            }
            if (!AppConfig.IsPortable)
            {
                // 无法自动更新
                ErrorMessage = Lang.UpdateService_CannotUpdateAutomatically;
                State = UpdateState.NotSupport;
                return;
            }
            await StartInternalAsync(release, _cancellationTokenSource.Token);
            if (State is UpdateState.Finish)
            {
                UpdateFinished = true;
            }
            else if (State is not UpdateState.Finish and not UpdateState.Error)
            {
                _logger.LogWarning("Update stopped with unexpected state: {state}", State);
                State = UpdateState.Stop;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Start update");
            State = UpdateState.Error;
            ErrorMessage = ex.Message;
        }
        finally
        {
            _isUpdating = false;
        }
    }



    private async Task StartInternalAsync(ReleaseInfoDetail release, CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(release.ManifestUrl) && !string.IsNullOrWhiteSpace(release.PackageUrl))
            {
                await UpdateFromZipPackageAsync(release, cancellationToken);
                return;
            }
            string manifestUrl = release.ManifestUrl;
            if (release.Diffs?.TryGetValue(AppConfig.AppVersion, out var diff) ?? false)
            {
                manifestUrl = diff.ManifestUrl;
            }
            var manifest = await _releaseClient.GetReleaseManifestAsync(manifestUrl, cancellationToken);
            string targetPath = Path.GetDirectoryName(AppConfig.StarwardPortableLauncherExecutePath) ?? AppContext.BaseDirectory;
            await PrepareForUpdateAsync(manifest, targetPath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Update Starward canceled");
            State = UpdateState.Stop;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Start update internal");
            State = UpdateState.Error;
            ErrorMessage = ex.Message;
        }
    }



    private async Task UpdateFromZipPackageAsync(ReleaseInfoDetail release, CancellationToken cancellationToken)
    {
        _updateCacheFolder = Path.Combine(AppConfig.CacheFolder, "update");
        Directory.CreateDirectory(_updateCacheFolder);

        string safeVersion = string.Concat(release.Version.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string zipPath = Path.Combine(_updateCacheFolder, $"StarwardPlus-{safeVersion}.zip");
        string stageFolder = Path.Combine(_updateCacheFolder, $"stage-{safeVersion}");
        string targetFolder = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        State = UpdateState.Downloading;
        await DownloadZipWithProxyFallbackAsync(release.PackageUrl, zipPath, release.PackageSize, release.PackageHash, cancellationToken);

        State = UpdateState.Pending;
        if (Directory.Exists(stageFolder))
        {
            Directory.Delete(stageFolder, true);
        }
        Directory.CreateDirectory(stageFolder);
        await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, stageFolder, true), cancellationToken);

        // Protect user config, data, cache, and Scoop metadata from ever being overwritten
        string[] protectedEntries =
        [
            "config.ini",
            "Data",
            "Cache",
            ".scoop",
            "scoop-install.json",
            "scoop-manifest.json",
            "install.json",
            "manifest.json",
        ];
        foreach (string entry in protectedEntries)
        {
            string entryPath = Path.Combine(stageFolder, entry);
            if (File.Exists(entryPath))
            {
                File.Delete(entryPath);
            }
            else if (Directory.Exists(entryPath))
            {
                Directory.Delete(entryPath, true);
            }
        }

        string exePath = Environment.ProcessPath ?? Path.Combine(targetFolder, "Starward.exe");
        string scriptPath = Path.Combine(_updateCacheFolder, "apply-update.ps1");
        string scriptContent = BuildApplyUpdateScript(Environment.ProcessId, stageFolder, targetFolder, zipPath, exePath);
        await File.WriteAllTextAsync(scriptPath, scriptContent, new System.Text.UTF8Encoding(true), cancellationToken);

        PendingApplyScriptPath = scriptPath;
        State = UpdateState.Finish;
        _logger.LogInformation("Portable zip update staged successfully at {stageFolder}", stageFolder);
    }



    private async Task DownloadZipWithProxyFallbackAsync(string rawUrl, string zipPath, long expectedSize, string? expectedSha256, CancellationToken cancellationToken)
    {
        if (File.Exists(zipPath) && !string.IsNullOrWhiteSpace(expectedSha256))
        {
            using var existingFs = File.OpenRead(zipPath);
            var existingHash = await SHA256.HashDataAsync(existingFs, cancellationToken);
            if (string.Equals(Convert.ToHexStringLower(existingHash), expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                Progress_TotalBytes = existingFs.Length;
                _progress_DownloadBytes = existingFs.Length;
                return;
            }
        }

        var candidates = GitHubProxyHelper.BuildCandidateUrls(rawUrl, AppConfig.EnableGitHubProxy, AppConfig.GitHubProxyUrl);
        Exception? lastException = null;

        foreach (string url in candidates)
        {
            try
            {
                _logger.LogInformation("Downloading Starward+ update package from {url}", url);
                _progress_DownloadBytes = 0;
                Progress_TotalBytes = expectedSize;

                using var request = new HttpRequestMessage(HttpMethod.Get, url) { VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher };
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                if (response.Content.Headers.ContentLength is long contentLength && contentLength > 0)
                {
                    Progress_TotalBytes = contentLength;
                }

                string tempPath = zipPath + ".downloading";
                using (var hs = await response.Content.ReadAsStreamAsync(cancellationToken))
                using (var fs = File.Open(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[1 << 16];
                    int read;
                    while ((read = await hs.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        Interlocked.Add(ref _progress_DownloadBytes, read);
                    }
                    await fs.FlushAsync(cancellationToken);
                }

                if (!string.IsNullOrWhiteSpace(expectedSha256))
                {
                    using var verifyFs = File.OpenRead(tempPath);
                    var hash = await SHA256.HashDataAsync(verifyFs, cancellationToken);
                    if (!string.Equals(Convert.ToHexStringLower(hash), expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        verifyFs.Dispose();
                        File.Delete(tempPath);
                        throw new Exception($"SHA256 checksum mismatch for downloaded package from {url}");
                    }
                }

                File.Move(tempPath, zipPath, true);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                _logger.LogWarning(ex, "Download Starward+ update package failed from {url}", url);
            }
        }

        throw lastException ?? new HttpRequestException("Failed to download update package from all candidate URLs.");
    }



    private static string BuildApplyUpdateScript(int pid, string stageFolder, string targetFolder, string zipPath, string exePath)
    {
        static string Esc(string s) => s.Replace("'", "''");
        return $$"""
            $ErrorActionPreference = 'Stop'
            $targetPid = {{pid}}
            $stageDir = '{{Esc(stageFolder)}}'
            $targetDir = '{{Esc(targetFolder)}}'
            $zipFile = '{{Esc(zipPath)}}'
            $exePath = '{{Esc(exePath)}}'

            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 500
            }

            Start-Sleep -Milliseconds 500

            $robocopyArgs = @(
                $stageDir,
                $targetDir,
                '/E',
                '/R:5',
                '/W:1',
                '/NFL',
                '/NDL',
                '/NJH',
                '/NJS',
                '/XD', 'Data', 'Cache',
                '/XF', 'config.ini', '.scoop', 'scoop-install.json', 'scoop-manifest.json', 'install.json', 'manifest.json'
            )
            & robocopy @robocopyArgs | Out-Null
            if ($LASTEXITCODE -ge 8) {
                throw "robocopy failed with exit code $LASTEXITCODE"
            }

            Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $zipFile -Force -ErrorAction SilentlyContinue

            if (Test-Path -LiteralPath $exePath) {
                Start-Process -FilePath $exePath -WorkingDirectory $targetDir
            }
            """;
    }



    public void StopUpdate()
    {
        _cancellationTokenSource?.Cancel();
    }



    private void ClearState()
    {
        State = UpdateState.Stop;
        Progress_TotalBytes = 0;
        _progress_DownloadBytes = 0;
        ErrorMessage = null;
        PendingApplyScriptPath = null;
    }



    #region Prepare



    private async Task PrepareForUpdateAsync(ReleaseManifest manifest, string targetPath, CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation("Prepare for update starward");
            State = UpdateState.Pending;
            _targetPath = targetPath;
            _releaseManifest = manifest;
            _updateCacheFolder = Path.Combine(AppConfig.CacheFolder, "update");
            Directory.CreateDirectory(_updateCacheFolder);
            await GetCurrentVersionFilesHashAsync(cancellationToken);
            await UpdateAsync(cancellationToken);
            _logger.LogInformation("Update finished");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Prepare for update");
            State = UpdateState.Stop;
        }
    }



    private async Task GetCurrentVersionFilesHashAsync(CancellationToken cancellationToken = default)
    {
        if (_currentVersionFilesHash is null)
        {
            var files = Directory.GetFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories);
            var releaseFiles = new ConcurrentDictionary<string, string>();
            await Parallel.ForEachAsync(files, cancellationToken, async (file, token) =>
            {
                try
                {
                    using var fs = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var sha256 = await SHA256.HashDataAsync(fs, cancellationToken);
                    lock (releaseFiles)
                    {
                        releaseFiles[Convert.ToHexStringLower(sha256)] = file;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Calculate file hash failed: {file}", file);
                }
            });
            _currentVersionFilesHash = releaseFiles;
        }
    }



    #endregion



    #region Update



    private async Task UpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            BackupVersionIni();
            State = UpdateState.Downloading;
            await DownloadFilesAsync(cancellationToken);
            State = UpdateState.Pending;
            await PatchAndVerifyAsync(cancellationToken);
            DeleteOldFiles();
            DeleteUpdateCacheFolder();
            await Task.Delay(1000, cancellationToken);
            State = UpdateState.Finish;
            _logger.LogInformation("Update Starward finished");
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Update Starward canceled, restore version.ini");
            State = UpdateState.Stop;
            RestoreVersionIni();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update Starward failed, restore version.ini");
            State = UpdateState.Error;
            ErrorMessage = ex.Message;
            RestoreVersionIni();
        }
    }



    private void BackupVersionIni()
    {
        var ini = Path.Combine(_targetPath, "version.ini");
        var backup = Path.Combine(_updateCacheFolder, "version.ini");
        if (File.Exists(backup))
        {
            File.Delete(backup);
        }
        if (File.Exists(ini))
        {
            File.Copy(ini, Path.Combine(_updateCacheFolder, "version.ini"), true);
        }
    }



    private void RestoreVersionIni()
    {
        var ini = Path.Combine(_updateCacheFolder, "version.ini");
        if (File.Exists(ini))
        {
            File.Copy(ini, Path.Combine(_targetPath, "version.ini"), true);
        }
    }



    private async Task DownloadFilesAsync(CancellationToken cancellationToken = default)
    {
        _progress_DownloadBytes = 0;
        Progress_TotalBytes = 0;
        if (_releaseManifest.DiffVersion is null)
        {
            foreach (var item in _releaseManifest.Files)
            {
                if (!(_currentVersionFilesHash?.TryGetValue(item.Hash, out var value) ?? false))
                {
                    Progress_TotalBytes += item.CompressedSize;
                }
            }
        }
        else
        {
            Progress_TotalBytes = _releaseManifest.DiffSize;
        }

        List<(string Id, long Size, string Hash, string? Suffix)> list = new();
        foreach (var item in _releaseManifest.Files)
        {
            if (item.Patch is null && !_currentVersionFilesHash!.ContainsKey(item.Hash))
            {
                list.Add((item.Id, item.CompressedSize, item.CompressedHash, item.UrlSuffix));
            }
            else if (item.Patch?.Id is not null && item.Patch?.PatchHash is not null)
            {
                list.Add((item.Patch.Id, item.Patch.PatchSize, item.Patch.PatchHash, item.Patch.UrlSuffix));
            }
        }
        list = list.DistinctBy(x => x.Id).ToList();

        _logger.LogInformation("Update Starward, downloading {count} files, file size: {size}", _releaseManifest.DiffFileCount, Progress_TotalBytes);
        await Parallel.ForEachAsync(list, cancellationToken, async (item, token) =>
        {
            await _polly.ExecuteAsync(async (pollyToken) => await DownloadReleaseFileAsync(item, pollyToken), token);
        });
        _logger.LogInformation("Update Starward, downloading files finished");
    }



    private async Task PatchAndVerifyAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Update Starward, patching and verifying files");
        await Parallel.ForEachAsync(_releaseManifest.Files, cancellationToken, async (releaseFile, token) =>
        {
            try
            {
                await DecompressOrPatchFileAsync(releaseFile, token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Decompress or patch file failed: {file}", releaseFile.Path);
            }
            await _polly.ExecuteAsync(async (pollyToken) => await VerifyAndDownloadFileAsync(releaseFile, pollyToken), token);
        });
    }



    private async Task DownloadReleaseFileAsync((string Id, long Size, string Hash, string? Suffix) item, CancellationToken cancellationToken = default)
    {
        string url = _releaseManifest.UrlPrefix + item.Id + (item.Suffix ?? _releaseManifest.UrlSuffix);
        string path = Path.Combine(_updateCacheFolder, item.Id);

        using var fs = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Interlocked.Add(ref _progress_DownloadBytes, fs.Length);
        if (fs.Length < item.Size)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url) { VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher };
            request.Headers.Range = new RangeHeaderValue(fs.Length, null);
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentRange?.From is not null)
            {
                fs.Position = response.Content.Headers.ContentRange.From.Value;
            }
            using var hs = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[1 << 16];
            int length;
            while ((length = await hs.ReadAsync(buffer, cancellationToken)) != 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, length), cancellationToken);
                Interlocked.Add(ref _progress_DownloadBytes, length);
            }
        }
        await fs.FlushAsync(cancellationToken);

        fs.Position = 0;
        var sha256 = await SHA256.HashDataAsync(fs, cancellationToken);
        if (string.Equals(Convert.ToHexString(sha256), item.Hash, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _logger.LogWarning("Checksum failed: {path}", path);
        fs.Dispose();
        File.Delete(path);
        Interlocked.Add(ref _progress_DownloadBytes, -item.Size);
        throw new Exception($"Checksum failed: {path}");
    }



    private async Task DecompressOrPatchFileAsync(ReleaseFile releaseFile, CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(_targetPath, releaseFile.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (releaseFile.Patch is null && _currentVersionFilesHash.TryGetValue(releaseFile.Hash, out string? oldPath))
        {
            File.Copy(oldPath, path, true);
        }
        else if (releaseFile.Patch is null)
        {
            string downloadPath = Path.Combine(_updateCacheFolder, releaseFile.Id);
            if (File.Exists(downloadPath))
            {
                using var zstdFs = File.OpenRead(downloadPath);
                using var fs = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var decompressionStream = new ZstandardStream(zstdFs, CompressionMode.Decompress);
                await decompressionStream.CopyToAsync(fs, cancellationToken);
            }
        }
        else if (_currentVersionFilesHash.TryGetValue(releaseFile.Patch.OldFileHash, out string? oldPath2) && new FileInfo(oldPath2).Length == releaseFile.Patch.OldFileSize)
        {
            if (releaseFile.Patch.Id is null)
            {
                File.Copy(oldPath2, path, true);
            }
            else
            {
                string patchPath = Path.Combine(_updateCacheFolder, releaseFile.Patch.Id);
                if (File.Exists(patchPath))
                {
                    using var oldFs = File.Open(oldPath2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var newFs = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    using var patchFs = new FileSliceStream(patchPath, releaseFile.Patch.Offset, releaseFile.Patch.Length == 0 ? releaseFile.Patch.PatchSize : releaseFile.Patch.Length);
                    await HPatch.HPatch.TryPatchAsync(oldFs, patchFs, newFs, cancellationToken);
                }
            }
        }
    }



    private async Task VerifyAndDownloadFileAsync(ReleaseFile releaseFile, CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(_targetPath, releaseFile.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length != releaseFile.Size)
        {
            string url = _releaseManifest.UrlPrefix + releaseFile.Id + _releaseManifest.UrlSuffix;
            using var hs = await _httpClient.GetStreamAsync(url, cancellationToken);
            fs.SetLength(0);
            using var zstdStream = new ZstandardStream(hs, CompressionMode.Decompress);
            await zstdStream.CopyToAsync(fs, cancellationToken);
            fs.Position = 0;
        }
        var sha256 = await SHA256.HashDataAsync(fs, cancellationToken);
        if (!string.Equals(Convert.ToHexStringLower(sha256), releaseFile.Hash, StringComparison.OrdinalIgnoreCase))
        {
            fs.Dispose();
            File.Delete(path);
            throw new Exception($"Checksum failed: {path}");
        }
    }



    private void DeleteOldFiles()
    {
        try
        {
            if (_releaseManifest.DeleteFiles is null)
            {
                return;
            }
            foreach (var item in _releaseManifest.DeleteFiles)
            {
                string path = Path.Combine(_targetPath, item);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete old files");
        }
    }



    private void DeleteUpdateCacheFolder()
    {
        try
        {
            Directory.Delete(_updateCacheFolder, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete update cache folder");
        }
    }



    #endregion



}
