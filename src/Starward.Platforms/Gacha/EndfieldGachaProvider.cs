using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.Gacha;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace Starward.Platforms.Gacha;

/// <summary>
/// Arknights: Endfield (明日方舟：终末地) Headhunting History provider.
/// Supports extracting ef-webview URL/token from HGWebview.log (or manual URL/token input)
/// and querying all 4 character pools + weapon pools via Hypergryph / Gryphline webview APIs.
/// </summary>
public sealed partial class EndfieldGachaProvider : IPlatformGachaProvider
{
    private const string CnHost = "https://ef-webview.hypergryph.com";
    private const string GlobalHost = "https://ef-webview.gryphline.com";

    private static readonly (PlatformGachaType Pool, string PoolTypeCode)[] CharacterPools =
    [
        (new PlatformGachaType(101, "特许寻访", 65, 80), "E_CharacterGachaPoolType_Special"),
        (new PlatformGachaType(102, "辉光庆典", 65, 80), "E_CharacterGachaPoolType_Joint"),
        (new PlatformGachaType(103, "基础寻访", 65, 80), "E_CharacterGachaPoolType_Standard"),
        (new PlatformGachaType(104, "启程寻访", 40, 50), "E_CharacterGachaPoolType_Beginner"),
    ];

    private static readonly PlatformGachaType WeaponPoolType = new(105, "武库申领", 65, 80);

    private readonly ILogger<EndfieldGachaProvider> _logger;
    private readonly HttpClient _httpClient;

    public EndfieldGachaProvider(ILogger<EndfieldGachaProvider> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
    }

    public bool Supports(GameBiz gameBiz)
    {
        return gameBiz.Value is PlatformIds.BizEndfieldCN or PlatformIds.BizEndfieldGlobal;
    }

    public PlatformAccountDescriptor? GetOfficialLoginAccount(GameBiz gameBiz)
    {
        if (string.Equals(gameBiz.Value, PlatformIds.BizEndfieldCN, StringComparison.OrdinalIgnoreCase))
        {
            return HypergryphAccountClient.CreateHypergryphCnDescriptor();
        }
        if (string.Equals(gameBiz.Value, PlatformIds.BizEndfieldGlobal, StringComparison.OrdinalIgnoreCase))
        {
            return HypergryphAccountClient.CreateGryphlineGlobalDescriptor();
        }
        return null;
    }

    public string GameKey => "endfield";

    public string DisplayTitle => "寻访记录";

    public int SoftPity => 65;

    public int HardPity => 80;

    public IReadOnlyList<PlatformGachaType> QueryGachaTypes { get; } =
    [
        .. CharacterPools.Select(x => x.Pool),
        WeaponPoolType,
    ];

