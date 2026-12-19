using Starward.Core;

namespace Starward.Platforms.DailyNote;

/// <summary>
/// Central registry mapping third-party GameBiz identifiers to their IPlatformDailyNoteProvider.
/// </summary>
public sealed class PlatformDailyNoteRegistry
{
    private readonly IReadOnlyList<IPlatformDailyNoteProvider> _providers;

    public PlatformDailyNoteRegistry(IEnumerable<IPlatformDailyNoteProvider> providers)
    {
        _providers = providers.ToList();
    }

    public bool Supports(GameBiz gameBiz) => GetProvider(gameBiz) is not null;

    public IPlatformDailyNoteProvider? GetProvider(GameBiz gameBiz)
    {
        return _providers.FirstOrDefault(p => p.Supports(gameBiz));
    }
}
