using Starward.Core;
using Starward.Core.Gacha;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Platforms.Gacha;

/// <summary>
/// Neverness to Everness (异环 CN) gacha provider.
/// References verified open-source project:
/// - Anong0u0/NTE_Gacha_Exporter (MIT License, https://github.com/Anong0u0/NTE_Gacha_Exporter)
///
/// Note on data acquisition:
/// NTE does not expose a webview HTTP gacha log URL or local log file; gacha history is transmitted
/// over raw game server packets and captured by external tools (such as NTE_Gacha_Exporter via pktmon/WinDivert).
/// This provider enables full Starward gacha analytics, pity bars, storage, and export for NTE, and
/// natively imports NTE_Gacha_Exporter JSON files ("schema": "nte-gacha-export") via Starward's
/// "导入 -> 从 JSON 导入" button (or by pasting the exported JSON file path into "输入 URL").
/// </summary>
public sealed class NevernessGachaProvider : IPlatformGachaProvider
{
    public const int PoolLimitedBoard = 301;
    public const int PoolStandardBoard = 302;
    public const int PoolArcDisk = 303;

    private const long DefaultImportedUid = 100000001;

    private static readonly IReadOnlyList<PlatformGachaType> Pools =
    [
        new(PoolLimitedBoard, "限定棋盘", 70, 90),
        new(PoolStandardBoard, "标准棋盘", 70, 90),
        new(PoolArcDisk, "弧盘研募", 6, 8),
    ];

    public string GameKey => "neverness";

    public string DisplayTitle => "抽卡记录";

    public IReadOnlyList<PlatformGachaType> QueryGachaTypes => Pools;

    public int SoftPity => 70;

    public int HardPity => 90;

    public bool Supports(GameBiz gameBiz)
    {
        return string.Equals(gameBiz.Value, PlatformIds.BizNevernessCN, StringComparison.OrdinalIgnoreCase);
    }

    public string? ExtractGachaUrlFromInstallPath(GameBiz gameBiz, string? installPath)
    {
        return null;
    }

    public Task<long> ResolveUidAsync(string gachaUrl, CancellationToken cancellationToken = default)
    {
        string trimmed = gachaUrl?.Trim().Trim('"') ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(trimmed) && File.Exists(trimmed))
        {
            string json = File.ReadAllText(trimmed);
            if (TryParseExternalImportJson(json, out long uid, out _))
            {
                return Task.FromResult(uid);
            }
        }

