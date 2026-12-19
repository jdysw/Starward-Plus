using Microsoft.Extensions.DependencyInjection;
using Starward.Platforms.Custom;
using Starward.Platforms.DailyNote;
using Starward.Platforms.Gacha;
using Starward.Platforms.GameRecord;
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

        services.AddSingleton<IPlatformGachaProvider, WutheringWavesGachaProvider>();
        services.AddSingleton<IPlatformGachaProvider, EndfieldGachaProvider>();
        services.AddSingleton<IPlatformGachaProvider, ArknightsGachaProvider>();
        services.AddSingleton<IPlatformGachaProvider, NevernessGachaProvider>();
        services.AddSingleton<IPlatformGachaProvider, SilverPalaceGachaProvider>();
        services.AddSingleton<IPlatformGachaProvider, AzurPromiliaGachaProvider>();
        services.AddSingleton<PlatformGachaRegistry>();

        services.AddSingleton<IPlatformDailyNoteProvider, SklandDailyNoteProvider>();
        services.AddSingleton<IPlatformDailyNoteProvider, KuroDailyNoteProvider>();
        services.AddSingleton<PlatformDailyNoteRegistry>();

        services.AddSingleton<IPlatformGameRecordProvider, SklandGameRecordProvider>();
        services.AddSingleton<IPlatformGameRecordProvider, KuroGameRecordProvider>();
        services.AddSingleton<PlatformGameRecordRegistry>();
        return services;
    }
}
