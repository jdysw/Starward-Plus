using Starward.Core;
using Starward.Core.Gacha;

namespace Starward.Platforms.Gacha;

public interface IPlatformGachaProvider
{
    bool Supports(GameBiz gameBiz);

    /// <summary>
    /// Normalized table partition key (e.g. "wuwa", "endfield", "arknights", "neverness")
    /// so CN and Global share the same logical game schema.
    /// </summary>
    string GameKey { get; }

    /// <summary>
    /// Localized page title / sidebar tooltip (e.g. "唤取记录", "寻访记录", "抽卡记录").
    /// </summary>
    string DisplayTitle { get; }

    IReadOnlyList<PlatformGachaType> QueryGachaTypes { get; }

    int SoftPity { get; }

    int HardPity { get; }

    string? ExtractGachaUrlFromInstallPath(GameBiz gameBiz, string? installPath);

    Task<long> ResolveUidAsync(string gachaUrl, CancellationToken cancellationToken = default);

    Task<List<GachaLogItem>> FetchGachaLogAsync(
        string gachaUrl,
        long existingMaxId,
        bool fetchAll,
        string? lang,
        IProgress<(IGachaType GachaType, int Page)>? progress,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Optional official web login configuration. When non-null, Starward enables one-click
    /// "从官方账号同步" via embedded WebView2 login and encrypted local credential persistence.
    /// </summary>
    PlatformAccountDescriptor? GetOfficialLoginAccount(GameBiz gameBiz) => null;

    /// <summary>
    /// Optional hook allowing providers to natively import community-standard JSON exports
    /// (e.g., NTE_Gacha_Exporter JSON) through Starward's standard JSON import button.
    /// </summary>
    bool TryParseExternalImportJson(string jsonContent, out long uid, out List<GachaLogItem> items)
    {
        uid = 0;
        items = [];
        return false;
    }
}
