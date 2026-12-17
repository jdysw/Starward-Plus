using Microsoft.Extensions.DependencyInjection;
using Starward.Platforms.Custom;
using Starward.Platforms.Hypergryph;
using Starward.Platforms.Install;
using Starward.Platforms.Kuro;
using Starward.Platforms.Manjuu;
using Starward.Platforms.Neverness;
using Starward.Platforms.SilverPalace;

namespace Starward.Platforms;

public static class PlatformServiceCollectionExtensions
{
    public static IServiceCollection AddStarwardPlatforms(this IServiceCollection services)
    {
        services.AddSingleton<PlatformInstallRunner>();
        services.AddSingleton<IGamePlatformProvider, CustomGamePlatformProvider>();
        services.AddSingleton<IGamePlatformProvider, KuroPlatformProvider>();
        services.AddSingleton<IGamePlatformProvider, HypergryphPlatformProvider>();
        services.AddSingleton<IGamePlatformProvider, ManjuuPlatformProvider>();
        services.AddSingleton<IGamePlatformProvider, NevernessPlatformProvider>();
        services.AddSingleton<IGamePlatformProvider, SilverPalacePlatformProvider>();
        services.AddSingleton<PlatformRegistry>();
        return services;
    }
}
