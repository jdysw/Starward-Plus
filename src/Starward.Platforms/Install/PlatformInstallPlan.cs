using Starward.Core.HoYoPlay;

namespace Starward.Platforms.Install;

public enum PlatformInstallMode
{
    /// <summary>
    /// File-by-file manifest download (e.g. Kuro Wuthering Waves, Manjuu Azur Promilia).
    /// Existing files with matching size & MD5 are automatically skipped (doubles as incremental update & repair).
    /// </summary>
    FileManifest = 0,

    /// <summary>
    /// Archive parts download + MD5 verify + extraction (e.g. Hypergryph Arknights / Endfield).
    /// </summary>
    ArchiveParts = 1,
}

public sealed record PlatformDownloadItem(
    string RelativePath,
    string PrimaryUrl,
    IReadOnlyList<string> BackupUrls,
    long Size,
    string? Md5,
    bool IsArchive = false,
    bool IsSingleEntryZip = false,
    string? ZipMd5 = null)
{
    // A raw, uncompressed file inside a larger CDN object.
    public (long Offset, long ContainerSize)? SourceRange { get; init; }
}

public sealed record PlatformInstallPlan(
    GameId GameId,
    string GameName,
    string TargetVersion,
    PlatformInstallMode Mode,
    IReadOnlyList<PlatformDownloadItem> Items,
    bool IsPredownload = false)
{
    public long TotalBytes => Items.Sum(x => Math.Max(0, x.Size));
}

public interface IPlatformInstallableProvider : IGamePlatformProvider
{
    Task<PlatformInstallPlan?> BuildInstallPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default);

    Task<PlatformInstallPlan?> BuildPredownloadPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
        => Task.FromResult<PlatformInstallPlan?>(null);

    /// <summary>
    /// Optional provider-specific local manifest reader (e.g. official launcher's cached ResList)
    /// used to skip unchanged files in O(1) during incremental updates without re-hashing tens of GBs.
    /// </summary>
    IReadOnlyDictionary<string, (long Size, string? Md5)>? TryReadLocalManifest(GameId gameId, string installPath)
        => null;
}
