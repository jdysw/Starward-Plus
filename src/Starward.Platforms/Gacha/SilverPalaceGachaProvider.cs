using Starward.Core;
using Starward.Core.Gacha;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace Starward.Platforms.Gacha;

/// <summary>
/// Silver Palace (白银之城) Revelation Records (破幕记录) gacha provider.
/// References verified open-source documentation:
/// - AixLnyt/silver-palace-toolkit (docs/gacha.md &amp; docs/export-format.md)
///
/// Supported inputs in Starward's "输入 URL":
/// 1. Full /gacha/redirect?... URL captured from the game's embedded browser (automatically fixes
///    HTML entity mangling such as "®" -> "&amp;region=" and "×" -> "&amp;timestamp=").
///    Note: each redirect URL / GACHA_ACCESS_TOKEN is bound to a single pool_id (e.g. 2001, 3001, 1001, 1002, 4001),
///    so switching pools in-game and pasting each pool's URL merges seamlessly into the same UID in SQLite.
/// 2. Direct JSON import via "导入 -> 从 JSON 导入" (compatible with Starward JSON and silver-palace-toolkit export JSON).
/// </summary>
public sealed partial class SilverPalaceGachaProvider : IPlatformGachaProvider
{
    public const int PoolLimitedCharacter = 2001;
    public const int PoolLimitedWeapon = 3001;
    public const int PoolStandardCharacter = 1001;
    public const int PoolStandardWeapon = 1002;
    public const int PoolBeginner = 4001;

    private const string DefaultHost = "pd-release-asia-gacha.silverpalacegame.com";
    private const string DefaultListPath = "/server/index.php/gacha/get_list";
    private const long DefaultImportedUid = 200000001;

    private static readonly IReadOnlyList<PlatformGachaType> Pools =
    [
        new(PoolLimitedCharacter, "限时剧目", 75, 100),
        new(PoolLimitedWeapon, "限时独白", 65, 80),
        new(PoolStandardCharacter, "固定剧目", 65, 80),
        new(PoolStandardWeapon, "固定独白", 65, 80),
        new(PoolBeginner, "首演剧目", 40, 50),
    ];

    public string GameKey => "silverpalace";

    public string DisplayTitle => "破幕记录";

    public IReadOnlyList<PlatformGachaType> QueryGachaTypes => Pools;

    public int SoftPity => 75;

    public int HardPity => 100;

    public bool Supports(GameBiz gameBiz)
    {
        return string.Equals(gameBiz.Value, PlatformIds.BizSilverPalaceCN, StringComparison.OrdinalIgnoreCase);
    }

    public string? ExtractGachaUrlFromInstallPath(GameBiz gameBiz, string? installPath)
    {
        // Silver Palace uses short-lived single-use tickets in /gacha/redirect that are not written to plaintext logs.
        return null;
    }

