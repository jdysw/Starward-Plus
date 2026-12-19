using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Platforms.DailyNote;
using Starward.Platforms.Gacha;
using System.Text.Json;

namespace Starward.Platforms.GameRecord;

/// <summary>
/// GameRecord overview provider for Wuthering Waves CN (鸣潮国服) via KuroBBS (库街区).
/// Combines gamer/role/list + gamer/widget/game3/refresh (fallback getData) and gracefully enriches
/// from aki/roleBox/akiBox/baseData when available.
/// </summary>
public sealed class KuroGameRecordProvider : IPlatformGameRecordProvider
{
    private const string DefaultCnServerId = "76402e5b20be2c39f095a152090afddc";
    private const string RoleListUrl = "https://api.kurobbs.com/gamer/role/list";
    private const string WidgetRefreshUrl = "https://api.kurobbs.com/gamer/widget/game3/refresh";
    private const string WidgetGetDataUrl = "https://api.kurobbs.com/gamer/widget/game3/getData";
    private const string LegacyBaseDataUrl = "https://api.kurobbs.com/gamer/roleBox/aki/baseData";
    private const string KuroOrigin = "https://web-static.kurobbs.com";
    private const string KuroSignInWebUrl = "https://web-static.kurobbs.com/events2.0/index.html#/mc-month-sign/home";

    private readonly ILogger<KuroGameRecordProvider> _logger;
    private readonly HttpClient _httpClient;

