using Starward.Core;

namespace Starward.Platforms.GameRecord;

public sealed class PlatformGameRecordRegistry
{
    private readonly IReadOnlyList<IPlatformGameRecordProvider> _providers;

    public PlatformGameRecordRegistry(IEnumerable<IPlatformGameRecordProvider> providers)
    {
        _providers = providers.ToList();
    }

    public bool Supports(GameBiz gameBiz) => GetProvider(gameBiz) is not null;

    public IPlatformGameRecordProvider? GetProvider(GameBiz gameBiz)
    {
        return _providers.FirstOrDefault(p => p.Supports(gameBiz));
    }
}
