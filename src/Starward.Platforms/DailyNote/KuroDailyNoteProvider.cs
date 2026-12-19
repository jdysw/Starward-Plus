using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Platforms.Gacha;
using System.Text.Json;

namespace Starward.Platforms.DailyNote;

/// <summary>
/// DailyNote &amp; Daily Check-in provider for Wuthering Waves CN (鸣潮国服) via KuroBBS (库街区).
/// References verified open-source API documentation:
/// - TomyJan/Kuro-API-Collection (gamer/role/list, gamer/widget/game3/refresh, encourage/signIn/v2)
/// </summary>
public sealed class KuroDailyNoteProvider : IPlatformDailyNoteProvider
{
    public const string PublisherKeyKuroCn = "kurobbs_cn";
    private const string DefaultCnServerId = "76402e5b20be2c39f095a152090afddc";

    private const string RoleListUrl = "https://api.kurobbs.com/gamer/role/list";
    private const string WidgetRefreshUrl = "https://api.kurobbs.com/gamer/widget/game3/refresh";
    private const string WidgetGetDataUrl = "https://api.kurobbs.com/gamer/widget/game3/getData";
    private const string SignInUrl = "https://api.kurobbs.com/encourage/signIn/v2";
    private const string KuroOrigin = "https://web-static.kurobbs.com";
    private const string KuroSignInWebUrl = "https://web-static.kurobbs.com/events2.0/index.html#/mc-month-sign/home";

    private readonly ILogger<KuroDailyNoteProvider> _logger;
    private readonly HttpClient _httpClient;

    public KuroDailyNoteProvider(ILogger<KuroDailyNoteProvider> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
    }

    public bool Supports(GameBiz gameBiz)
    {
        return string.Equals(gameBiz.Value, PlatformIds.BizWuwaCN, StringComparison.OrdinalIgnoreCase);
    }

    public PlatformAccountDescriptor GetLoginAccount(GameBiz gameBiz)
    {
        return new PlatformAccountDescriptor(
            PublisherKey: PublisherKeyKuroCn,
            DisplayName: "库街区（鸣潮国服）",
            LoginUrl: KuroSignInWebUrl,
            OfficialTokenProbeUrl: KuroSignInWebUrl,
            Host: "kurobbs.com",
            IsGlobal: false);
    }

    public async Task<PlatformDailyNoteData> GetDailyNoteAsync(
        GameBiz gameBiz,
        string tokenPayload,
        CancellationToken cancellationToken = default)
    {
        string token = ExtractToken(tokenPayload);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("库街区令牌无效，请重新登录。");
        }

        var role = await GetDefaultWuwaRoleAsync(token, cancellationToken).ConfigureAwait(false);
        using var widgetDoc = await FetchWidgetDataAsync(token, role.RoleId, role.ServerId, cancellationToken).ConfigureAwait(false);

        int code = GetInt(widgetDoc.RootElement, "code", -1);
        if (code == 220)
        {
            throw new InvalidOperationException("库街区登录已过期（code=220），请重新登录。");
        }
        if (code != 200 || !widgetDoc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            string msg = GetString(widgetDoc.RootElement, "msg") ?? $"获取鸣潮便笺失败 (code={code})";
            throw new InvalidOperationException(msg);
        }

        int curEnergy = 0;
        int maxEnergy = 240;
        DateTimeOffset? fullRecovery = null;
        if (data.TryGetProperty("energyData", out var energy) && energy.ValueKind == JsonValueKind.Object)
        {
            curEnergy = GetInt(energy, "cur", 0);
            maxEnergy = GetInt(energy, "total", 240);
            long refreshTs = GetLong(energy, "refreshTimeStamp", 0);
            if (refreshTs > 0)
            {
                fullRecovery = DateTimeOffset.FromUnixTimeSeconds(refreshTs);
            }
        }

        var metrics = new List<PlatformDailyNoteMetric>();
        TryAddWidgetMetric(metrics, data, "storeEnergyData", "结晶单质", highlightWhenIncomplete: false);
        TryAddWidgetMetric(metrics, data, "livenessData", "每日活跃度", highlightWhenIncomplete: true);
        TryAddWidgetMetric(metrics, data, "towerData", "逆境深塔", highlightWhenIncomplete: false);
        TryAddWidgetMetric(metrics, data, "slashTowerData", "冥歌海墟", highlightWhenIncomplete: false);
        TryAddWidgetMetric(metrics, data, "weeklyData", "战歌重奏", highlightWhenIncomplete: false);
        TryAddWidgetMetric(metrics, data, "weeklyRougeData", "千道门扉的异想", highlightWhenIncomplete: false);

