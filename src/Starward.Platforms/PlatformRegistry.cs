using Starward.Core.HoYoPlay;

namespace Starward.Platforms;

/// <summary>
/// Central registry routing third-party launcher IDs and GameIds to their respective <see cref="IGamePlatformProvider"/>.
/// Upstream miHoYo launchers are intentionally not registered here and fall through to Starward's native HoYoPlayClient.
/// </summary>
public sealed class PlatformRegistry
{
    private readonly IReadOnlyList<IGamePlatformProvider> _providers;

    public PlatformRegistry(IEnumerable<IGamePlatformProvider> providers)
    {
        _providers = providers.ToList();
    }

    public IReadOnlyList<IGamePlatformProvider> Providers => _providers;

    public IReadOnlyList<PlatformLauncherDescriptor> GetAllLaunchers()
    {
        return _providers.SelectMany(p => p.Launchers).ToList();
    }

    public PlatformLauncherDescriptor GetUnifiedLauncher()
    {
        return new PlatformLauncherDescriptor(
            PlatformIds.LauncherMultiPlatform,
            "多平台游戏",
            Core.ServerRegion.miHoYo,
            "ms-appx:///Assets/Image/IconChallengeStarStarward.png",
            "ms-appx:///Assets/Image/Transparent.png",
            PlatformCapabilities.Launch
            | PlatformCapabilities.PlayTime
            | PlatformCapabilities.Screenshot
            | PlatformCapabilities.OfficialBackground
            | PlatformCapabilities.InstallAndUpdate
            | PlatformCapabilities.CustomLocal,
            EnabledByDefault: true);
    }

    public IGamePlatformProvider? ResolveByLauncherId(string? launcherId)
    {
        if (string.IsNullOrWhiteSpace(launcherId))
        {
            return null;
        }
        return _providers.FirstOrDefault(p => p.HandlesLauncher(launcherId));
    }

    public IGamePlatformProvider? ResolveByGameId(GameId? gameId)
    {
        if (gameId is null)
        {
            return null;
        }
        return _providers.FirstOrDefault(p => p.HandlesGame(gameId));
    }

    public bool IsThirdPartyGame(GameId? gameId) => ResolveByGameId(gameId) is not null;

    /// <summary>
    /// Resolves a third-party or custom local <see cref="GameId"/> from a CLI/URL identifier
    /// (supports GameBiz such as <c>wuwa_cn</c>, GameId.Id such as <c>kuro_wuwa_cn</c> / <c>custom_...</c>,
    /// and short aliases such as <c>wuwa</c>, <c>endfield</c>, <c>arknights</c>, <c>azurpromilia</c>, <c>neverness</c>, <c>nte</c>, <c>silverpalace</c>).
    /// </summary>
    public GameId? TryResolveGameId(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }
        string k = key.Trim().ToLowerInvariant();
        GameId? builtIn = k switch
        {
            "wuwa" or "wuwa_cn" or "kuro_wuwa_cn" => PlatformIds.WuwaCN,
            "wuwa_global" or "kuro_wuwa_global" => PlatformIds.WuwaGlobal,
            "arknights" or "arknights_cn" or "hg_arknights_cn" => PlatformIds.ArknightsCN,
            "endfield" or "endfield_cn" or "hg_endfield_cn" => PlatformIds.EndfieldCN,
            "endfield_global" or "hg_endfield_global" => PlatformIds.EndfieldGlobal,
            "azurpromilia" or "azurpromilia_cn" or "manjuu_azurpromilia_cn" => PlatformIds.AzurPromiliaCN,
            "neverness" or "nte" or "neverness_cn" or "pw_neverness_cn" => PlatformIds.NevernessCN,
            "silverpalace" or "silverpalace_cn" or "sp_silverpalace_cn" => PlatformIds.SilverPalaceCN,
            _ => null,
        };
        if (builtIn is not null)
        {
            return builtIn;
        }
        if (k.StartsWith("custom_", StringComparison.OrdinalIgnoreCase))
        {
            return new GameId(key.Trim(), PlatformIds.BizCustomLocal);
        }
        return null;
    }

    public async Task<string?> TryGetGameExeNameAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        var provider = ResolveByGameId(gameId);
        if (provider is null)
        {
            return null;
        }
        var launcher = provider.Launchers.FirstOrDefault(l => l.EnabledByDefault) ?? provider.Launchers.FirstOrDefault();
        if (launcher is null)
        {
            return null;
        }
        var client = provider.CreateClient(new LauncherConfig(launcher.LauncherId, 1, 0, launcher.Region, false), "zh-CN");
        var configs = await client.GetGameConfigAsync([gameId], cancellationToken).ConfigureAwait(false);
        return configs.FirstOrDefault()?.ExeFileName;
    }

    public IHoYoPlayClient? TryCreateClient(LauncherConfig config, string language)
    {
        if (string.Equals(config.Id, PlatformIds.LauncherMultiPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return new UnifiedMultiPlatformClient(_providers, config, language);
        }
        var provider = ResolveByLauncherId(config.Id);
        return provider?.CreateClient(config, language);
    }

    public async Task<(bool Handled, Version? Version)> TryGetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        var provider = ResolveByGameId(gameId);
        if (provider is null)
        {
            return (false, null);
        }
        var version = await provider.GetLocalVersionAsync(gameId, installPath, cancellationToken).ConfigureAwait(false);
        return (true, version);
    }

    public async Task<(bool Handled, Version? Latest, Version? Predownload)> TryGetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        var provider = ResolveByGameId(gameId);
        if (provider is null)
        {
            return (false, null, null);
        }
        var (latest, pre) = await provider.GetLatestVersionAsync(gameId, cancellationToken).ConfigureAwait(false);
        return (true, latest, pre);
    }

    public async Task<(bool Handled, string? ExePath)> TryResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        var provider = ResolveByGameId(gameId);
        if (provider is null)
        {
            return (false, null);
        }
        var exe = await provider.ResolveLaunchExePathAsync(gameId, installPath, cancellationToken).ConfigureAwait(false);
        return (true, exe);
    }

    public async Task<string?> TryResolveLaunchArgumentsAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        var provider = ResolveByGameId(gameId);
        if (provider is null)
        {
            return null;
        }
        return await provider.ResolveLaunchArgumentsAsync(gameId, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<string> GetFallbackProcessNames(GameId gameId)
    {
        return ResolveByGameId(gameId)?.GetFallbackProcessNames(gameId) ?? [];
    }

    public bool RequiresAdministrator(GameId gameId)
    {
        return ResolveByGameId(gameId)?.RequiresAdministrator(gameId) ?? false;
    }
}
