using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.Gacha;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Web;

namespace Starward.Platforms.Gacha;

/// <summary>
/// Wuthering Waves (鸣潮) Convene History provider.
/// Supports both legacy plaintext and XOR-obfuscated Client.log extraction (CN &amp; Global)
/// and Kuro's official /gacha/record/query POST endpoint across all 13 card pool types.
/// </summary>
public sealed partial class WutheringWavesGachaProvider : IPlatformGachaProvider
{
    private const string CnApiUrl = "https://gmserver-api.aki-game2.com/gacha/record/query";
    private const string GlobalApiUrl = "https://gmserver-api.aki-game2.net/gacha/record/query";

    private readonly ILogger<WutheringWavesGachaProvider> _logger;
    private readonly HttpClient _httpClient;

    public WutheringWavesGachaProvider(ILogger<WutheringWavesGachaProvider> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
    }

    public bool Supports(GameBiz gameBiz)
    {
        return gameBiz.Value is PlatformIds.BizWuwaCN or PlatformIds.BizWuwaGlobal;
    }

    public string GameKey => "wuwa";

    public string DisplayTitle => "唤取记录";

    public int SoftPity => 66;

    public int HardPity => 80;

    public IReadOnlyList<PlatformGachaType> QueryGachaTypes { get; } =
    [
        new(1, "角色活动唤取", 66, 80),
        new(2, "武器活动唤取", 66, 80),
        new(3, "角色常驻唤取", 66, 80),
        new(4, "武器常驻唤取", 66, 80),
        new(5, "新手唤取", 40, 50),
        new(6, "新手自选唤取", 66, 80),
        new(7, "感恩定向唤取", 66, 80),
        new(8, "角色新旅唤取", 66, 80),
        new(9, "武器新旅唤取", 66, 80),
        new(10, "角色联动唤取", 66, 80),
        new(11, "武器联动唤取", 66, 80),
        new(12, "角色忆旅唤取", 66, 80),
        new(13, "武器忆旅唤取", 66, 80),
    ];

    [GeneratedRegex(@"https://aki-gm-resources(-oversea)?\.aki-game\.(net|com)/aki/gacha/index\.html#/record[^""\s\r\n']*", RegexOptions.IgnoreCase)]
    private static partial Regex ConveneUrlRegex();

    public string? ExtractGachaUrlFromInstallPath(GameBiz gameBiz, string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            return null;
        }

        List<string> roots = [installPath];
        string nested = Path.Combine(installPath, "Wuthering Waves Game");
        if (Directory.Exists(nested))
        {
            roots.Add(nested);
        }

        List<(string Path, bool IsClientLog, DateTime LastWriteTime)> candidates = [];
        foreach (string root in roots)
        {
            AddIfExists(candidates, Path.Combine(root, @"Client\Saved\Logs\Client.log"), isClientLog: true);
            AddIfExists(candidates, Path.Combine(root, @"Client\Binaries\Win64\ThirdParty\KrPcSdk_Mainland\KRSDKRes\KRSDKWebView\debug.log"), isClientLog: false);
            AddIfExists(candidates, Path.Combine(root, @"Client\Binaries\Win64\ThirdParty\KrPcSdk_Global\KRSDKRes\KRSDKWebView\debug.log"), isClientLog: false);
        }

        foreach (var candidate in candidates.OrderByDescending(x => x.LastWriteTime))
        {
            try
            {
                byte[] rawBytes = ReadSharedBytes(candidate.Path);
                if (candidate.IsClientLog)
                {
                    // Wuthering Waves 3.4+ applies byte-wise XOR obfuscation to Client.log.
                    byte[] decodedBytes = DecodeClientLogXor(rawBytes);
                    string? decodedUrl = ExtractLastConveneUrl(Encoding.UTF8.GetString(decodedBytes));
                    if (!string.IsNullOrWhiteSpace(decodedUrl))
                    {
                        return decodedUrl;
                    }
                }

                string? plainUrl = ExtractLastConveneUrl(Encoding.UTF8.GetString(rawBytes));
                if (!string.IsNullOrWhiteSpace(plainUrl))
                {
                    return plainUrl;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read Wuthering Waves log at {Path}", candidate.Path);
            }
        }

        return null;
    }

