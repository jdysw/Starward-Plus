using Starward.Core;
using Starward.Core.Gacha;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Platforms.Gacha;

/// <summary>
/// Azur Promilia (蓝色星原：旅谣) gacha provider.
/// References verified open-source projects:
/// - ZyeAlex/yoyo-plugin (docs/13-gacha-record.md &amp; utils/gacha/analyze.js — pool categories, pity rules, yoyo-data schema_version 2)
/// - AixLnyt/azur-promilia-toolkit (KCP/AES-GCM encrypted transport, UIGF export)
///
/// Note on data acquisition:
/// Azur Promilia transmits gacha records over encrypted game traffic (KCP / AES-GCM); no plaintext HTTP
/// webview URL or log file is written by the client. Community tools (yoyo-gate via WinDivert, or
/// azur-promilia-toolkit) capture locally and export either UIGF JSON or yoyo-data (data.json).
/// This provider enables full Starward gacha analytics, 5-pool pity bars, and native JSON import for both
/// yoyo-data (data.json) and UIGF-style JSON exports.
/// </summary>
public sealed class AzurPromiliaGachaProvider : IPlatformGachaProvider
{
    // Exact category IDs from yoyo-plugin (docs/13-gacha-record.md / yoyo-gate mappings.json)
    public const int PoolLimitedCharacter = 1;  // 弦定观测 (90 pity)
    public const int PoolLimitedSpirit = 2;     // 羁点观测 (80 pity)
    public const int PoolBeginner = 8;          // 新手观测 (30 pity)
    public const int PoolStandardCharacter = 9; // 角色常驻 (90 pity)
    public const int PoolStandardSpirit = 10;   // 灵子常驻 (80 pity)

    private const long DefaultImportedUid = 300000001;

    private static readonly IReadOnlyList<PlatformGachaType> Pools =
    [
        new(PoolLimitedCharacter, "弦定观测", 70, 90),
        new(PoolLimitedSpirit, "羁点观测", 60, 80),
        new(PoolStandardCharacter, "角色常驻", 70, 90),
        new(PoolStandardSpirit, "灵子常驻", 60, 80),
        new(PoolBeginner, "新手观测", 20, 30),
    ];

    public string GameKey => "azurpromilia";

    public string DisplayTitle => "观测记录";

    public IReadOnlyList<PlatformGachaType> QueryGachaTypes => Pools;

    public int SoftPity => 70;

    public int HardPity => 90;

    public bool Supports(GameBiz gameBiz)
    {
        return string.Equals(gameBiz.Value, PlatformIds.BizAzurPromiliaCN, StringComparison.OrdinalIgnoreCase);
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
            "蓝色星原：旅谣的抽卡通信走加密游戏通道（KCP/AES-GCM），无明文网页日志链接。\n" +
            "请使用社区工具（如 azur-promilia-toolkit 导出 UIGF JSON，或星图/yoyo-gate 导出 data.json）后，" +
            "点击页面「导入 → 从 JSON 导入」导入观测记录。");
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

        throw new InvalidOperationException("请使用社区采集工具导出 JSON 后，通过「导入 → 从 JSON 导入」导入蓝色星原观测记录。");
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

            // Format 1: yoyo-data (schema_version 2 from yoyo-plugin / promilia.wiki data.json)
            if (root.TryGetProperty("gacha", out var gachaArr) && gachaArr.ValueKind == JsonValueKind.Array)
            {
                return ParseYoyoData(root, gachaArr, out uid, out items);
            }