        if (data.TryGetProperty("battlePassData", out var bpArr) && bpArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var bp in bpArr.EnumerateArray())
            {
                string? bpName = GetString(bp, "name");
                int cur = GetInt(bp, "cur", 0);
                int total = GetInt(bp, "total", 0);
                if (!string.IsNullOrWhiteSpace(bpName) && total > 0)
                {
                    metrics.Add(new PlatformDailyNoteMetric(bpName, $"{cur} / {total}"));
                }
            }
        }

        bool hasSignIn = GetBool(data, "hasSignIn");
        string? signInTxt = GetString(data, "signInTxt");

        return new PlatformDailyNoteData
        {
            GameBiz = gameBiz,
            PublisherKey = PublisherKeyKuroCn,
            RoleId = GetString(data, "roleId") ?? role.RoleId,
            RoleName = GetString(data, "roleName") ?? role.RoleName,
            ServerId = GetString(data, "serverId") ?? role.ServerId,
            ServerName = GetString(data, "serverName") ?? role.ServerName,
            LevelText = !string.IsNullOrWhiteSpace(role.GameLevel) ? $"Lv.{role.GameLevel}" : string.Empty,
            AvatarUrl = role.GameHeadUrl,
            ExtraUserId = GetString(data, "userId") ?? role.UserId,
            StaminaName = "结晶波片",
            CurrentStamina = curEnergy,
            MaxStamina = maxEnergy,
            FullRecoveryTime = fullRecovery,
            StaminaSubText = PlatformDailyNoteData.FormatRecoveryText(curEnergy, maxEnergy, fullRecovery),
            SupportsCheckIn = true,
            HasCheckedInToday = hasSignIn,
            CheckInHint = signInTxt,
            Metrics = metrics,
            UpdatedAt = DateTimeOffset.Now,
        };
    }

    public async Task<PlatformCheckInResult> CheckInAsync(
        GameBiz gameBiz,
        string tokenPayload,
        PlatformDailyNoteData? cachedNote = null,
        CancellationToken cancellationToken = default)
    {
        string token = ExtractToken(tokenPayload);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new PlatformCheckInResult(false, false, "库街区令牌无效，请重新登录。");
        }

        string roleId = cachedNote?.RoleId ?? string.Empty;
        string serverId = cachedNote?.ServerId ?? DefaultCnServerId;
        string userId = cachedNote?.ExtraUserId ?? string.Empty;

        if (string.IsNullOrWhiteSpace(roleId) || string.IsNullOrWhiteSpace(userId))
        {
            var role = await GetDefaultWuwaRoleAsync(token, cancellationToken).ConfigureAwait(false);
            roleId = role.RoleId;
            serverId = role.ServerId;
            userId = role.UserId;
        }

        var form = new Dictionary<string, string>
        {
            ["gameId"] = "3",
            ["serverId"] = serverId,
            ["roleId"] = roleId,
            ["userId"] = userId,
            ["reqMonth"] = DateTime.Now.Month.ToString("D2"),
        };

        using var req = CreateKuroRequest(SignInUrl, token, form);
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);

        int code = GetInt(doc.RootElement, "code", -1);
        string msg = GetString(doc.RootElement, "msg") ?? string.Empty;
        if (code == 1511)
        {
            return new PlatformCheckInResult(true, true, "今日已完成库街区鸣潮签到");
        }
        if (code == 200)
        {
            return new PlatformCheckInResult(true, false, "库街区鸣潮签到成功");
        }
        if (code == 220)
        {
            return new PlatformCheckInResult(false, false, "库街区登录已过期或触发风控，请重新登录");
        }
        return new PlatformCheckInResult(false, false, string.IsNullOrWhiteSpace(msg) ? $"签到失败 (code={code})" : msg);
    }

    private sealed record KuroRole(string UserId, string RoleId, string RoleName, string ServerId, string ServerName, string? GameLevel, string? GameHeadUrl);

    private async Task<KuroRole> GetDefaultWuwaRoleAsync(string token, CancellationToken ct)
    {
        var form = new Dictionary<string, string> { ["gameId"] = "3" };
        using var req = CreateKuroRequest(RoleListUrl, token, form);
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);

        int code = GetInt(doc.RootElement, "code", -1);
        if (code == 220)
        {
            throw new InvalidOperationException("库街区登录已过期（code=220），请重新登录。");
        }
        if (code != 200)
        {
            throw new InvalidOperationException(GetString(doc.RootElement, "msg") ?? $"获取库街区角色列表失败 (code={code})");
        }

        if (doc.RootElement.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            JsonElement? chosen = null;
            foreach (var item in list.EnumerateArray())
            {
                if (GetInt(item, "gameId", 0) != 3) continue;
                if (chosen is null || GetBool(item, "isDefault"))
                {
                    chosen = item;
                    if (GetBool(item, "isDefault")) break;
                }
            }
            if (chosen is JsonElement role)
            {
                return new KuroRole(
                    GetString(role, "userId") ?? string.Empty,
                    GetString(role, "roleId") ?? string.Empty,
                    GetString(role, "roleName") ?? "漂泊者",
                    GetString(role, "serverId") ?? DefaultCnServerId,
                    GetString(role, "serverName") ?? "鸣潮",
                    GetString(role, "gameLevel"),
                    GetString(role, "gameHeadUrl"));
            }
        }
        throw new InvalidOperationException("当前库街区账号未绑定鸣潮角色。");
    }

    private async Task<JsonDocument> FetchWidgetDataAsync(string token, string roleId, string serverId, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["gameId"] = "3",
            ["roleId"] = roleId,
            ["serverId"] = serverId,
            ["type"] = "2",
            ["sizeType"] = "1",
        };

        try
        {
            using var req = CreateKuroRequest(WidgetRefreshUrl, token, form);
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var doc = JsonDocument.Parse(text);
            if (GetInt(doc.RootElement, "code", -1) == 200)
            {
                return doc;
            }
            doc.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Kuro widget refresh failed, falling back to getData.");
        }

        using var fallbackReq = CreateKuroRequest(WidgetGetDataUrl, token, form);
        using var fallbackResp = await _httpClient.SendAsync(fallbackReq, ct).ConfigureAwait(false);
        string fallbackText = await fallbackResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(fallbackText);
    }

    private static HttpRequestMessage CreateKuroRequest(string url, string token, Dictionary<string, string> form)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.TryAddWithoutValidation("token", token);
        req.Headers.TryAddWithoutValidation("source", "android");
        req.Headers.TryAddWithoutValidation("devcode", "Starward-KuroClient");
        req.Headers.TryAddWithoutValidation("origin", KuroOrigin);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/127.0.6533.2 Mobile Safari/537.36 Kuro/2.2.0 KuroGameBox/2.2.0");
        return req;
    }

    private static void TryAddWidgetMetric(List<PlatformDailyNoteMetric> metrics, JsonElement data, string propName, string defaultLabel, bool highlightWhenIncomplete)
    {
        if (!data.TryGetProperty(propName, out var obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        string label = GetString(obj, "name") ?? defaultLabel;
        int cur = GetInt(obj, "cur", 0);
        int total = GetInt(obj, "total", 0);
        string? rawValue = GetString(obj, "value");
        if (total > 0)
        {
            metrics.Add(new PlatformDailyNoteMetric(label, $"{cur} / {total}", IsHighlight: highlightWhenIncomplete && cur < total));
        }
        else if (!string.IsNullOrWhiteSpace(rawValue))
        {
            metrics.Add(new PlatformDailyNoteMetric(label, rawValue));
        }
    }

    private static string ExtractToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        if (!trimmed.StartsWith('{')) return trimmed;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return GetString(doc.RootElement, "token")
                ?? GetString(doc.RootElement, "content")
                ?? string.Empty;
        }
        catch
        {
            return trimmed;
        }
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return null;
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.GetRawText(),
            _ => null,
        };
    }

    private static int GetInt(JsonElement el, string prop, int defaultValue)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return defaultValue;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int i)) return i;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out int parsed)) return parsed;
        return defaultValue;
    }

    private static long GetLong(JsonElement el, string prop, long defaultValue)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return defaultValue;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out long l)) return l;
        if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), out long parsed)) return parsed;
        return defaultValue;
    }

    private static bool GetBool(JsonElement el, string prop)
    {
        return el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty(prop, out var val)
            && val.ValueKind == JsonValueKind.True;
    }
}
