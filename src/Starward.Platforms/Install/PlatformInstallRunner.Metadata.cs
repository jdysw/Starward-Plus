using System.Text.Json;

namespace Starward.Platforms.Install;

public sealed partial class PlatformInstallRunner
{
    private static async Task WriteManifestCacheAsync(string installDir, IReadOnlyList<PlatformDownloadItem> items, CancellationToken cancellationToken)
    {
        try
        {
            // Merge with existing manifest cache so multi-tier installs (e.g. UHD + HD) keep O(1) skip entries for all tiers
            var map = new Dictionary<string, ManifestCacheEntry>(StringComparer.OrdinalIgnoreCase);
            if (ReadManifestCache(installDir) is { } existing)
            {
                foreach (var kv in existing)
                {
                    map[kv.Key] = kv.Value;
                }
            }
            foreach (var item in items)
            {
                string key = item.RelativePath.Replace('\\', '/').TrimStart('/');
                long size = item.IsBinaryDiff && item.TargetSize > 0 ? item.TargetSize : item.Size;
                string? md5 = item.IsBinaryDiff && !string.IsNullOrWhiteSpace(item.TargetMd5) ? item.TargetMd5 : item.Md5;
                map[key] = new ManifestCacheEntry(size, md5);
            }
            string path = Path.Combine(installDir, ManifestCacheFile);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(map), cancellationToken).ConfigureAwait(false);
        }
        catch { }
    }

    private static Dictionary<string, ManifestCacheEntry>? ReadManifestCache(string installDir)
    {
        string path = Path.Combine(installDir, ManifestCacheFile);
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, ManifestCacheEntry>>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private sealed record ManifestCacheEntry(long Size, string? Md5);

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