        throw new InvalidOperationException(
            "异环抽卡记录走游戏底层封包，无本地网页日志链接。\n" +
            "请使用开源工具 NTE_Gacha_Exporter（GitHub: Anong0u0/NTE_Gacha_Exporter）导出 JSON 后，点击页面「导入 → 从 JSON 导入」直接导入。");
    }

    public Task<List<GachaLogItem>> FetchGachaLogAsync(
        string gachaUrl,
        long existingMaxId,
        bool fetchAll,
        string? lang,
        IProgress<(IGachaType GachaType, int Page)>? progress,
        CancellationToken cancellationToken = default)
    {
        string trimmed = gachaUrl?.Trim().Trim('"') ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(trimmed) && File.Exists(trimmed))
        {
            string json = File.ReadAllText(trimmed);
            if (TryParseExternalImportJson(json, out _, out var items))
            {
                return Task.FromResult(items);
            }
        }

        throw new InvalidOperationException("请使用 NTE_Gacha_Exporter 导出 JSON 后，通过「导入 → 从 JSON 导入」导入异环抽卡记录。");
    }

    public bool TryParseExternalImportJson(string jsonContent, out long uid, out List<GachaLogItem> items)
    {
        uid = 0;
        items = [];

        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            var root = doc.RootElement;

            if (!root.TryGetProperty("nte", out var nte)
                || nte.ValueKind != JsonValueKind.Object
                || !nte.TryGetProperty("list", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            string locale = "zh-cn";
            long resolvedUid = DefaultImportedUid;

            if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                if (info.TryGetProperty("locale", out var loc) && loc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(loc.GetString()))
                {
                    locale = loc.GetString()!;
                }
                if (info.TryGetProperty("uid", out var uidProp))
                {
                    if (uidProp.ValueKind == JsonValueKind.Number && uidProp.TryGetInt64(out long numUid) && numUid > 0)
                    {
                        resolvedUid = numUid;
                    }
                    else if (uidProp.ValueKind == JsonValueKind.String && long.TryParse(uidProp.GetString(), out long strUid) && strUid > 0)
                    {
                        resolvedUid = strUid;
                    }
                }
            }

            var seenIds = new HashSet<long>();
            int fallbackIndex = 0;

            foreach (var entry in list.EnumerateArray())
            {
                fallbackIndex++;
                string recordId = GetString(entry, "record_id") ?? "";
                string recordType = GetString(entry, "record_type") ?? "";
                string poolId = GetString(entry, "pool_id") ?? "";
                string poolName = GetString(entry, "pool_name") ?? "";
                string itemId = GetString(entry, "item_id") ?? "";
                string itemName = GetString(entry, "item_name") ?? itemId;
                string timeText = GetString(entry, "time") ?? "";
                int sourceOrder = GetInt(entry, "source_order", fallbackIndex);
                int rawRarity = GetInt(entry, "rarity", 3);
                int count = Math.Max(1, GetInt(entry, "count", 1));

                DateTime time = DateTime.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
                    ? parsed
                    : DateTime.Now;

                int mappedPool = ClassifyPool(recordType, poolId, poolName);
                int displayRank = rawRarity switch
                {
                    >= 5 => 5, // S-rank
                    4 => 4,    // A-rank
                    _ => 3,    // B-rank / other
                };

                long tsSec = new DateTimeOffset(time).ToUnixTimeSeconds();
                long id = (tsSec * 100_000L) + (Math.Clamp(sourceOrder, 0, 9999) * 10L);
                if (!string.IsNullOrWhiteSpace(recordId))
                {
                    // Preserve timestamp ordering while folding record_id entropy into low bits when needed
                    byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes(recordId));
                    id += h[0] % 10;
                }
                while (!seenIds.Add(id))
                {
                    id++;
                }

                items.Add(new GachaLogItem
                {
                    Uid = resolvedUid,
                    Id = id,
                    Name = itemName,
                    Time = time,
                    ItemId = ComputeStableItemId(itemId, itemName),
                    ItemType = string.IsNullOrWhiteSpace(poolName) ? recordType : poolName,
                    RankType = displayRank,
                    GachaType = mappedPool,
                    Count = count,
                    Lang = locale,
                });
            }

            if (items.Count == 0)
            {
                return false;
            }

            items.Sort((a, b) => a.Id.CompareTo(b.Id));
            uid = resolvedUid;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ClassifyPool(string recordType, string poolId, string poolName)
    {
        if (recordType.Contains("arc", StringComparison.OrdinalIgnoreCase)
            || recordType.Contains("disk", StringComparison.OrdinalIgnoreCase)
            || recordType.Contains("weapon", StringComparison.OrdinalIgnoreCase)
            || poolId.Contains("Arc", StringComparison.OrdinalIgnoreCase)
            || poolId.Contains("Disk", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("弧盘", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("弧盤", StringComparison.OrdinalIgnoreCase))
        {
            return PoolArcDisk;
        }

        if (poolId.Contains("Standard", StringComparison.OrdinalIgnoreCase)
            || poolId.Contains("Normal", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("标准", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("標準", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("常驻", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("常駐", StringComparison.OrdinalIgnoreCase))
        {
            return PoolStandardBoard;
        }

        return PoolLimitedBoard;
    }

    private static int ComputeStableItemId(string itemId, string itemName)
    {
        string key = string.IsNullOrWhiteSpace(itemId) ? itemName : itemId;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return BitConverter.ToInt32(hash, 0) & 0x7FFFFFFF;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop))
        {
            return null;
        }
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : prop.ToString();
    }

    private static int GetInt(JsonElement element, string name, int fallback = 0)
    {
        if (!element.TryGetProperty(name, out var prop))
        {
            return fallback;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v))
        {
            return v;
        }
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out int sv))
        {
            return sv;
        }
        return fallback;
    }
}