            // Format 2: UIGF-style JSON (info + list)
            if (root.TryGetProperty("list", out var uigfList) && uigfList.ValueKind == JsonValueKind.Array)
            {
                return ParseUigfList(root, uigfList, out uid, out items);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool ParseYoyoData(JsonElement root, JsonElement gachaArr, out long uid, out List<GachaLogItem> items)
    {
        uid = DefaultImportedUid;
        items = [];

        if (root.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Object)
        {
            uid = ParseLongOrDefault(account, "uid", uid);
        }

        var seenIds = new HashSet<long>();
        int fallbackSeq = 0;

        foreach (var entry in gachaArr.EnumerateArray())
        {
            fallbackSeq++;
            int category = GetInt(entry, "category", PoolLimitedCharacter);
            if (!Pools.Any(p => p.Value == category))
            {
                category = PoolLimitedCharacter;
            }

            int itemId = GetInt(entry, "item_id", 0);
            int itemTypeCode = GetInt(entry, "item_type", 1);
            int rewardIndex = GetInt(entry, "reward_index", fallbackSeq);
            string recordId = GetString(entry, "record_id") ?? "";
            long rawTime = GetLong(entry, "gacha_time_raw", 0);
            string timeText = GetString(entry, "time") ?? "";

            // Note: raw yoyo-data may omit item_name/stars (resolved from wiki at render time);
            // read them if enriched, otherwise fall back to readable item_id label.
            string itemType = itemTypeCode == 9 ? "灵子" : "角色";
            string name = GetString(entry, "item_name")
                ?? GetString(entry, "name")
                ?? $"{itemType} #{itemId}";

            int rank = GetInt(entry, "stars", GetInt(entry, "rank_type", 3));
            rank = rank switch
            {
                >= 5 => 5,
                4 => 4,
                _ => 3,
            };

            DateTime time;
            if (rawTime > 0)
            {
                time = rawTime > 10_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(rawTime).LocalDateTime
                    : DateTimeOffset.FromUnixTimeSeconds(rawTime).LocalDateTime;
            }
            else if (DateTime.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsedDt))
            {
                time = parsedDt;
            }
            else
            {
                time = DateTime.Now;
            }

            long tsSec = new DateTimeOffset(time).ToUnixTimeSeconds();
            long id = (tsSec * 100_000L) + (category * 1000L) + Math.Clamp(rewardIndex, 0, 999);
            if (!string.IsNullOrWhiteSpace(recordId))
            {
                byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes($"{recordId}:{rewardIndex}"));
                id = (tsSec * 100_000L) + ((h[0] % 90) * 1000L) + Math.Clamp(rewardIndex, 0, 999);
            }
            while (!seenIds.Add(id))
            {
                id++;
            }

            items.Add(new GachaLogItem
            {
                Uid = uid,
                Id = id,
                Name = name,
                Time = time,
                ItemId = itemId > 0 ? itemId : ComputeStableItemId(name),
                ItemType = itemType,
                RankType = rank,
                GachaType = category,
                Count = 1,
                Lang = "zh-cn",
            });
        }

        if (items.Count == 0)
        {
            return false;
        }

        items.Sort((a, b) => a.Id.CompareTo(b.Id));
        return true;
    }

    private static bool ParseUigfList(JsonElement root, JsonElement listArr, out long uid, out List<GachaLogItem> items)
    {
        uid = DefaultImportedUid;
        items = [];
        string lang = "zh-cn";

        if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
        {
            uid = ParseLongOrDefault(info, "uid", uid);
            lang = GetString(info, "lang") ?? lang;
        }

        var seenIds = new HashSet<long>();
        int seq = 0;

        foreach (var entry in listArr.EnumerateArray())
        {
            seq++;
            int gachaType = GetInt(entry, "gacha_type", PoolLimitedCharacter);
            if (!Pools.Any(p => p.Value == gachaType))
            {
                gachaType = MapUigfPool(gachaType);
            }

            string name = GetString(entry, "name") ?? "";
            string itemType = GetString(entry, "item_type") ?? "";
            int itemId = GetInt(entry, "item_id", 0);
            int rank = GetInt(entry, "rank_type", 3);
            rank = rank switch { >= 5 => 5, 4 => 4, _ => 3 };

            string timeText = GetString(entry, "time") ?? "";
            DateTime time = DateTime.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt)
                ? dt
                : DateTime.Now;

            long id = GetLong(entry, "id", 0);
            if (id <= 0)
            {
                id = (new DateTimeOffset(time).ToUnixTimeSeconds() * 100_000L) + seq;
            }
            while (!seenIds.Add(id))
            {
                id++;
            }

            items.Add(new GachaLogItem
            {
                Uid = uid,
                Id = id,
                Name = name,
                Time = time,
                ItemId = itemId > 0 ? itemId : ComputeStableItemId(name),
                ItemType = itemType,
                RankType = rank,
                GachaType = gachaType,
                Count = Math.Max(1, GetInt(entry, "count", 1)),
                Lang = lang,
            });
        }

        if (items.Count == 0)
        {
            return false;
        }

        items.Sort((a, b) => a.Id.CompareTo(b.Id));
        return true;
    }

    private static int MapUigfPool(int raw)
    {
        return raw switch
        {
            1 or 301 or 400 => PoolLimitedCharacter,
            2 or 302 => PoolLimitedSpirit,
            8 or 100 => PoolBeginner,
            9 or 200 => PoolStandardCharacter,
            10 => PoolStandardSpirit,
            _ => PoolLimitedCharacter,
        };
    }

    private static int ComputeStableItemId(string name)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        return BitConverter.ToInt32(hash, 0) & 0x7FFFFFFF;
    }

    private static long ParseLongOrDefault(JsonElement parent, string name, long fallback)
    {
        long v = GetLong(parent, name, 0);
        return v > 0 ? v : fallback;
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

    private static long GetLong(JsonElement element, string name, long fallback = 0)
    {
        if (!element.TryGetProperty(name, out var prop))
        {
            return fallback;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long v))
        {
            return v;
        }
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out long sv))
        {
            return sv;
        }
        return fallback;
    }
}
