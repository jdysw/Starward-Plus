using Starward.Core;
using Starward.Core.Gacha;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Platforms.Gacha;

/// <summary>
/// Arknights (明日方舟 CN) gacha provider.
/// References verified open-source implementations:
/// - Gordenghost/arklog (https://github.com/Gordenghost/arklog)
/// - xqf946/gacha-query (https://github.com/xqf946/gacha-query)
/// - AceDroidX/arknights-gacha-export
///
/// How users obtain input (pasted into Starward's "输入 URL" dialog):
/// 1. Log into https://ak.hypergryph.com/user/home in browser
/// 2. Open https://web-api.hypergryph.com/account/info/hg (or .../account/info/ak-b for Bilibili server)
/// 3. Copy the entire JSON text (or just the token string) and paste into Starward's "输入 URL".
///
/// Current official API (replaces deprecated /user/api/inquiry/gacha):
/// - POST ak.{host}/user/api/role/login -> sets ak-user-center cookie
/// - GET  ak.{host}/user/api/inquiry/gacha/cate?uid=... (with x-role-token + ak-user-center cookie)
/// - GET  ak.{host}/user/api/inquiry/gacha/history?uid=...&amp;category=...&amp;size=50[&amp;pos=...&amp;gachaTs=...]
/// </summary>
public sealed class ArknightsGachaProvider : IPlatformGachaProvider
{
    public const int PoolStandard = 201;
    public const int PoolClassic = 202;
    public const int PoolLimited = 203;

    private const string Host = HypergryphAccountClient.DefaultHost;

    private static string AkBaseUrl => $"https://ak.{Host}";
    private static string RoleLoginUrl => $"{AkBaseUrl}/user/api/role/login";
    private static string CateUrl => $"{AkBaseUrl}/user/api/inquiry/gacha/cate";
    private static string HistoryUrl => $"{AkBaseUrl}/user/api/inquiry/gacha/history";

    private static readonly IReadOnlyList<PlatformGachaType> Pools =
    [
        new(PoolStandard, "标准寻访", 51, 99),
        new(PoolClassic, "中坚寻访", 51, 99),
        new(PoolLimited, "限定寻访", 51, 99),
    ];

    public string GameKey => "arknights";

    public string DisplayTitle => "寻访记录";

    public IReadOnlyList<PlatformGachaType> QueryGachaTypes => Pools;

    public int SoftPity => 51;

    public int HardPity => 99;

    public bool Supports(GameBiz gameBiz)
    {
        return string.Equals(gameBiz.Value, PlatformIds.BizArknightsCN, StringComparison.OrdinalIgnoreCase);
    }

    public PlatformAccountDescriptor? GetOfficialLoginAccount(GameBiz gameBiz)
    {
        return Supports(gameBiz) ? HypergryphAccountClient.CreateHypergryphCnDescriptor() : null;
    }

    public string? ExtractGachaUrlFromInstallPath(GameBiz gameBiz, string? installPath)
    {
        // Arknights CN has no local webview gacha log file; users paste the official account token
        // copied from https://web-api.hypergryph.com/account/info/hg (or /ak-b) into "输入 URL".
        return null;
    }

    public async Task<long> ResolveUidAsync(string gachaUrl, CancellationToken cancellationToken = default)
    {
        if (!HypergryphAccountClient.TryExtractAccountToken(gachaUrl, out string accountToken, out _))
        {
            throw new InvalidOperationException(
                "明日方舟无本地抽卡日志，请点击「输入 URL」并粘贴官网账号令牌：\n" +
                "1. 浏览器登录 https://ak.hypergryph.com/user/home\n" +
                "2. 同浏览器打开 https://web-api.hypergryph.com/account/info/hg（B 服打开 .../account/info/ak-b）\n" +
                "3. 复制页面上的整段文字粘贴到输入框。");
        }

        using var http = CreateHttpClient(out _);
        var creds = await HypergryphAccountClient.ExchangeAccountTokenAsync(http, accountToken, "arknights", Host, cancellationToken).ConfigureAwait(false);
        return creds.Uid;
    }