    [GeneratedRegex(@"GACHA_ACCESS_TOKEN\s*[:=]\s*[""']([^""'\r\n]+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex AccessTokenRegex();

    [GeneratedRegex(@"GACHA_LIST_URL\s*[:=]\s*[""']([^""'\r\n]+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ListUrlRegex();

    public Task<long> ResolveUidAsync(string gachaUrl, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeRedirectUrl(gachaUrl);

        if (File.Exists(normalized.Trim('"')))
        {
            string json = File.ReadAllText(normalized.Trim('"'));
            if (TryParseExternalImportJson(json, out long fileUid, out _))
            {
                return Task.FromResult(fileUid);
            }
        }

        if (TryParseRedirectUrl(normalized, out var info))
        {
            return Task.FromResult(info.RoleId);
        }

        throw new InvalidOperationException(
            "请先获取白银之城的破幕记录链接（/gacha/redirect?...）并粘贴到「输入 URL」，" +
            "或将第三方工具导出的 JSON 通过「导入 → 从 JSON 导入」导入。\n" +
            "提示：由于每个破幕卡池的 ticket 绑定单个卡池，分别粘贴各池链接会自动合并到同一 UID 下。");
    }

    public async Task<List<GachaLogItem>> FetchGachaLogAsync(
        string gachaUrl,
        long existingMaxId,
        bool fetchAll,
        string? lang,
        IProgress<(IGachaType GachaType, int Page)>? progress,
        CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeRedirectUrl(gachaUrl);

        if (File.Exists(normalized.Trim('"')))
        {
            string json = File.ReadAllText(normalized.Trim('"'));
            if (TryParseExternalImportJson(json, out _, out var imported))
            {
                return imported;
            }
        }

        if (!TryParseRedirectUrl(normalized, out var info))
        {
            throw new InvalidOperationException("无效的白银之城破幕记录链接（需要包含 /gacha/redirect?...）。");
        }

        using var http = CreateHttpClient();

        // Step 1: Exchange /gacha/redirect?... for GACHA_ACCESS_TOKEN injected into HTML
        using var redirectReq = new HttpRequestMessage(HttpMethod.Get, info.RedirectUri);
        using var redirectResp = await http.SendAsync(redirectReq, cancellationToken).ConfigureAwait(false);
        redirectResp.EnsureSuccessStatusCode();
        if (!IsPublisherUri(redirectResp.RequestMessage?.RequestUri))
            throw new InvalidOperationException("破幕记录页面跳转到了非官方地址。");
        string html = await redirectResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        string? token = ExtractJsVar(AccessTokenRegex(), html);
        if (string.IsNullOrWhiteSpace(token))
        {
            string? finalUri = redirectResp.RequestMessage?.RequestUri?.ToString();
            string reason = "";
            if (!string.IsNullOrWhiteSpace(finalUri) && Uri.TryCreate(finalUri, UriKind.Absolute, out var fu))
            {
                var q = HttpUtility.ParseQueryString(fu.Query);
                reason = q["result"] ?? "";
            }
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(reason)
                    ? "未能从破幕页面提取 GACHA_ACCESS_TOKEN，ticket 可能已过期或已被游戏内浏览器消费（ticket 约 24 秒内单次有效）。"
                    : $"白银之城破幕链接验证失败（result={reason}），请重新截取未消费的链接。");
        }

        string listPath = ExtractJsVar(ListUrlRegex(), html) ?? DefaultListPath;
        string listBaseUrl = listPath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? listPath
            : $"https://{info.Host}{(listPath.StartsWith('/') ? "" : "/")}{listPath}";
        if (!Uri.TryCreate(listBaseUrl, UriKind.Absolute, out var listUri) || !IsPublisherUri(listUri))
            throw new InvalidOperationException("破幕记录接口地址无效。");
        string referer = $"https://{info.Host}/{Uri.EscapeDataString(info.Lang)}/gacha";

        int targetPoolId = Pools.Any(p => p.Value == info.PoolId) ? info.PoolId : PoolLimitedCharacter;
        var gachaType = Pools.First(p => p.Value == targetPoolId);

        var results = new List<GachaLogItem>();
        var occCounter = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenIds = new HashSet<long>();

        string cursor = "";
        int page = 1;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((gachaType, page));

            long tMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string reqUrl = $"{listBaseUrl}?page={page}&cursor={Uri.EscapeDataString(cursor)}&t={tMs}";

            using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            req.Headers.TryAddWithoutValidation("Referer", referer);

            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // Back off politely on 429 rate-limit and retry once
                await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                using var retryReq = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                retryReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                retryReq.Headers.TryAddWithoutValidation("Referer", referer);
                using var retryResp = await http.SendAsync(retryReq, cancellationToken).ConfigureAwait(false);
                retryResp.EnsureSuccessStatusCode();
                string retryBody = await retryResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!ParsePageResponse(retryBody, info.RoleId, targetPoolId, info.Lang, results, occCounter, seenIds, out string? nextCursorRetry))
                {
                    break;
                }
                if (string.IsNullOrEmpty(nextCursorRetry) || nextCursorRetry == cursor)
                {
                    break;
                }
                cursor = nextCursorRetry;
                page++;
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                continue;
            }

            resp.EnsureSuccessStatusCode();
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!ParsePageResponse(body, info.RoleId, targetPoolId, info.Lang, results, occCounter, seenIds, out string? nextCursor))
            {
                break;
            }

            if (string.IsNullOrEmpty(nextCursor) || nextCursor == cursor)
            {
                break;
            }

            cursor = nextCursor;
            page++;
            // Polite delay to avoid 429 Too Many Requests reported by community tools
            await Task.Delay(450, cancellationToken).ConfigureAwait(false);
        }

        results.Sort((a, b) => a.Id.CompareTo(b.Id));
        return results;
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

            // Support silver-palace-toolkit export-format.md (pools/records/log_data)
            long resolvedUid = DefaultImportedUid;
            string locale = "zh-cn";

