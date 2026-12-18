using Starward.Core;
using Starward.Core.HoYoPlay;

namespace Starward.Platforms;

[Flags]
public enum PlatformCapabilities
{
    None = 0,
    Launch = 1 << 0,
    PlayTime = 1 << 1,
    Screenshot = 1 << 2,
    OfficialBackground = 1 << 3,
    OfficialNotices = 1 << 4,
    InstallAndUpdate = 1 << 5,
    GachaLog = 1 << 6,
    MultiServer = 1 << 7,
    CustomLocal = 1 << 8,
}

public sealed record PlatformLauncherDescriptor(
    string LauncherId,
    string DisplayName,
    ServerRegion Region,
    string IconUri,
    string SmallIconUri,
    PlatformCapabilities Capabilities,
    bool EnabledByDefault = false);

/// <summary>
/// Unified contract for non-miHoYo game platforms.
/// Each provider can create an <see cref="IHoYoPlayClient"/> adapter so Starward's
/// GameSwitcher, LauncherConfigView, AppBackground, GameBannerAndPost, and GameLauncherPage
/// work seamlessly without invasive changes to upstream miHoYo code.
/// </summary>
public interface IGamePlatformProvider
{
    string ProviderId { get; }

    IReadOnlyList<PlatformLauncherDescriptor> Launchers { get; }

    PlatformCapabilities Capabilities { get; }

    bool HandlesLauncher(string? launcherId);

    bool HandlesGame(GameId gameId);

    IHoYoPlayClient CreateClient(LauncherConfig config, string language);

    Task<Version?> GetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default);

    Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default);

    Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default);

    Task<string?> ResolveLaunchArgumentsAsync(GameId gameId, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>
    /// Additional child process names (without .exe) to check when detecting whether a running game instance is active.
    /// </summary>
    IReadOnlyList<string> GetFallbackProcessNames(GameId gameId) => [];

    /// <summary>
    /// Whether launching this game requires administrator elevation (<c>runas</c>),
    /// e.g. when the game bundles kernel-level anti-cheat (such as AntiCheatExpert)
    /// while its executable manifest is <c>asInvoker</c>.
    /// </summary>
    bool RequiresAdministrator(GameId gameId) => false;
}