    [GeneratedRegex(@"https://ef-webview\.(hypergryph|gryphline)\.com/[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex EndfieldUrlRegex();

    public string? ExtractGachaUrlFromInstallPath(GameBiz gameBiz, string? installPath)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool isGlobal = gameBiz.Value == PlatformIds.BizEndfieldGlobal;
        string[] candidateFiles = isGlobal
            ? [
                Path.Combine(userProfile, @"AppData\LocalLow\Gryphline\Endfield\sdklogs\HGWebview.log"),
                Path.Combine(userProfile, @"AppData\LocalLow\Gryphline\Endfield\sdklogs\HGWebview.txt"),
              ]
            : [
                Path.Combine(userProfile, @"AppData\LocalLow\Hypergryph\Endfield\sdklogs\HGWebview.log"),
                Path.Combine(userProfile, @"AppData\LocalLow\Hypergryph\Endfield\sdklogs\HGWebview.txt"),
              ];

        foreach (string file in candidateFiles.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                string content = reader.ReadToEnd();
                MatchCollection matches = EndfieldUrlRegex().Matches(content);
                for (int i = matches.Count - 1; i >= 0; i--)
                {
                    string candidate = matches[i].Value.Trim();
                    if (candidate.Contains("token=", StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read Endfield HGWebview log at {File}", file);
            }
        }

        return null;
    }

    public async Task<long> ResolveUidAsync(string gachaUrl, CancellationToken cancellationToken = default)
    {
        if (HypergryphAccountClient.TryExtractAccountToken(gachaUrl, out string accountToken, out bool isJson) && isJson)
        {
            bool isGlobal = IsGlobalAccountTokenPayload(gachaUrl);
            string host = isGlobal ? HypergryphAccountClient.GlobalHost : HypergryphAccountClient.DefaultHost;
            var creds = await HypergryphAccountClient.ExchangeAccountTokenAsync(_httpClient, accountToken, "endfield", host, cancellationToken).ConfigureAwait(false);
            return creds.Uid;
        }
        var parsed = ParseEndfieldUrl(gachaUrl);
        return parsed.Uid;
    }

    public async Task<List<GachaLogItem>> FetchGachaLogAsync(
        string gachaUrl,
        long existingMaxId,
        bool fetchAll,
        string? lang,
        IProgress<(IGachaType GachaType, int Page)>? progress,
        CancellationToken cancellationToken = default)
    {
        ParsedEndfieldUrl parsed;
        if (HypergryphAccountClient.TryExtractAccountToken(gachaUrl, out string accountToken, out bool isJson) && isJson)
        {
            bool isGlobal = IsGlobalAccountTokenPayload(gachaUrl);
            string host = isGlobal ? HypergryphAccountClient.GlobalHost : HypergryphAccountClient.DefaultHost;
            var creds = await HypergryphAccountClient.ExchangeAccountTokenAsync(_httpClient, accountToken, "endfield", host, cancellationToken).ConfigureAwait(false);
            parsed = new ParsedEndfieldUrl(isGlobal ? GlobalHost : CnHost, isGlobal, creds.U8Token, isGlobal ? "2" : "1", isGlobal ? "en-us" : "zh-cn", creds.Uid);
        }
        else
        {
            parsed = ParseEndfieldUrl(gachaUrl);
        }
        string apiLang = NormalizeLang(lang, parsed.Lang, parsed.IsGlobal);
        List<GachaLogItem> results = [];
        int succeededPools = 0;
        Exception? firstError = null;

        // 1. Character pools
        foreach (var (pool, poolTypeCode) in CharacterPools)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var poolItems = await FetchPagedRecordsAsync(
                    parsed,
                    pool,
                    $"{parsed.Host}/api/record/char?lang={Uri.EscapeDataString(apiLang)}&token={Uri.EscapeDataString(parsed.Token)}&server_id={Uri.EscapeDataString(parsed.ServerId)}&pool_type={Uri.EscapeDataString(poolTypeCode)}",
                    isWeapon: false,
                    apiLang,
                    progress,
                    cancellationToken).ConfigureAwait(false);
                succeededPools++;
                results.AddRange(poolItems);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (succeededPools > 0)
            {
                _logger.LogWarning(ex, "Endfield character pool {Pool} failed", poolTypeCode);
                firstError ??= ex;
            }
        }

        // 2. Weapon pools
        try
        {
            string weaponPoolListUrl = $"{parsed.Host}/api/record/weapon/pool?lang={Uri.EscapeDataString(apiLang)}&token={Uri.EscapeDataString(parsed.Token)}&server_id={Uri.EscapeDataString(parsed.ServerId)}";
            using var poolResp = await _httpClient.GetAsync(weaponPoolListUrl, cancellationToken).ConfigureAwait(false);
            poolResp.EnsureSuccessStatusCode();
            using var poolDoc = JsonDocument.Parse(await poolResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (TryGetInt(poolDoc.RootElement, "code", out int code) && code == 0 && poolDoc.RootElement.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement wp in dataEl.EnumerateArray())
                {
                    string? poolId = GetString(wp, "poolId") ?? GetString(wp, "pool_id");
                    if (string.IsNullOrWhiteSpace(poolId))
                    {
                        continue;
                    }
                    var weaponItems = await FetchPagedRecordsAsync(
                        parsed,
                        WeaponPoolType,
                        $"{parsed.Host}/api/record/weapon?lang={Uri.EscapeDataString(apiLang)}&token={Uri.EscapeDataString(parsed.Token)}&server_id={Uri.EscapeDataString(parsed.ServerId)}&pool_id={Uri.EscapeDataString(poolId)}",
                        isWeapon: true,
                        apiLang,
                        progress,
                        cancellationToken).ConfigureAwait(false);
                    succeededPools++;
                    results.AddRange(weaponItems);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (succeededPools > 0)
        {
            _logger.LogWarning(ex, "Endfield weapon pools failed");
            firstError ??= ex;
        }

        if (succeededPools == 0 && firstError is not null)
        {
            throw firstError;
        }

        return results;
    }

    private async Task<List<GachaLogItem>> FetchPagedRecordsAsync(
        ParsedEndfieldUrl parsed,
        PlatformGachaType pool,
        string baseUrl,
        bool isWeapon,
        string apiLang,
        IProgress<(IGachaType GachaType, int Page)>? progress,
        CancellationToken cancellationToken)
    {
        List<GachaLogItem> items = [];
        string? seqId = null;
        const int maxPages = 200;

        for (int page = 1; page <= maxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((pool, page));

            string url = string.IsNullOrWhiteSpace(seqId) ? baseUrl : $"{baseUrl}&seq_id={Uri.EscapeDataString(seqId)}";
            using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            if (!TryGetInt(doc.RootElement, "code", out int code) || code != 0)
            {
                string msg = GetString(doc.RootElement, "msg") ?? $"Endfield API error {code}";
                throw new InvalidOperationException($"终末地寻访记录接口返回错误（{code}: {msg}），请检查寻访链接或 Token 是否过期。");
            }

            if (!doc.RootElement.TryGetProperty("data", out JsonElement dataEl) || dataEl.ValueKind != JsonValueKind.Object)
            {
                break;
            }

            if (!dataEl.TryGetProperty("list", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            int pageCount = 0;
            string? lastSeqId = null;
            foreach (JsonElement entry in listEl.EnumerateArray())
            {
                pageCount++;
                string? rawSeq = GetString(entry, "seqId");
                if (!string.IsNullOrWhiteSpace(rawSeq))
                {
                    lastSeqId = rawSeq;
                }

                long parsedSeq = long.TryParse(rawSeq, NumberStyles.Integer, CultureInfo.InvariantCulture, out long s) ? s : 0;
                long rawTs = GetInt64(entry, "gachaTs");
                DateTime pullTime = NormalizeUnixTime(rawTs);
                int rawRarity = GetInt(entry, "rarity");
                // Map Endfield 6★/5★/4★ -> Starward's 5/4/3 card tiers so pity/gold/purple stats work natively.
                int normalizedRank = Math.Clamp(rawRarity > 0 ? rawRarity - 1 : 3, 3, 5);

                string name = isWeapon
                    ? (GetString(entry, "weaponName") ?? GetString(entry, "name") ?? "")
                    : (GetString(entry, "charName") ?? GetString(entry, "name") ?? "");
                string rawItemId = isWeapon
                    ? (GetString(entry, "weaponId") ?? "")
                    : (GetString(entry, "charId") ?? "");

                // Offset char vs weapon seqId space so they never collide in SQLite PRIMARY KEY (GameKey, Uid, Id)
                long idOffset = isWeapon ? 2_000_000_000_000L : 1_000_000_000_000L;
                long syntheticId = parsedSeq > 0
                    ? idOffset + parsedSeq
                    : new DateTimeOffset(pullTime, TimeSpan.FromHours(8)).ToUnixTimeSeconds() * 1_000_000L + (pool.Value * 1000L) + pageCount;

                int numericItemId = int.TryParse(rawItemId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iid)
                    ? iid
                    : (BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes($"{pool.Value}:{name}")), 0) & 0x7FFFFFFF);

                items.Add(new GachaLogItem
                {
                    Uid = parsed.Uid,
                    Id = syntheticId,
                    GachaType = pool.Value,
                    Name = name,
                    ItemType = isWeapon ? "武器" : "干员",
                    RankType = normalizedRank,
                    Time = pullTime,
                    ItemId = numericItemId,
                    Count = 1,
                    Lang = apiLang,
                });
            }

            bool hasMore = dataEl.TryGetProperty("hasMore", out JsonElement hasMoreEl) && hasMoreEl.ValueKind == JsonValueKind.True;
            if (!hasMore || pageCount == 0 || string.IsNullOrWhiteSpace(lastSeqId) || lastSeqId == seqId)
            {
                break;
            }

            seqId = lastSeqId;
            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        return items;
    }

    private static ParsedEndfieldUrl ParseEndfieldUrl(string input)
    {
        string trimmed = input.Trim();
        bool isGlobal = false;
        string host = CnHost;
        string token = "";
        string serverId = "1";
        string lang = "zh-cn";
        long uid = 0;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            isGlobal = uri.Host.Contains("gryphline", StringComparison.OrdinalIgnoreCase);
            host = isGlobal ? GlobalHost : CnHost;
            var query = HttpUtility.ParseQueryString(uri.Query);
            token = query["token"] ?? query["u8_token"] ?? "";
            serverId = query["server_id"] ?? (isGlobal ? "2" : "1");
            lang = query["lang"] ?? (isGlobal ? "en-us" : "zh-cn");
            _ = long.TryParse(query["uid"], NumberStyles.Integer, CultureInfo.InvariantCulture, out uid);
        }
        else if (!trimmed.Contains(' ') && trimmed.Length >= 16)
        {
            // Allow pasting raw u8_token directly
            token = trimmed;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("无法从输入中解析出终末地寻访 token。请粘贴完整寻访链接或有效 u8_token。");
        }

        if (uid <= 0)
        {
            // Stable positive synthetic UID scoped by server_id when webview URL omits numeric uid
            uid = long.TryParse(serverId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sid) && sid > 0
                ? 100_000_000L + sid
                : 100_000_001L;
        }

        return new ParsedEndfieldUrl(host, isGlobal, token, serverId, lang, uid);
    }

    private static string NormalizeLang(string? requestedLang, string? urlLang, bool isGlobal)
    {
        string candidate = !string.IsNullOrWhiteSpace(requestedLang) ? requestedLang
            : !string.IsNullOrWhiteSpace(urlLang) ? urlLang
            : isGlobal ? "en-us" : "zh-cn";
        return candidate.ToLowerInvariant();
    }

    private static DateTime NormalizeUnixTime(long ts)
    {
        try
        {
            if (ts <= 0)
            {
                return DateTime.Now;
            }
            DateTimeOffset dto = ts > 10_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(ts)
                : DateTimeOffset.FromUnixTimeSeconds(ts);
            if (dto.Year < 2020 || dto.Year > 2100)
            {
                return DateTime.Now;
            }
            return dto.LocalDateTime;
        }
        catch
        {
            return DateTime.Now;
        }
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out JsonElement v))
        {
            return null;
        }
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static bool TryGetInt(JsonElement el, string prop, out int value)
    {
        value = 0;
        if (!el.TryGetProperty(prop, out JsonElement v))
        {
            return false;
        }
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out value))
        {
            return true;
        }
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        return false;
    }

    private static int GetInt(JsonElement el, string prop) => TryGetInt(el, prop, out int v) ? v : 0;

    private static long GetInt64(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out JsonElement v))
        {
            return 0;
        }
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l))
        {
            return l;
        }
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
        {
            return l;
        }
        return 0;
    }

    private static bool IsGlobalAccountTokenPayload(string raw)
    {
        return raw.Contains("\"region\":\"global\"", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("gryphline", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ParsedEndfieldUrl(
        string Host,
        bool IsGlobal,
        string Token,
        string ServerId,
        string Lang,
        long Uid);
}
