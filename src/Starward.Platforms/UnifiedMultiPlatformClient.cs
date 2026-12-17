using Starward.Core.HoYoPlay;

namespace Starward.Platforms;

/// <summary>
/// Aggregates all registered third-party <see cref="IGamePlatformProvider"/>s into a single flat
/// <see cref="IHoYoPlayClient"/> under <see cref="PlatformIds.LauncherMultiPlatform"/> with parallel
/// fetching and in-memory caching so hover previews and game switching feel instantaneous like upstream miHoYo.
/// </summary>
public sealed class UnifiedMultiPlatformClient : BasePlatformClient
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private static List<GameBackgroundInfo>? _cachedBackgrounds;
    private static DateTimeOffset _cachedBackgroundsAt;
    private static readonly SemaphoreSlim _bgLock = new(1, 1);

    public static void InvalidateCache()
    {
        _cachedBackgrounds = null;
        _cachedBackgroundsAt = default;
    }

    private readonly IReadOnlyList<IGamePlatformProvider> _providers;

    public UnifiedMultiPlatformClient(
        IReadOnlyList<IGamePlatformProvider> providers,
        LauncherConfig config,
        string language) : base(config, language)
    {
        _providers = providers;
    }

    private IEnumerable<IHoYoPlayClient> EnumerateProviderClients()
    {
        foreach (var provider in _providers)
        {
            foreach (var launcher in provider.Launchers)
            {
                if (!launcher.EnabledByDefault)
                {
                    continue;
                }
                var subConfig = new LauncherConfig(launcher.LauncherId, 1, 0, launcher.Region, false);
                yield return provider.CreateClient(subConfig, Language);
            }
        }
    }

    private IHoYoPlayClient? CreateClientForGame(GameId gameId)
    {
        var provider = _providers.FirstOrDefault(p => p.HandlesGame(gameId));
        if (provider is null)
        {
            return null;
        }
        var launcher = provider.Launchers.FirstOrDefault(l => l.EnabledByDefault) ?? provider.Launchers.FirstOrDefault();
        if (launcher is null)
        {
            return null;
        }
        var subConfig = new LauncherConfig(launcher.LauncherId, 1, 0, launcher.Region, false);
        return provider.CreateClient(subConfig, Language);
    }

    public override async Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default)
    {
        var infoTasks = EnumerateProviderClients().Select(async client =>
        {
            try
            {
                return await client.GetGameInfoAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return new List<GameInfo>();
            }
        });

        var infoTask = Task.WhenAll(infoTasks);
        var bgTask = GetGameBackgroundAsync(cancellationToken);
        await Task.WhenAll(infoTask, bgTask).ConfigureAwait(false);

        var bgLookup = (await bgTask.ConfigureAwait(false))
            .Where(b => b.GameId is not null && b.Backgrounds?.Count > 0)
            .GroupBy(b => b.GameId.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Backgrounds[0].Background?.Url ?? "", StringComparer.OrdinalIgnoreCase);

        var result = (await infoTask.ConfigureAwait(false)).SelectMany(x => x).ToList();
        foreach (var info in result)
        {
            if (string.IsNullOrWhiteSpace(info.Display.Background?.Url)
                && bgLookup.TryGetValue(info.Id, out string? bgUrl)
                && !string.IsNullOrWhiteSpace(bgUrl))
            {
                info.Display.Background = CreateImage(bgUrl);
                if (string.IsNullOrWhiteSpace(info.Display.Thumbnail?.Url))
                {
                    info.Display.Thumbnail = CreateImage(bgUrl);
                }
            }
        }
        return result;
    }

    public override async Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedBackgrounds is not null && DateTimeOffset.UtcNow - _cachedBackgroundsAt < CacheTtl)
        {
            return _cachedBackgrounds;
        }

        await _bgLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedBackgrounds is not null && DateTimeOffset.UtcNow - _cachedBackgroundsAt < CacheTtl)
            {
                return _cachedBackgrounds;
            }

            var tasks = EnumerateProviderClients().Select(async client =>
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(5));
                    return await client.GetGameBackgroundAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    return new List<GameBackgroundInfo>();
                }
            });
            var all = await Task.WhenAll(tasks).ConfigureAwait(false);
            var list = all.SelectMany(x => x).ToList();
            if (list.Count > 0)
            {
                _cachedBackgrounds = list;
                _cachedBackgroundsAt = DateTimeOffset.UtcNow;
            }
            return list;
        }
        finally
        {
            _bgLock.Release();
        }
    }

    public override async Task<GameContent> GetGameContentAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        var client = CreateClientForGame(gameId);
        if (client is null)
        {
            return await base.GetGameContentAsync(gameId, cancellationToken).ConfigureAwait(false);
        }
        return await client.GetGameContentAsync(gameId, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
    {
        var idList = gameIds?.ToList();
        var tasks = EnumerateProviderClients().Select(async client =>
        {
            try
            {
                return await client.GetGameConfigAsync(idList, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return new List<GameConfig>();
            }
        });
        var all = await Task.WhenAll(tasks).ConfigureAwait(false);
        return all.SelectMany(x => x).ToList();
    }

    public override async Task<List<GamePackage>> GetGamePackageAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
    {
        var idList = gameIds?.ToList();
        var tasks = EnumerateProviderClients().Select(async client =>
        {
            try
            {
                return await client.GetGamePackageAsync(idList, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return new List<GamePackage>();
            }
        });
        var all = await Task.WhenAll(tasks).ConfigureAwait(false);
        return all.SelectMany(x => x).ToList();
    }
}
