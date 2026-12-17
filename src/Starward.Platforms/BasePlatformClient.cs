using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Core.Passport;
using System.Diagnostics;

namespace Starward.Platforms;

/// <summary>
/// Base adapter implementing <see cref="IHoYoPlayClient"/> with safe empty defaults for miHoYo-specific endpoints
/// (Sophon, WPF packages, DX configs, reservation pages), so each third-party platform provider stays concise.
/// </summary>
public abstract class BasePlatformClient : IHoYoPlayClient
{
    public LauncherConfig LauncherConfig { get; set; }

    public string Language { get; set; } = "zh-cn";

    public PassportUserInfo? PassportUserInfo { get; set; }

    protected BasePlatformClient(LauncherConfig launcherConfig, string language)
    {
        LauncherConfig = launcherConfig;
        Language = string.IsNullOrWhiteSpace(language) ? "zh-cn" : language;
    }

    public abstract Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default);

    public virtual Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<List<GameBackgroundInfo>>([]);

    public virtual Task<GameContent> GetGameContentAsync(GameId gameId, CancellationToken cancellationToken = default)
        => Task.FromResult(new GameContent
        {
            GameId = gameId,
            Language = Language,
            Banners = [],
            Posts = [],
            SocialMediaList = [],
        });

    public virtual Task<List<GamePackage>> GetGamePackageAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<GamePackage>>([]);

    public virtual Task<List<GameChannelSDK>> GetGameChannelSDKAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<GameChannelSDK>>([]);

    public virtual Task<List<GameDeprecatedFileConfig>> GetGameDeprecatedFileConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<GameDeprecatedFileConfig>>([]);

    public abstract Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default);

    public virtual Task<List<GameScanInfo>> GetGameScanInfosAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<GameScanInfo>>([]);

    public virtual Task<List<GameBranch>> GetGameBranchAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<GameBranch>>([]);

    public virtual Task<GameSophonChunkBuild> GetGameSophonChunkBuildAsync(GameBranchPackage gameBranchPackage, string? version = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Sophon chunk build is miHoYo-only.");

    public virtual Task<GameSophonPatchBuild> GetGameSophonPatchBuildAsync(GameBranchPackage gameBranchPackage, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Sophon patch build is miHoYo-only.");

    public virtual Task<List<WPFPackageInfo>> GetWPFPackagesAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<WPFPackageInfo>>([]);

    public virtual Task<List<GameDXConfig>> GetDXConfigsAsync(IEnumerable<GPUInfo> gpuInfos, IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<GameDXConfig>>([]);

    public virtual Task<List<GamePluginRelease>> GetGamePluginsAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        => Task.FromResult<List<GamePluginRelease>>([]);

    public virtual Task<GameReservationContent> GetGameReservationContentAsync(GameId gameId, CancellationToken cancellation = default)
        => Task.FromResult(new GameReservationContent());

    protected static GameImage CreateImage(string? url, string? hoverUrl = null, string? link = null)
    {
        return new GameImage
        {
            Url = url ?? "",
            HoverUrl = hoverUrl ?? "",
            Link = link ?? "",
        };
    }

    public static Version? ReadExeFileVersionOrFallback(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return null;
        }
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(info.ProductVersion) && TryParseLooseVersion(info.ProductVersion, out var prodVer))
            {
                return prodVer;
            }
            if (!string.IsNullOrWhiteSpace(info.FileVersion) && TryParseLooseVersion(info.FileVersion, out var fileVer))
            {
                return fileVer;
            }
        }
        catch { }
        return new Version(1, 0, 0);
    }

    public static bool TryParseLooseVersion(string? raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        var trimmed = raw.Trim().TrimStart('v', 'V');
        int cut = trimmed.IndexOfAny(['-', '+', ' ', '_']);
        if (cut > 0)
        {
            trimmed = trimmed[..cut];
        }
        if (Version.TryParse(trimmed, out var parsed) && (parsed.Major > 0 || parsed.Minor > 0 || parsed.Build > 0))
        {
            version = parsed;
            return true;
        }
        return false;
    }
}