    public async Task<List<GachaLogItem>> FetchGachaLogAsync(
        string gachaUrl,
        long existingMaxId,
        bool fetchAll,
        string? lang,
        IProgress<(IGachaType GachaType, int Page)>? progress,
        CancellationToken cancellationToken = default)
    {
        if (!HypergryphAccountClient.TryExtractAccountToken(gachaUrl, out string accountToken, out _))
        {
            throw new InvalidOperationException("请先在「输入 URL」中粘贴从官网获取的鹰角账号令牌。");
        }

        using var http = CreateHttpClient(out var cookies);

        // 1. Exchange account token -> u8_token + uid
        var creds = await HypergryphAccountClient.ExchangeAccountTokenAsync(http, accountToken, "arknights", Host, cancellationToken).ConfigureAwait(false);

        // 2. Role login to obtain ak-user-center cookie
        using (var loginResp = await http.PostAsJsonAsync(
            RoleLoginUrl,
            new
            {
                token = creds.U8Token,
                source_from = "",
                share_type = "",
                share_by = "",
            },
            cancellationToken).ConfigureAwait(false))
        {
            string loginText = await loginResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            HypergryphAccountClient.EnsureNotHtml(loginText, "明日方舟角色登录接口");
            CheckArknightsError(loginText, "角色登录");
        }

        bool hasCookie = cookies.GetCookies(new Uri(AkBaseUrl))
            .Cast<Cookie>()
            .Any(c => string.Equals(c.Name, "ak-user-center", StringComparison.OrdinalIgnoreCase));
        if (!hasCookie)
        {
            throw new InvalidOperationException("角色登录未返回 ak-user-center Cookie，请重新登录官网并复制最新令牌。");
        }

        // 3. Query available gacha categories
        var categories = await FetchCategoriesAsync(http, creds, cancellationToken).ConfigureAwait(false);
        if (categories.Count == 0)
        {
            categories = ["normal", "classic"];
        }

        var results = new List<GachaLogItem>();
        var seenIds = new HashSet<long>();
        var poolLookup = Pools.ToDictionary(p => p.Value);

        // 4. Paginate each category independently (never use a global watermark across categories)
        foreach (string category in categories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int mappedPoolId = ClassifyCategory(category);
            var gachaType = poolLookup[mappedPoolId];

            string? cursorPos = null;
            string? cursorTs = null;
            int page = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                page++;
                progress?.Report((gachaType, page));

                string url = $"{HistoryUrl}?uid={Uri.EscapeDataString(creds.UidText)}&category={Uri.EscapeDataString(category)}&size=50";
                if (!string.IsNullOrEmpty(cursorPos) && !string.IsNullOrEmpty(cursorTs))
                {
                    url += $"&pos={Uri.EscapeDataString(cursorPos)}&gachaTs={Uri.EscapeDataString(cursorTs)}";
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("x-role-token", creds.U8Token);

                using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                string text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                HypergryphAccountClient.EnsureNotHtml(text, "明日方舟寻访记录接口");
                CheckArknightsError(text, $"拉取 {category} 寻访记录");

                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    break;
                }

                bool hasMore = data.TryGetProperty("hasMore", out var hm) && hm.ValueKind == JsonValueKind.True;
                if (!data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
                {
                    break;
                }

                string? lastPos = null;
                string? lastTs = null;

                foreach (var entry in list.EnumerateArray())
                {
                    string charName = HypergryphAccountClient.GetString(entry, "charName") ?? "";
                    string charId = HypergryphAccountClient.GetString(entry, "charId") ?? "";
                    string poolName = HypergryphAccountClient.GetString(entry, "poolName") ?? gachaType.LocalizedName;
                    int rawRarity = HypergryphAccountClient.GetInt(entry, "rarity", 2);
                    int pos = HypergryphAccountClient.GetInt(entry, "pos", 0);
                    string tsRaw = HypergryphAccountClient.GetString(entry, "gachaTs") ?? "0";

                    lastPos = pos.ToString();
                    lastTs = tsRaw;

                    long tsMs = NormalizeTimestampMs(tsRaw);
                    DateTime time = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).ToLocalTime().DateTime;

                    // Arknights rarity is 0-based: 5 = 6★, 4 = 5★, 3 = 4★, 2 = 3★.
                    // Map to Starward's 5 / 4 / 3 display tiers so 6★ renders as gold and 5★ as purple.
                    int displayRank = rawRarity switch
                    {
                        >= 5 => 5,
                        4 => 4,
                        _ => 3,
                    };

                    // Monotonic collision-free ID: (timestamp_ms * 1000) + (pool_offset * 100) + pos (0..99).
                    // Preserves exact chronological and intra-10-pull ordering while keeping duplicate 3★ operators distinct.
                    long id = (tsMs * 1000L) + ((mappedPoolId - 200) * 100L) + Math.Clamp(pos, 0, 99);
                    while (!seenIds.Add(id))
                    {
                        id++;
                    }

                    results.Add(new GachaLogItem
                    {
                        Uid = creds.Uid,
                        Id = id,
                        Name = charName,
                        Time = time,
                        ItemId = ComputeStableItemId(charId, charName),
                        ItemType = poolName,
                        RankType = displayRank,
                        GachaType = mappedPoolId,
                        Count = 1,
                        Lang = string.IsNullOrWhiteSpace(lang) ? "zh-cn" : lang,
                    });
                }

                if (!hasMore || string.IsNullOrEmpty(lastTs) || (lastTs == cursorTs && lastPos == cursorPos))
                {
                    break;
                }

                cursorPos = lastPos;
                cursorTs = lastTs;
                await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            }
        }