    public Task<long> ResolveUidAsync(string gachaUrl, CancellationToken cancellationToken = default)
    {
        var parsed = ParseConveneUrl(gachaUrl);
        if (long.TryParse(parsed.PlayerId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long uid) && uid > 0)
        {
            return Task.FromResult(uid);
        }
        throw new InvalidOperationException("无法从鸣潮唤取链接中解析出有效的 player_id。请确认链接完整，或在游戏中重新打开一次唤取历史页面。");
    }

    public async Task<List<GachaLogItem>> FetchGachaLogAsync(
        string gachaUrl,
        long existingMaxId,
        bool fetchAll,
        string? lang,
        IProgress<(IGachaType GachaType, int Page)>? progress,
        CancellationToken cancellationToken = default)
    {
        var parsed = ParseConveneUrl(gachaUrl);
        if (!long.TryParse(parsed.PlayerId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long uid) || uid <= 0)
        {
            throw new InvalidOperationException("无效的鸣潮唤取链接：缺少有效的 player_id。");
        }

        string languageCode = NormalizeLanguageCode(lang, parsed.LanguageCode, parsed.IsGlobal);
        List<GachaLogItem> allItems = [];
        int succeededPools = 0;
        Exception? firstError = null;

        foreach (PlatformGachaType pool in QueryGachaTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((pool, 1));

            try
            {
                var requestBody = new WuwaGachaRequest
                {
                    PlayerId = parsed.PlayerId,
                    CardPoolId = parsed.CardPoolId,
                    CardPoolType = pool.Value,
                    ServerId = parsed.ServerId,
                    LanguageCode = languageCode,
                    RecordId = parsed.RecordId,
                };

                using var response = await _httpClient.PostAsJsonAsync(parsed.ApiEndpoint, requestBody, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                WuwaGachaResponse? payload = await response.Content.ReadFromJsonAsync<WuwaGachaResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (payload is null)
                {
                    continue;
                }

                if (payload.Code != 0)
                {
                    string message = string.IsNullOrWhiteSpace(payload.Message) ? $"Kuro API error {payload.Code}" : payload.Message;
                    // Auth / expired recordId error should surface immediately if no pool succeeded yet
                    if (succeededPools == 0 && (payload.Code == -1 || message.Contains("expire", StringComparison.OrdinalIgnoreCase) || message.Contains("过期") || message.Contains("invalid", StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException($"鸣潮唤取链接已失效（{message}），请在游戏中重新打开唤取历史页面后重试。");
                    }
                    firstError ??= new InvalidOperationException($"卡池 {pool.LocalizedName} 拉取失败：{message}");
                    continue;
                }

                succeededPools++;
                if (payload.Data is { Count: > 0 } rawList)
                {
                    // Kuro returns newest-first; reverse to chronological order so 10-pull sequence indices are deterministic.
                    rawList.Reverse();
                    Dictionary<long, int> secondCounters = new();

                    foreach (WuwaGachaRecord record in rawList)
                    {
                        DateTime pullTime = ParseKuroTime(record.Time);
                        long unixSeconds = new DateTimeOffset(pullTime, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
                        int drawSeq = secondCounters.TryGetValue(unixSeconds, out int count) ? count + 1 : 1;
                        secondCounters[unixSeconds] = drawSeq;

                        // Deterministic monotonic ID: unixSeconds * 1e9 + poolType * 1e5 + drawSeq
                        long syntheticId = unixSeconds * 1_000_000_000L + (pool.Value % 10_000L) * 100_000L + (drawSeq % 10_000L);

                        allItems.Add(new GachaLogItem
                        {
                            Uid = uid,
                            Id = syntheticId,
                            GachaType = pool.Value,
                            Name = record.Name ?? "",
                            ItemType = record.ResourceType ?? "",
                            RankType = record.QualityLevel,
                            Time = pullTime,
                            ItemId = record.ResourceId,
                            Count = record.Count > 0 ? record.Count : 1,
                            Lang = languageCode,
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (succeededPools > 0)
            {
                _logger.LogWarning(ex, "Wuthering Waves pool {PoolType} ({PoolName}) failed, continuing remaining pools", pool.Value, pool.LocalizedName);
                firstError ??= ex;
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        if (succeededPools == 0 && firstError is not null)
        {
            throw firstError;
        }

        return allItems;
    }

    private static void AddIfExists(List<(string Path, bool IsClientLog, DateTime LastWriteTime)> list, string path, bool isClientLog)
    {
        if (File.Exists(path))
        {
            list.Add((path, isClientLog, File.GetLastWriteTimeUtc(path)));
        }
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] DecodeClientLogXor(byte[] source)
    {
        byte[] decoded = new byte[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            byte b = source[i];
            decoded[i] = (byte)(b ^ (((b & 1) != 0) ? 0xA5 : 0xEF));
        }
        return decoded;
    }

    private static string? ExtractLastConveneUrl(string content)
    {
        MatchCollection matches = ConveneUrlRegex().Matches(content);
        if (matches.Count == 0)
        {
            return null;
        }
        return matches[^1].Value.Trim();
    }

    private static ParsedConveneUrl ParseConveneUrl(string gachaUrl)
    {
        string trimmed = gachaUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            throw new InvalidOperationException("输入的鸣潮唤取链接格式无效。");
        }

        string queryPart = string.Empty;
        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            int qIndex = uri.Fragment.IndexOf('?');
            if (qIndex >= 0 && qIndex + 1 < uri.Fragment.Length)
            {
                queryPart = uri.Fragment[(qIndex + 1)..];
            }
        }
        if (string.IsNullOrEmpty(queryPart) && !string.IsNullOrEmpty(uri.Query))
        {
            queryPart = uri.Query.TrimStart('?');
        }

        var query = HttpUtility.ParseQueryString(queryPart);
        string playerId = query["player_id"] ?? "";
        string recordId = query["record_id"] ?? "";
        string serverId = query["svr_id"] ?? "";
        string cardPoolId = query["resources_id"] ?? "";
        string lang = query["lang"] ?? "";

        if (string.IsNullOrWhiteSpace(playerId) || string.IsNullOrWhiteSpace(recordId) || string.IsNullOrWhiteSpace(serverId))
        {
            throw new InvalidOperationException("鸣潮唤取链接缺少必要参数（player_id / record_id / svr_id）。请确保复制了完整的链接。");
        }

        bool isGlobal = uri.Host.Contains("oversea", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".net", StringComparison.OrdinalIgnoreCase);

        return new ParsedConveneUrl(
            isGlobal ? GlobalApiUrl : CnApiUrl,
            isGlobal,
            playerId,
            cardPoolId,
            serverId,
            recordId,
            lang);
    }

    private static string NormalizeLanguageCode(string? requestedLang, string? urlLang, bool isGlobal)
    {
        string candidate = !string.IsNullOrWhiteSpace(requestedLang) ? requestedLang
            : !string.IsNullOrWhiteSpace(urlLang) ? urlLang
            : isGlobal ? "en" : "zh-Hans";

        return candidate.ToLowerInvariant() switch
        {
            "zh-cn" or "zh-hans" => "zh-Hans",
            "zh-tw" or "zh-hk" or "zh-hant" => "zh-Hant",
            "en" or "en-us" => "en",
            "ja" or "ja-jp" => "ja",
            "ko" or "ko-kr" => "ko",
            _ => candidate,
        };
    }

    private static DateTime ParseKuroTime(string? timeText)
    {
        if (DateTime.TryParseExact(timeText, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
        {
            return dt;
        }
        if (DateTime.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            return dt;
        }
        return DateTime.Now;
    }

    private sealed record ParsedConveneUrl(
        string ApiEndpoint,
        bool IsGlobal,
        string PlayerId,
        string CardPoolId,
        string ServerId,
        string RecordId,
        string LanguageCode);

    private sealed class WuwaGachaRequest
    {
        [JsonPropertyName("playerId")]
        public string PlayerId { get; set; } = "";

        [JsonPropertyName("cardPoolId")]
        public string CardPoolId { get; set; } = "";

        [JsonPropertyName("cardPoolType")]
        public int CardPoolType { get; set; }

        [JsonPropertyName("serverId")]
        public string ServerId { get; set; } = "";

        [JsonPropertyName("languageCode")]
        public string LanguageCode { get; set; } = "zh-Hans";

        [JsonPropertyName("recordId")]
        public string RecordId { get; set; } = "";
    }

    private sealed class WuwaGachaResponse
    {
        [JsonPropertyName("code")]
        public int Code { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("data")]
        public List<WuwaGachaRecord>? Data { get; set; }
    }

    private sealed class WuwaGachaRecord
    {
        [JsonPropertyName("cardPoolType")]
        public string? CardPoolType { get; set; }

        [JsonPropertyName("resourceId")]
        public int ResourceId { get; set; }

        [JsonPropertyName("qualityLevel")]
        public int QualityLevel { get; set; }

        [JsonPropertyName("resourceType")]
        public string? ResourceType { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonPropertyName("time")]
        public string? Time { get; set; }
    }
}