    public KuroGameRecordProvider(ILogger<KuroGameRecordProvider> logger, HttpClient httpClient)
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
            PublisherKey: KuroDailyNoteProvider.PublisherKeyKuroCn,
            DisplayName: "库街区（鸣潮国服）",
            LoginUrl: KuroSignInWebUrl,
            OfficialTokenProbeUrl: KuroSignInWebUrl,
            Host: "kurobbs.com",
            IsGlobal: false);
    }

    public async Task<PlatformGameRecordOverview> GetOverviewAsync(
        GameBiz gameBiz,
        string tokenPayload,
        CancellationToken cancellationToken = default)
    {
        string token = ExtractToken(tokenPayload);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("库街区令牌无效，请重新登录。");
        }

        // 1. Role list (verified endpoint with roleNum, phantomPercent, achievementCount, gameLevel)
        using var roleDoc = await PostKuroAsync(RoleListUrl, token, new Dictionary<string, string> { ["gameId"] = "3" }, cancellationToken).ConfigureAwait(false);
        int roleCode = GetInt(roleDoc.RootElement, "code", -1);
        if (roleCode == 220) throw new InvalidOperationException("库街区登录已过期（code=220），请重新登录。");
        if (roleCode != 200) throw new InvalidOperationException(GetString(roleDoc.RootElement, "msg") ?? $"获取库街区角色列表失败 (code={roleCode})");

        JsonElement? chosenRole = null;
        if (roleDoc.RootElement.TryGetProperty("data", out var roleArr) && roleArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in roleArr.EnumerateArray())
            {
                if (GetInt(item, "gameId", 0) != 3) continue;
                if (chosenRole is null || GetBool(item, "isDefault"))
                {
                    chosenRole = item;
                    if (GetBool(item, "isDefault")) break;
                }
            }
        }
        if (chosenRole is not JsonElement roleEl)
        {
            throw new InvalidOperationException("当前库街区账号未绑定鸣潮角色。");
        }

        string roleId = GetString(roleEl, "roleId") ?? string.Empty;
        string roleName = GetString(roleEl, "roleName") ?? "漂泊者";
        string serverId = GetString(roleEl, "serverId") ?? DefaultCnServerId;
        string serverName = GetString(roleEl, "serverName") ?? "鸣潮";
        int level = GetInt(roleEl, "gameLevel", 0);
        int roleNum = GetInt(roleEl, "roleNum", 0);
        int achievementCount = GetInt(roleEl, "achievementCount", 0);
        double phantomPercent = GetDouble(roleEl, "phantomPercent", 0);
        string? avatarUrl = GetString(roleEl, "gameHeadUrl");

        var summary = new List<PlatformGameRecordStat>
        {
            new("联觉等级", $"Lv.{level}"),
            new("共鸣者数量", $"{roleNum}"),
            new("声骸收集", $"{phantomPercent * 100:F1}%"),
            new("已达成成就", $"{achievementCount}"),
        };

        var extraSections = new List<PlatformGameRecordSection>();

        // 2. Widget data (energy, storeEnergy, liveness, tower, slashTower, weekly, weeklyRouge, battlePass)
        try
        {
            var widgetForm = new Dictionary<string, string>
            {
                ["gameId"] = "3",
                ["roleId"] = roleId,
                ["serverId"] = serverId,
                ["type"] = "2",
                ["sizeType"] = "1",
            };
            JsonDocument? widgetDoc = null;
            try
            {
                var doc = await PostKuroAsync(WidgetRefreshUrl, token, widgetForm, cancellationToken).ConfigureAwait(false);
                if (GetInt(doc.RootElement, "code", -1) == 200) widgetDoc = doc;
                else doc.Dispose();
            }
            catch { }

            widgetDoc ??= await PostKuroAsync(WidgetGetDataUrl, token, widgetForm, cancellationToken).ConfigureAwait(false);
            using (widgetDoc)
            {
                if (GetInt(widgetDoc.RootElement, "code", -1) == 200
                    && widgetDoc.RootElement.TryGetProperty("data", out var wd)
                    && wd.ValueKind == JsonValueKind.Object)
                {
                    var dailyItems = new List<PlatformGameRecordStat>();
                    AddWidgetStat(dailyItems, wd, "energyData", "结晶波片");
                    AddWidgetStat(dailyItems, wd, "storeEnergyData", "结晶单质");
                    AddWidgetStat(dailyItems, wd, "livenessData", "每日活跃度");
                    if (wd.TryGetProperty("battlePassData", out var bpArr) && bpArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var bp in bpArr.EnumerateArray())
                        {
                            string? bpName = GetString(bp, "name");
                            int cur = GetInt(bp, "cur", 0);
                            int total = GetInt(bp, "total", 0);
                            if (!string.IsNullOrWhiteSpace(bpName) && total > 0)
                            {
                                dailyItems.Add(new PlatformGameRecordStat(bpName, $"{cur} / {total}"));
                            }
                        }
                    }
                    if (dailyItems.Count > 0)
                    {
                        extraSections.Add(new PlatformGameRecordSection("实时状态与电台", dailyItems));
                    }

                    var endgameItems = new List<PlatformGameRecordStat>();
                    AddWidgetStat(endgameItems, wd, "towerData", "逆境深塔");
                    AddWidgetStat(endgameItems, wd, "slashTowerData", "冥歌海墟");
                    AddWidgetStat(endgameItems, wd, "weeklyData", "战歌重奏");
                    AddWidgetStat(endgameItems, wd, "weeklyRougeData", "千道门扉的异想");
                    if (endgameItems.Count > 0)
                    {
                        extraSections.Add(new PlatformGameRecordSection("高难挑战与周常", endgameItems));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enrich WuWa overview from widget data.");
        }

        // 3. Optional baseData enrichment (activeDays, worldLevel, chests)
        try
        {
            var baseForm = new Dictionary<string, string>
            {
                ["gameId"] = "3",
                ["roleId"] = roleId,
                ["serverId"] = serverId,
            };
            using var baseDoc = await PostKuroAsync(LegacyBaseDataUrl, token, baseForm, cancellationToken).ConfigureAwait(false);
            if (GetInt(baseDoc.RootElement, "code", -1) == 200
                && baseDoc.RootElement.TryGetProperty("data", out var bd)
                && bd.ValueKind == JsonValueKind.Object)
            {
                int activeDays = GetInt(bd, "activeDays", 0);
                int worldLevel = GetInt(bd, "worldLevel", 0);
                if (activeDays > 0)
                {
                    summary.Add(new PlatformGameRecordStat("活跃天数", $"{activeDays} 天", worldLevel > 0 ? $"索拉等级 {worldLevel}" : null));
                }
                if (bd.TryGetProperty("boxList", out var boxes) && boxes.ValueKind == JsonValueKind.Array)
                {
                    var boxItems = new List<PlatformGameRecordStat>();
                    foreach (var box in boxes.EnumerateArray())
                    {
                        string? bName = GetString(box, "boxName");
                        int num = GetInt(box, "num", 0);
                        if (!string.IsNullOrWhiteSpace(bName))
                        {
                            boxItems.Add(new PlatformGameRecordStat(bName, $"{num}"));
                        }
                    }
                    if (boxItems.Count > 0)
                    {
                        extraSections.Add(new PlatformGameRecordSection("奇藏箱收集", boxItems));
                    }
                }
            }
        }
        catch { }

        var quickLinks = new List<PlatformQuickLink>
        {
            new("库街区月签到", KuroSignInWebUrl, "打开库街区鸣潮每日签到页"),
        };

        return new PlatformGameRecordOverview
        {
            GameBiz = gameBiz,
            PublisherKey = KuroDailyNoteProvider.PublisherKeyKuroCn,
            RoleId = roleId,
            RoleName = roleName,
            ServerId = serverId,
            ServerName = serverName,
            Level = level,
            AvatarUrl = avatarUrl,
            SummaryStats = summary,
            ExtraSections = extraSections,
            QuickLinks = quickLinks,
            UpdatedAt = DateTimeOffset.Now,
        };
    }

    private async Task<JsonDocument> PostKuroAsync(string url, string token, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.TryAddWithoutValidation("token", token);
        req.Headers.TryAddWithoutValidation("source", "android");
        req.Headers.TryAddWithoutValidation("devcode", "Starward-KuroClient");
        req.Headers.TryAddWithoutValidation("origin", KuroOrigin);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/127.0.6533.2 Mobile Safari/537.36 Kuro/2.2.0 KuroGameBox/2.2.0");
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(text);
    }

    private static void AddWidgetStat(List<PlatformGameRecordStat> target, JsonElement data, string propName, string defaultLabel)
    {
        if (!data.TryGetProperty(propName, out var obj) || obj.ValueKind != JsonValueKind.Object) return;
        string label = GetString(obj, "name") ?? defaultLabel;
        int cur = GetInt(obj, "cur", 0);
        int total = GetInt(obj, "total", 0);
        string? rawVal = GetString(obj, "value");
        if (total > 0)
        {
            target.Add(new PlatformGameRecordStat(label, $"{cur} / {total}"));
        }
        else if (!string.IsNullOrWhiteSpace(rawVal))
        {
            target.Add(new PlatformGameRecordStat(label, rawVal));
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
            return GetString(doc.RootElement, "token") ?? GetString(doc.RootElement, "content") ?? string.Empty;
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

    private static double GetDouble(JsonElement el, string prop, double defaultValue)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return defaultValue;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d)) return d;
        if (val.ValueKind == JsonValueKind.String && double.TryParse(val.GetString(), out double parsed)) return parsed;
        return defaultValue;
    }

    private static bool GetBool(JsonElement el, string prop)
    {
        return el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty(prop, out var val)
            && val.ValueKind == JsonValueKind.True;
    }
}