        results.Sort((a, b) => a.Id.CompareTo(b.Id));
        return results;
    }

    private static async Task<List<string>> FetchCategoriesAsync(
        HttpClient http,
        HypergryphAccountClient.RoleCredentials creds,
        CancellationToken cancellationToken)
    {
        var list = new List<string>();
        string url = $"{CateUrl}?uid={Uri.EscapeDataString(creds.UidText)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("x-role-token", creds.U8Token);

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        HypergryphAccountClient.EnsureNotHtml(text, "明日方舟卡池分类接口");
        CheckArknightsError(text, "获取卡池分类");

        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                string? id = item.ValueKind == JsonValueKind.String
                    ? item.GetString()
                    : HypergryphAccountClient.GetString(item, "id")
                        ?? HypergryphAccountClient.GetString(item, "category")
                        ?? HypergryphAccountClient.GetString(item, "key");
                if (!string.IsNullOrWhiteSpace(id) && !list.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(id);
                }
            }
        }
        return list;
    }

    private static int ClassifyCategory(string category)
    {
        if (category.Contains("classic", StringComparison.OrdinalIgnoreCase))
        {
            return PoolClassic;
        }
        if (category.Contains("normal", StringComparison.OrdinalIgnoreCase))
        {
            return PoolStandard;
        }
        // Conservative rule from arklog: all festival/limited/collab/unknown categories map to Limited
        // so they never pollute Standard or Classic carryover pity counts.
        return PoolLimited;
    }

    private static void CheckArknightsError(string responseText, string action)
    {
        using var doc = JsonDocument.Parse(responseText);
        var root = doc.RootElement;

        // Auth failure responses bypass code/status and return {"message":"未登录","reason":"UN_LOGIN"} or "MissingCookie"
        string? reason = HypergryphAccountClient.GetString(root, "reason");
        if (!string.IsNullOrWhiteSpace(reason))
        {
            string msg = HypergryphAccountClient.GetString(root, "message") ?? reason;
            throw new InvalidOperationException($"明日方舟{action}鉴权失败（{reason}: {msg}），请重新登录官网并复制最新令牌。");
        }

        if (root.TryGetProperty("code", out _))
        {
            int code = HypergryphAccountClient.GetInt(root, "code", 0);
            if (code != 0)
            {
                string msg = HypergryphAccountClient.GetString(root, "msg") ?? HypergryphAccountClient.GetString(root, "message") ?? $"code={code}";
                throw new InvalidOperationException($"明日方舟{action}失败（{msg}）。");
            }
        }
    }

    private static long NormalizeTimestampMs(string raw)
    {
        if (!long.TryParse(raw, out long value) || value <= 0)
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        if (value < 10_000_000_000L)
        {
            value *= 1000L;
        }
        return value;
    }

    private static int ComputeStableItemId(string charId, string charName)
    {
        string key = string.IsNullOrWhiteSpace(charId) ? charName : charId;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return BitConverter.ToInt32(hash, 0) & 0x7FFFFFFF;
    }

    private static HttpClient CreateHttpClient(out CookieContainer cookies)
    {
        cookies = new CookieContainer();
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", $"{AkBaseUrl}/user/home");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", AkBaseUrl);
        return client;
    }
}
