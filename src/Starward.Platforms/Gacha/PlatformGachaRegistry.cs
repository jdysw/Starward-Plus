using Starward.Core;

namespace Starward.Platforms.Gacha;

public sealed class PlatformGachaRegistry
{
    private readonly IReadOnlyList<IPlatformGachaProvider> _providers;

    public PlatformGachaRegistry(IEnumerable<IPlatformGachaProvider> providers)
    {
        _providers = providers.ToList();
    }

    public IPlatformGachaProvider? Resolve(GameBiz gameBiz)
    {
        return _providers.FirstOrDefault(p => p.Supports(gameBiz));
    }

    public bool Supports(GameBiz gameBiz) => Resolve(gameBiz) is not null;
}