            if (root.TryGetProperty("role_id", out var rProp))
            {
                resolvedUid = ParseLongOrDefault(rProp, resolvedUid);
            }
            else if (root.TryGetProperty("uid", out var uProp))
            {
                resolvedUid = ParseLongOrDefault(uProp, resolvedUid);
            }
            else if (root.TryGetProperty("info", out var infoProp) && infoProp.ValueKind == JsonValueKind.Object)
            {
                if (infoProp.TryGetProperty("role_id", out var ir))
                {
                    resolvedUid = ParseLongOrDefault(ir, resolvedUid);
                }
                else if (infoProp.TryGetProperty("uid", out var iu))
                {
                    resolvedUid = ParseLongOrDefault(iu, resolvedUid);
                }
                if (infoProp.TryGetProperty("lang", out var il) && il.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(il.GetString()))
                {
                    locale = il.GetString()!;
                }
            }

            var occCounter = new Dictionary<string, int>(StringComparer.Ordinal);
            var seenIds = new HashSet<long>();

            // Format A: { "pools": { "2001": [ ... ], ... } } or { "records": [ ... ] } or { "log_data": [ ... ] }
            if (root.TryGetProperty("pools", out var poolsObj) && poolsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in poolsObj.EnumerateObject())
                {
                    int poolId = int.TryParse(prop.Name, out int pid) ? pid : ClassifyPoolName(prop.Name);
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        AppendLogEntries(prop.Value, resolvedUid, poolId, locale, items, occCounter, seenIds);
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object
                        && prop.Value.TryGetProperty("records", out var recs)
                        && recs.ValueKind == JsonValueKind.Array)
                    {
                        AppendLogEntries(recs, resolvedUid, poolId, locale, items, occCounter, seenIds);
                    }
                }
            }
            else if (root.TryGetProperty("records", out var recordsArr) && recordsArr.ValueKind == JsonValueKind.Array)
            {
                AppendLogEntries(recordsArr, resolvedUid, 0, locale, items, occCounter, seenIds);
            }
            else if (root.TryGetProperty("log_data", out var logArr) && logArr.ValueKind == JsonValueKind.Array)
            {
                AppendLogEntries(logArr, resolvedUid, 0, locale, items, occCounter, seenIds);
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

    private static bool ParsePageResponse(
        string body,
        long uid,
        int poolId,
        string lang,
        List<GachaLogItem> results,
        Dictionary<string, int> occCounter,
        HashSet<long> seenIds,
        out string? nextCursor)
    {
        nextCursor = null;
        if (string.IsNullOrWhiteSpace(body) || body.TrimStart().StartsWith('<'))
        {
            throw new InvalidOperationException("白银之城破幕接口返回了非 JSON 数据，请稍后重试或重新获取链接。");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        int code = GetInt(root, "code", -1);
        if (code != 0)
        {
            string msg = GetString(root, "desc") ?? GetString(root, "message") ?? $"code={code}";
            throw new InvalidOperationException($"白银之城破幕记录拉取失败（{msg}）。");
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        nextCursor = GetString(data, "next_cursor");
        if (!data.TryGetProperty("log_data", out var logData) || logData.ValueKind != JsonValueKind.Array || logData.GetArrayLength() == 0)
        {
            return false;
        }

        AppendLogEntries(logData, uid, poolId, lang, results, occCounter, seenIds);
        return true;
    }

    private static void AppendLogEntries(
        JsonElement array,
        long uid,
        int defaultPoolId,
        string lang,
        List<GachaLogItem> results,
        Dictionary<string, int> occCounter,
        HashSet<long> seenIds)
    {
        foreach (var entry in array.EnumerateArray())
        {
            string dateStr = GetString(entry, "date") ?? "";
            string itemName = GetString(entry, "item_name") ?? "";
            string itemType = GetString(entry, "item_type_name") ?? "";
            string poolName = GetString(entry, "pool_type_name") ?? "";
            int level = GetInt(entry, "level", 0);
            int occExplicit = GetInt(entry, "occ", -1);

            int poolId = defaultPoolId > 0
                ? defaultPoolId
                : (GetInt(entry, "pool_id", 0) is > 0 and var pid ? pid : ClassifyPoolName(poolName));

            DateTime time = DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt)
                ? dt
                : DateTime.Now;

            // Level mapping from AixLnyt/silver-palace-toolkit:
            // 0 = 3★, 1 = 4★, 2 = 4★ UP, 3 = 5★, 4 = 5★ UP
            int displayRank = level switch
            {
                >= 3 => 5,
                1 or 2 => 4,
                _ => 3,
            };

            string occKey = $"{poolId}|{dateStr}|{itemType}|{itemName}|{level}";
            int occ = occExplicit >= 0
                ? occExplicit
                : (occCounter.TryGetValue(occKey, out int prev) ? prev + 1 : 0);
            occCounter[occKey] = occ;

            long tsSec = new DateTimeOffset(time).ToUnixTimeSeconds();
            byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes($"{occKey}|{occ}"));
            long lowBits = BitConverter.ToUInt16(h, 0);
            long id = (tsSec * 100_000L) + ((poolId % 10) * 10_000L) + (lowBits % 10_000L);
            while (!seenIds.Add(id))
            {
                id++;
            }

            results.Add(new GachaLogItem
            {
                Uid = uid,
                Id = id,
                Name = itemName,
                Time = time,
                ItemId = ComputeStableItemId(itemName, itemType),
                ItemType = string.IsNullOrWhiteSpace(itemType) ? poolName : itemType,
                RankType = displayRank,
                GachaType = poolId,
                Count = 1,
                Lang = string.IsNullOrWhiteSpace(lang) ? "zh-cn" : lang,
            });
        }
    }

    private static int ClassifyPoolName(string poolName)
    {
        if (poolName.Contains("首演", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("Debut", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("新手", StringComparison.OrdinalIgnoreCase))
        {
            return PoolBeginner;
        }
        if (poolName.Contains("限时独白", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("限時獨白", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("Limited-Time Monologue", StringComparison.OrdinalIgnoreCase))
        {
            return PoolLimitedWeapon;
        }
        if (poolName.Contains("固定剧目", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("固定劇目", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("Standard Repertoire", StringComparison.OrdinalIgnoreCase))
        {
            return PoolStandardCharacter;
        }
        if (poolName.Contains("固定独白", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("固定獨白", StringComparison.OrdinalIgnoreCase)
            || poolName.Contains("Standard Monologue", StringComparison.OrdinalIgnoreCase))
        {
            return PoolStandardWeapon;
        }
        return PoolLimitedCharacter;
    }

    private static string NormalizeRedirectUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        // Fix HTML entity mangling when copied from embedded browser error pages (documented in silver-palace-toolkit)
        return raw.Trim()
            .Replace("®", "&reg", StringComparison.Ordinal)
            .Replace("×", "&times", StringComparison.Ordinal);
    }

    private sealed record RedirectUrlInfo(Uri RedirectUri, string Host, int PoolId, long RoleId, string Lang);

    private static bool IsPublisherUri(Uri? uri) =>
        uri is { Scheme: "https", IsDefaultPort: true } && uri.UserInfo.Length == 0 &&
        (uri.IdnHost.Equals(DefaultHost, StringComparison.OrdinalIgnoreCase) ||
         uri.IdnHost.EndsWith(".silverpalacegame.com", StringComparison.OrdinalIgnoreCase) ||
         uri.IdnHost.EndsWith(".leyuansu.com", StringComparison.OrdinalIgnoreCase));

    private static bool TryParseRedirectUrl(string input, out RedirectUrlInfo info)
    {
        info = null!;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            return false;
        }
        if (!IsPublisherUri(uri) || !uri.AbsolutePath.TrimEnd('/').EndsWith("/gacha/redirect", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        int poolId = int.TryParse(query["pool_id"], out int pid) ? pid : PoolLimitedCharacter;
        long roleId = long.TryParse(query["role_id"], out long rid) && rid > 0 ? rid : DefaultImportedUid;
        string lang = string.IsNullOrWhiteSpace(query["lang"]) ? "c_zh" : query["lang"]!;
        string host = string.IsNullOrWhiteSpace(uri.Host) ? DefaultHost : uri.Host;

        info = new RedirectUrlInfo(uri, host, poolId, roleId, lang);
        return true;
    }

    private static string? ExtractJsVar(Regex regex, string html)
    {
        var m = regex.Match(html);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static int ComputeStableItemId(string itemName, string itemType)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{itemType}:{itemName}"));
        return BitConverter.ToInt32(hash, 0) & 0x7FFFFFFF;
    }

    private static long ParseLongOrDefault(JsonElement prop, long fallback)
    {
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long n) && n > 0)
        {
            return n;
        }
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out long s) && s > 0)
        {
            return s;
        }
        return fallback;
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

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        return client;
    }
}
