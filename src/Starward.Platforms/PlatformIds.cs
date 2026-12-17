using Starward.Core;
using Starward.Core.HoYoPlay;

namespace Starward.Platforms;

/// <summary>
/// Built-in third-party launcher IDs and game IDs managed by Starward.Platforms.
/// Kept completely separate from Starward.Core.GameBiz / HoYoPlay.GameId to minimize upstream merge conflicts.
/// </summary>
public static class PlatformIds
{
    // Unified multi-platform launcher ID (all non-miHoYo games & custom local games together in one flat list)
    public const string LauncherMultiPlatform = "platform_multi_hub";

    // Internal provider IDs (kept for per-publisher routing inside UnifiedMultiPlatformClient)
    public const string LauncherKuroCN = "platform_kuro_cn";
    public const string LauncherKuroGlobal = "platform_kuro_global";
    public const string LauncherHypergryphCN = "platform_hypergryph_cn";
    public const string LauncherHypergryphGlobal = "platform_hypergryph_global";
    public const string LauncherManjuuCN = "platform_manjuu_cn";
    public const string LauncherNevernessCN = "platform_neverness_cn";
    public const string LauncherSilverPalaceCN = "platform_silverpalace_cn";
    public const string LauncherCustomLocal = "platform_custom_local";

    // GameBiz identifiers
    public const string BizWuwaCN = "wuwa_cn";
    public const string BizWuwaGlobal = "wuwa_global";
    public const string BizArknightsCN = "arknights_cn";
    public const string BizEndfieldCN = "endfield_cn";
    public const string BizEndfieldGlobal = "endfield_global";
    public const string BizAzurPromiliaCN = "azurpromilia_cn";
    public const string BizNevernessCN = "neverness_cn";
    public const string BizSilverPalaceCN = "silverpalace_cn";
    public const string BizCustomLocal = "custom_local";

    // Game IDs (unique across all launchers in SQLite GameEntry)
    public static readonly GameId WuwaCN = new("kuro_wuwa_cn", BizWuwaCN);
    public static readonly GameId WuwaGlobal = new("kuro_wuwa_global", BizWuwaGlobal);
    public static readonly GameId ArknightsCN = new("hg_arknights_cn", BizArknightsCN);
    public static readonly GameId EndfieldCN = new("hg_endfield_cn", BizEndfieldCN);
    public static readonly GameId EndfieldGlobal = new("hg_endfield_global", BizEndfieldGlobal);
    public static readonly GameId AzurPromiliaCN = new("manjuu_azurpromilia_cn", BizAzurPromiliaCN);
    public static readonly GameId NevernessCN = new("pw_neverness_cn", BizNevernessCN);
    public static readonly GameId SilverPalaceCN = new("sp_silverpalace_cn", BizSilverPalaceCN);

    public static bool IsCustomGameId(GameId? gameId)
    {
        return gameId is not null
            && (gameId.GameBiz.Value == BizCustomLocal || gameId.Id.StartsWith("custom_", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsThirdPartyLauncherId(string? launcherId)
    {
        return !string.IsNullOrWhiteSpace(launcherId)
            && launcherId.StartsWith("platform_", StringComparison.OrdinalIgnoreCase);
    }
}
