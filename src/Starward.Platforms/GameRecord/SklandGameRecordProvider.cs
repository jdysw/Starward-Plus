using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Platforms.Gacha;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Platforms.GameRecord;

/// <summary>
/// GameRecord overview &amp; character roster provider for Hypergryph / Gryphline games:
/// - Arknights CN (明日方舟国服): Skland CN /api/v1/game/player/info
/// - Arknights: Endfield CN (终末地国服): Skland CN /api/v1/game/endfield/card/detail
/// - Arknights: Endfield Global (终末地国际服): Skport /api/v1/game/endfield/card/detail
/// </summary>
public sealed class SklandGameRecordProvider : IPlatformGameRecordProvider
{
    private const string SklandCnAppCode = "4ca99fa6b56cc2ba";
    private const string SkportGlobalAppCode = "6eb76d4e13aa36e6";

    private const string HgCnGrantUrl = "https://as.hypergryph.com/user/oauth2/v2/grant";
    private const string HgGlobalGrantUrl = "https://as.gryphline.com/user/oauth2/v2/grant";

    private const string SklandCnBase = "https://zonai.skland.com";
    private const string SkportGlobalBase = "https://zonai.skport.com";

    private readonly ILogger<SklandGameRecordProvider> _logger;
    private readonly HttpClient _httpClient;

    public SklandGameRecordProvider(ILogger<SklandGameRecordProvider> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
    }

    public bool Supports(GameBiz gameBiz)
    {
        return gameBiz.Value is PlatformIds.BizArknightsCN
            or PlatformIds.BizEndfieldCN
            or PlatformIds.BizEndfieldGlobal;
    }

    public PlatformAccountDescriptor GetLoginAccount(GameBiz gameBiz)
    {
        if (string.Equals(gameBiz.Value, PlatformIds.BizEndfieldGlobal, StringComparison.OrdinalIgnoreCase))
        {
            return HypergryphAccountClient.CreateGryphlineGlobalDescriptor();
        }
        return HypergryphAccountClient.CreateHypergryphCnDescriptor();
    }

    public async Task<PlatformGameRecordOverview> GetOverviewAsync(
        GameBiz gameBiz,
        string tokenPayload,
        CancellationToken cancellationToken = default)
    {
        string accountToken = ExtractAccountToken(tokenPayload);
        if (string.IsNullOrWhiteSpace(accountToken))
        {
            throw new InvalidOperationException("官方账号令牌无效，请重新登录。");
        }

        bool isGlobal = string.Equals(gameBiz.Value, PlatformIds.BizEndfieldGlobal, StringComparison.OrdinalIgnoreCase);
        bool isArknights = string.Equals(gameBiz.Value, PlatformIds.BizArknightsCN, StringComparison.OrdinalIgnoreCase);

        var session = await CreateSklandSessionAsync(accountToken, isGlobal, cancellationToken).ConfigureAwait(false);

        if (isArknights)
        {
            return await FetchArknightsOverviewAsync(gameBiz, session, cancellationToken).ConfigureAwait(false);
        }
        return await FetchEndfieldOverviewAsync(gameBiz, session, isGlobal, cancellationToken).ConfigureAwait(false);
    }

    private sealed record SklandSession(string Cred, string SignToken);

    private async Task<PlatformGameRecordOverview> FetchArknightsOverviewAsync(
        GameBiz gameBiz,
        SklandSession session,
        CancellationToken ct)
    {
        // 1. Binding
        using var bindDoc = await SendSignedAsync(
            session, HttpMethod.Get, SklandCnBase, "/api/v1/game/player/binding",
            string.Empty, string.Empty, isEndfield: false, isGlobal: false, skGameRole: null, ct).ConfigureAwait(false);
        EnsureCodeZero(bindDoc.RootElement, "获取明日方舟绑定角色失败");

        string uid = string.Empty;
        string nick = "博士";
        string channelId = "1";
        string channelName = "官服";
        if (bindDoc.RootElement.TryGetProperty("data", out var bd)
            && bd.TryGetProperty("list", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var app in list.EnumerateArray())
            {
                if (!string.Equals(GetString(app, "appCode"), "arknights", StringComparison.OrdinalIgnoreCase)) continue;
                if (app.TryGetProperty("bindingList", out var bindings) && bindings.ValueKind == JsonValueKind.Array)
                {
                    JsonElement? chosen = null;
                    foreach (var b in bindings.EnumerateArray())
                    {
                        if (chosen is null || GetBool(b, "isDefault"))
                        {
                            chosen = b;
                            if (GetBool(b, "isDefault")) break;
                        }
                    }
                    if (chosen is JsonElement item)
                    {
                        uid = GetString(item, "uid") ?? string.Empty;
                        nick = GetString(item, "nickName") ?? nick;
                        channelId = GetString(item, "channelMasterId") ?? channelId;
                        channelName = GetString(item, "channelName") ?? channelName;
                    }
                }
            }
        }
        if (string.IsNullOrWhiteSpace(uid))
        {
            throw new InvalidOperationException("当前鹰角账号未在森空岛绑定明日方舟角色。");
        }

        // 2. Player info
        string query = $"uid={Uri.EscapeDataString(uid)}";
        using var infoDoc = await SendSignedAsync(
            session, HttpMethod.Get, SklandCnBase, "/api/v1/game/player/info",
            query, string.Empty, isEndfield: false, isGlobal: false, skGameRole: null, ct).ConfigureAwait(false);
        EnsureCodeZero(infoDoc.RootElement, "获取明日方舟战绩失败");

        var data = infoDoc.RootElement.GetProperty("data");
        var status = data.TryGetProperty("status", out var st) ? st : default;
        string name = GetString(status, "name") ?? nick;
        int level = GetInt(status, "level", 0);
        string? mainStage = GetString(status, "mainStageProgress");
        long registerTs = GetLong(status, "registerTs", 0);

        // Build charInfoMap lookup
        var charMeta = new Dictionary<string, (string Name, int Rarity, string Profession)>(StringComparer.OrdinalIgnoreCase);
        if (data.TryGetProperty("charInfoMap", out var metaMap) && metaMap.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in metaMap.EnumerateObject())
            {
                string cName = GetString(prop.Value, "name") ?? prop.Name;
                int rarity = GetInt(prop.Value, "rarity", 0) + 1;
                string prof = MapArknightsProfession(GetString(prop.Value, "profession"));
                charMeta[prop.Name] = (cName, rarity, prof);
            }
        }

        // Parse operator roster
        var characters = new List<PlatformGameRecordCharacter>();
        if (data.TryGetProperty("chars", out var charsArr) && charsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ch in charsArr.EnumerateArray())
            {
                string charId = GetString(ch, "charId") ?? string.Empty;
                int cLevel = GetInt(ch, "level", 1);
                int evolve = GetInt(ch, "evolvePhase", 0);
                int pot = GetInt(ch, "potentialRank", 0) + 1;
                int skillLvl = GetInt(ch, "mainSkillLvl", 1);

                (string cName, int rarity, string prof) = charMeta.TryGetValue(charId, out var m)
                    ? m
                    : (charId, 4, string.Empty);

                characters.Add(new PlatformGameRecordCharacter(
                    Id: charId,
                    Name: cName,
                    Rarity: Math.Clamp(rarity, 1, 6),
                    Level: cLevel,
                    SubInfo: $"精{evolve} · 潜{pot} · 技{skillLvl}",
                    Profession: prof));
            }
        }
        characters.Sort((a, b) =>
        {
            int cmp = b.Rarity.CompareTo(a.Rarity);
            if (cmp != 0) return cmp;
            cmp = string.Compare(b.SubInfo, a.SubInfo, StringComparison.Ordinal);
            if (cmp != 0) return cmp;
            return b.Level.CompareTo(a.Level);
        });

        int skinCount = data.TryGetProperty("skins", out var skins) && skins.ValueKind == JsonValueKind.Array ? skins.GetArrayLength() : 0;
        int furnitureCount = data.TryGetProperty("building", out var bld) && bld.ValueKind == JsonValueKind.Object
            ? GetInt(bld, "furniture", 0)
            : 0;
        int sixStarCount = characters.Count(c => c.Rarity == 6);

        var summary = new List<PlatformGameRecordStat>
        {
            new("博士等级", $"Lv.{level}"),
            new("雇佣干员", $"{characters.Count}", sixStarCount > 0 ? $"六星 {sixStarCount} 名" : null),
            new("时装保有", $"{skinCount}"),
            new("家具保有", $"{furnitureCount}"),
        };
        if (registerTs > 0)
        {
            var regDate = DateTimeOffset.FromUnixTimeSeconds(registerTs).ToLocalTime();
            summary.Add(new PlatformGameRecordStat("入职日期", regDate.ToString("yyyy-MM-dd")));
        }

        var extraSections = new List<PlatformGameRecordSection>();

        // Routine & Campaign & Tower
        var combatItems = new List<PlatformGameRecordStat>();
        if (data.TryGetProperty("campaign", out var camp) && camp.TryGetProperty("reward", out var campRew))
        {
            combatItems.Add(new PlatformGameRecordStat("剿灭合成玉", $"{GetInt(campRew, "current", 0)} / {GetInt(campRew, "total", 0)}"));
        }
        if (data.TryGetProperty("routine", out var routine) && routine.ValueKind == JsonValueKind.Object)
        {
            if (routine.TryGetProperty("daily", out var daily))
            {
                combatItems.Add(new PlatformGameRecordStat("每日任务", $"{GetInt(daily, "current", 0)} / {GetInt(daily, "total", 0)}"));
            }
            if (routine.TryGetProperty("weekly", out var weekly))
            {
                combatItems.Add(new PlatformGameRecordStat("每周任务", $"{GetInt(weekly, "current", 0)} / {GetInt(weekly, "total", 0)}"));
            }
        }
        if (data.TryGetProperty("tower", out var tower) && tower.TryGetProperty("reward", out var twRew))
        {
            if (twRew.TryGetProperty("higherItem", out var hi))
            {
                combatItems.Add(new PlatformGameRecordStat("保全·数据增补条", $"{GetInt(hi, "current", 0)} / {GetInt(hi, "total", 0)}"));
            }
            if (twRew.TryGetProperty("lowerItem", out var lo))
            {
                combatItems.Add(new PlatformGameRecordStat("保全·数据增补仪", $"{GetInt(lo, "current", 0)} / {GetInt(lo, "total", 0)}"));
            }
        }
        if (combatItems.Count > 0)
        {
            extraSections.Add(new PlatformGameRecordSection("周期作战与任务", combatItems));
        }

        // Building
        if (bld.ValueKind == JsonValueKind.Object)
        {
            var bldItems = new List<PlatformGameRecordStat>();
            if (bld.TryGetProperty("labor", out var labor))
            {
                bldItems.Add(new PlatformGameRecordStat("无人机", $"{GetInt(labor, "value", 0)} / {GetInt(labor, "maxValue", 200)}"));
            }
            if (bld.TryGetProperty("tradings", out var tradings) && tradings.ValueKind == JsonValueKind.Array)
            {
                bldItems.Add(new PlatformGameRecordStat("贸易站数量", $"{tradings.GetArrayLength()}"));
            }
            if (bld.TryGetProperty("manufactures", out var mans) && mans.ValueKind == JsonValueKind.Array)
            {
                bldItems.Add(new PlatformGameRecordStat("制造站数量", $"{mans.GetArrayLength()}"));
            }
            if (bld.TryGetProperty("tiredChars", out var tired) && tired.ValueKind == JsonValueKind.Array)
            {
                bldItems.Add(new PlatformGameRecordStat("疲劳干员", $"{tired.GetArrayLength()} 人"));
            }
            if (bldItems.Count > 0)
            {
                extraSections.Add(new PlatformGameRecordSection("罗德岛基建", bldItems));
            }
        }

        return new PlatformGameRecordOverview
        {
            GameBiz = gameBiz,
            PublisherKey = HypergryphAccountClient.CreateHypergryphCnDescriptor().PublisherKey,
            RoleId = uid,
            RoleName = name,
            ServerId = channelId,
            ServerName = channelName,
            Level = level,
            MainProgress = string.IsNullOrWhiteSpace(mainStage) ? null : $"主线进度：{mainStage}",
            SummaryStats = summary,
            Characters = characters,
            ExtraSections = extraSections,
            UpdatedAt = DateTimeOffset.Now,
        };
    }

    private async Task<PlatformGameRecordOverview> FetchEndfieldOverviewAsync(
        GameBiz gameBiz,
        SklandSession session,
        bool isGlobal,
        CancellationToken ct)
    {
        string baseUrl = isGlobal ? SkportGlobalBase : SklandCnBase;

        // 1. Binding
        using var bindDoc = await SendSignedAsync(
            session, HttpMethod.Get, baseUrl, "/api/v1/game/player/binding",
            string.Empty, string.Empty, isEndfield: true, isGlobal: isGlobal, skGameRole: null, ct).ConfigureAwait(false);
        EnsureCodeZero(bindDoc.RootElement, "获取终末地绑定角色失败");

        string roleId = string.Empty;
        string serverId = string.Empty;
        string nick = "管理员";
        string serverName = isGlobal ? "Global" : "国服";
        int bindLevel = 0;

        if (bindDoc.RootElement.TryGetProperty("data", out var bd)
            && bd.TryGetProperty("list", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var app in list.EnumerateArray())
            {
                if (!string.Equals(GetString(app, "appCode"), "endfield", StringComparison.OrdinalIgnoreCase)) continue;
                if (app.TryGetProperty("bindingList", out var bindings) && bindings.ValueKind == JsonValueKind.Array)
                {
                    foreach (var b in bindings.EnumerateArray())
                    {
                        if (b.TryGetProperty("defaultRole", out var dr) && dr.ValueKind == JsonValueKind.Object)
                        {
                            string rid = GetString(dr, "roleId") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(rid))
                            {
                                roleId = rid;
                                serverId = GetString(dr, "serverId") ?? string.Empty;
                                nick = GetString(dr, "nickname") ?? GetString(dr, "nickName") ?? nick;
                                serverName = GetString(dr, "serverName") ?? serverName;
                                bindLevel = GetInt(dr, "level", 0);
                                break;
                            }
                        }
                        if (b.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var r in roles.EnumerateArray())
                            {
                                string rid = GetString(r, "roleId") ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(rid))
                                {
                                    roleId = rid;
                                    serverId = GetString(r, "serverId") ?? string.Empty;
                                    nick = GetString(r, "nickname") ?? GetString(r, "nickName") ?? nick;
                                    serverName = GetString(r, "serverName") ?? serverName;
                                    bindLevel = GetInt(r, "level", 0);
                                    break;
                                }
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(roleId)) break;
                    }
                }
            }
        }
        if (string.IsNullOrWhiteSpace(roleId))
        {
            throw new InvalidOperationException(isGlobal
                ? "当前 Gryphline 账号未在 Skport 绑定终末地角色。"
                : "当前鹰角账号未在森空岛绑定终末地角色。");
        }

        // 2. Card detail
        string query = $"roleId={Uri.EscapeDataString(roleId)}&serverId={Uri.EscapeDataString(serverId)}";
        string skGameRole = $"3_{roleId}_{serverId}";
        using var detailDoc = await SendSignedAsync(
            session, HttpMethod.Get, baseUrl, "/api/v1/game/endfield/card/detail",
            query, string.Empty, isEndfield: true, isGlobal: isGlobal, skGameRole: skGameRole, ct).ConfigureAwait(false);
        EnsureCodeZero(detailDoc.RootElement, "获取终末地战绩详情失败");

        var data = detailDoc.RootElement.GetProperty("data");
        var detail = data.TryGetProperty("detail", out var d) ? d : data;
        var baseInfo = detail.TryGetProperty("base", out var bi) ? bi : default;

        string name = GetString(baseInfo, "name") ?? nick;
        string srvName = GetString(baseInfo, "serverName") ?? serverName;
        int level = GetInt(baseInfo, "level", bindLevel);
        int worldLevel = GetInt(baseInfo, "worldLevel", 0);
        int charNum = GetInt(baseInfo, "charNum", 0);
        int weaponNum = GetInt(baseInfo, "weaponNum", 0);
        int docNum = GetInt(baseInfo, "docNum", 0);
        string? avatarUrl = GetString(baseInfo, "avatarUrl");
        string? mainMission = baseInfo.ValueKind == JsonValueKind.Object && baseInfo.TryGetProperty("mainMission", out var mm)
            ? GetString(mm, "description")
            : null;
        int achieveCount = detail.TryGetProperty("achieve", out var ach) ? GetInt(ach, "count", 0) : 0;

        // Parse Endfield characters
        var characters = new List<PlatformGameRecordCharacter>();
        if (detail.TryGetProperty("chars", out var charsArr) && charsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ch in charsArr.EnumerateArray())
            {
                var cd = ch.TryGetProperty("charData", out var cdo) ? cdo : default;
                string cId = GetString(ch, "id") ?? GetString(cd, "id") ?? string.Empty;
                string cName = GetString(cd, "name") ?? cId;
                int rarity = ParseEndfieldRarity(cd);
                int cLevel = GetInt(ch, "level", 1);
                int evolve = GetInt(ch, "evolvePhase", 0);
                int pot = GetInt(ch, "potentialLevel", 0);
                string? prof = cd.ValueKind == JsonValueKind.Object && cd.TryGetProperty("profession", out var po) ? GetString(po, "value") : null;
                string? elem = cd.ValueKind == JsonValueKind.Object && cd.TryGetProperty("property", out var pr) ? GetString(pr, "value") : null;
                string? cAvatar = GetString(cd, "avatarSqUrl") ?? GetString(cd, "avatarRtUrl");

                string? weaponInfo = null;
                if (ch.TryGetProperty("weapon", out var wp) && wp.ValueKind == JsonValueKind.Object)
                {
                    string? wpName = wp.TryGetProperty("weaponData", out var wd) ? GetString(wd, "name") : null;
                    int wpLv = GetInt(wp, "level", 0);
                    if (!string.IsNullOrWhiteSpace(wpName))
                    {
                        weaponInfo = wpLv > 0 ? $"{wpName} Lv.{wpLv}" : wpName;
                    }
                }

                characters.Add(new PlatformGameRecordCharacter(
                    Id: cId,
                    Name: cName,
                    Rarity: rarity,
                    Level: cLevel,
                    SubInfo: $"精英{evolve} · 潜能{pot}",
                    Profession: prof,
                    Element: elem,
                    AvatarUrl: cAvatar,
                    WeaponInfo: weaponInfo));
            }
        }
        characters.Sort((a, b) =>
        {
            int cmp = b.Rarity.CompareTo(a.Rarity);
            if (cmp != 0) return cmp;
            return b.Level.CompareTo(a.Level);
        });

        var summary = new List<PlatformGameRecordStat>
        {
            new("权限等階", $"Lv.{level}", worldLevel > 0 ? $"探索等级 {worldLevel}" : null),
            new("干员数量", $"{(charNum > 0 ? charNum : characters.Count)}"),
            new("武器数量", $"{weaponNum}"),
            new("光荣之路", $"{achieveCount}"),
        };
        if (docNum > 0)
        {
            summary.Add(new PlatformGameRecordStat("文档收集", $"{docNum}"));
        }

        var extraSections = new List<PlatformGameRecordSection>();

        // Domains / exploration
        if (detail.TryGetProperty("domain", out var domains) && domains.ValueKind == JsonValueKind.Array)
        {
            var domainItems = new List<PlatformGameRecordStat>();
            foreach (var dom in domains.EnumerateArray())
            {
                string dName = GetString(dom, "name") ?? "区域";
                int dLv = GetInt(dom, "level", 0);
                int chests = 0;
                int puzzles = 0;
                int blackboxes = 0;
                if (dom.TryGetProperty("collections", out var cols) && cols.ValueKind == JsonValueKind.Array)
                {
                    foreach (var col in cols.EnumerateArray())
                    {
                        chests += GetInt(col, "trchestCount", 0);
                        puzzles += GetInt(col, "puzzleCount", 0);
                        blackboxes += GetInt(col, "blackboxCount", 0);
                    }
                }
                string sub = $"储藏箱 {chests} · 谜质 {puzzles} · 黑匣子 {blackboxes}";
                domainItems.Add(new PlatformGameRecordStat(dName, $"Lv.{dLv}", sub));
            }
            if (domainItems.Count > 0)
            {
                extraSections.Add(new PlatformGameRecordSection("地区探索进度", domainItems));
            }
        }

        // Daily / Stamina / BP summary
        var dailyItems = new List<PlatformGameRecordStat>();
        if (detail.TryGetProperty("dungeon", out var dungeon) && dungeon.ValueKind == JsonValueKind.Object)
        {
            dailyItems.Add(new PlatformGameRecordStat("当前理智", $"{GetInt(dungeon, "curStamina", 0)} / {GetInt(dungeon, "maxStamina", 240)}"));
        }
        if (detail.TryGetProperty("dailyMission", out var dm) && dm.ValueKind == JsonValueKind.Object)
        {
            dailyItems.Add(new PlatformGameRecordStat("每日活跃度", $"{GetInt(dm, "dailyActivation", 0)} / {GetInt(dm, "maxDailyActivation", 100)}"));
        }
        if (detail.TryGetProperty("bpSystem", out var bp) && bp.ValueKind == JsonValueKind.Object)
        {
            dailyItems.Add(new PlatformGameRecordStat("通行证等级", $"Lv.{GetInt(bp, "curLevel", 0)} / {GetInt(bp, "maxLevel", 0)}"));
        }
        if (dailyItems.Count > 0)
        {
            extraSections.Add(new PlatformGameRecordSection("实时状态", dailyItems));
        }

        var quickLinks = new List<PlatformQuickLink>();
        if (isGlobal)
        {
            quickLinks.Add(new PlatformQuickLink("养成建议", "https://game.skport.com/tools/endfield/list?routeId=1", "Skport 官方工具"));
            quickLinks.Add(new PlatformQuickLink("编队推荐", "https://game.skport.com/tools/endfield/list?routeId=0", "Skport 官方工具"));
            quickLinks.Add(new PlatformQuickLink("互动地图", "https://game.skport.com/map/endfield", "Skport 官方工具"));
        }

        return new PlatformGameRecordOverview
        {
            GameBiz = gameBiz,
            PublisherKey = (isGlobal ? HypergryphAccountClient.CreateGryphlineGlobalDescriptor() : HypergryphAccountClient.CreateHypergryphCnDescriptor()).PublisherKey,
            RoleId = roleId,
            RoleName = name,
            ServerId = serverId,
            ServerName = srvName,
            Level = level,
            AvatarUrl = avatarUrl,
            MainProgress = string.IsNullOrWhiteSpace(mainMission) ? null : mainMission,
            SummaryStats = summary,
            Characters = characters,
            ExtraSections = extraSections,
            QuickLinks = quickLinks,
            UpdatedAt = DateTimeOffset.Now,
        };
    }

    private async Task<SklandSession> CreateSklandSessionAsync(string accountToken, bool isGlobal, CancellationToken ct)
    {
        string grantUrl = isGlobal ? HgGlobalGrantUrl : HgCnGrantUrl;
        string appCode = isGlobal ? SkportGlobalAppCode : SklandCnAppCode;
        string grantBody = JsonSerializer.Serialize(new { token = accountToken, appCode, type = 0 });

        using var grantReq = new HttpRequestMessage(HttpMethod.Post, grantUrl)
        {
            Content = new StringContent(grantBody, Encoding.UTF8, "application/json"),
        };
        grantReq.Headers.TryAddWithoutValidation("User-Agent", "Skland/1.5.1 (com.hypergryph.skland; build:100501001; Android 33; ) Okhttp/4.11.0");
        if (isGlobal) grantReq.Headers.TryAddWithoutValidation("x-language", "zh-tw");

        using var grantResp = await _httpClient.SendAsync(grantReq, ct).ConfigureAwait(false);
        string grantJson = await grantResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var grantDoc = JsonDocument.Parse(grantJson);
        int status = GetInt(grantDoc.RootElement, "status", -1);
        if (status != 0)
        {
            throw new InvalidOperationException($"通行证授权失败：{GetString(grantDoc.RootElement, "msg") ?? $"status={status}"}（请尝试重新登录）");
        }
        string? code = grantDoc.RootElement.TryGetProperty("data", out var gd) ? GetString(gd, "code") : null;
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException("OAuth grant 未返回授权码，请重新登录。");
        }

        string baseUrl = isGlobal ? SkportGlobalBase : SklandCnBase;
        string credUrl = $"{baseUrl}/web/v1/user/auth/generate_cred_by_code";
        string credBody = JsonSerializer.Serialize(new { kind = 1, code });

        using var credReq = new HttpRequestMessage(HttpMethod.Post, credUrl)
        {
            Content = new StringContent(credBody, Encoding.UTF8, "application/json"),
        };
        credReq.Headers.TryAddWithoutValidation("User-Agent", "Skland/1.5.1 (com.hypergryph.skland; build:100501001; Android 33; ) Okhttp/4.11.0");
        if (isGlobal)
        {
            credReq.Headers.TryAddWithoutValidation("Origin", "https://game.skport.com");
            credReq.Headers.TryAddWithoutValidation("Referer", "https://game.skport.com/");
            credReq.Headers.TryAddWithoutValidation("sk-language", "zh-tw");
        }

        using var credResp = await _httpClient.SendAsync(credReq, ct).ConfigureAwait(false);
        string credJson = await credResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var credDoc = JsonDocument.Parse(credJson);
        EnsureCodeZero(credDoc.RootElement, "生成森空岛凭证失败");

        var credData = credDoc.RootElement.GetProperty("data");
        string cred = GetString(credData, "cred") ?? throw new InvalidOperationException("未获取到 cred 凭证。");
        string? signToken = GetString(credData, "token");

        if (isGlobal || string.IsNullOrWhiteSpace(signToken))
        {
            using var refreshReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/web/v1/auth/refresh");
            refreshReq.Headers.TryAddWithoutValidation("cred", cred);
            refreshReq.Headers.TryAddWithoutValidation("User-Agent", "Skland/1.5.1 (com.hypergryph.skland; build:100501001; Android 33; ) Okhttp/4.11.0");
            if (isGlobal)
            {
                refreshReq.Headers.TryAddWithoutValidation("Origin", "https://game.skport.com");
                refreshReq.Headers.TryAddWithoutValidation("Referer", "https://game.skport.com/");
            }
            using var refreshResp = await _httpClient.SendAsync(refreshReq, ct).ConfigureAwait(false);
            string refreshJson = await refreshResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var refreshDoc = JsonDocument.Parse(refreshJson);
            if (GetInt(refreshDoc.RootElement, "code", -1) == 0
                && refreshDoc.RootElement.TryGetProperty("data", out var rd))
            {
                string? refreshed = GetString(rd, "token");
                if (!string.IsNullOrWhiteSpace(refreshed)) signToken = refreshed;
            }
        }

        if (string.IsNullOrWhiteSpace(signToken))
        {
            throw new InvalidOperationException("未获取到签名密钥 token。");
        }
        return new SklandSession(cred, signToken);
    }

    private async Task<JsonDocument> SendSignedAsync(
        SklandSession session,
        HttpMethod method,
        string baseUrl,
        string path,
        string query,
        string jsonBody,
        bool isEndfield,
        bool isGlobal,
        string? skGameRole,
        CancellationToken ct)
    {
        string timestamp = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 2).ToString();
        string platform = isEndfield ? "3" : "1";
        string vName = isEndfield ? "1.0.0" : "1.5.1";
        string headerCaJson = $"{{\"platform\":\"{platform}\",\"timestamp\":\"{timestamp}\",\"dId\":\"\",\"vName\":\"{vName}\"}}";
        string signSource = path + (method == HttpMethod.Get ? query : jsonBody) + timestamp + headerCaJson;

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(session.SignToken));
        string hmacHex = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(signSource))).ToLowerInvariant();
        string sign = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(hmacHex))).ToLowerInvariant();

        string fullUrl = string.IsNullOrEmpty(query) ? $"{baseUrl}{path}" : $"{baseUrl}{path}?{query}";
        using var req = new HttpRequestMessage(method, fullUrl);
        req.Headers.TryAddWithoutValidation("cred", session.Cred);
        req.Headers.TryAddWithoutValidation("sign", sign);
        req.Headers.TryAddWithoutValidation("platform", platform);
        req.Headers.TryAddWithoutValidation("timestamp", timestamp);
        req.Headers.TryAddWithoutValidation("dId", string.Empty);
        req.Headers.TryAddWithoutValidation("vName", vName);
        req.Headers.TryAddWithoutValidation("User-Agent", "Skland/1.5.1 (com.hypergryph.skland; build:100501001; Android 33; ) Okhttp/4.11.0");
        if (!string.IsNullOrWhiteSpace(skGameRole)) req.Headers.TryAddWithoutValidation("sk-game-role", skGameRole);
        if (isGlobal)
        {
            req.Headers.TryAddWithoutValidation("Origin", "https://game.skport.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://game.skport.com/");
            req.Headers.TryAddWithoutValidation("sk-language", "zh-tw");
        }
        if (method == HttpMethod.Post && !string.IsNullOrEmpty(jsonBody))
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(text);
    }

    private static int ParseEndfieldRarity(JsonElement charData)
    {
        if (charData.ValueKind == JsonValueKind.Object && charData.TryGetProperty("rarity", out var r))
        {
            string? key = GetString(r, "key");
            if (!string.IsNullOrWhiteSpace(key))
            {
                foreach (char ch in key)
                {
                    if (ch is >= '3' and <= '6') return ch - '0';
                }
            }
        }
        return 5;
    }

    private static string MapArknightsProfession(string? prof)
    {
        return prof?.ToUpperInvariant() switch
        {
            "PIONEER" => "先锋",
            "WARRIOR" => "近卫",
            "TANK" => "重装",
            "SNIPER" => "狙击",
            "CASTER" => "术师",
            "MEDIC" => "医疗",
            "SUPPORT" => "辅助",
            "SPECIAL" => "特种",
            _ => prof ?? string.Empty,
        };
    }

    private static string ExtractAccountToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        if (!trimmed.StartsWith('{')) return trimmed;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                string? content = GetString(data, "content") ?? GetString(data, "token");
                if (!string.IsNullOrWhiteSpace(content)) return content;
            }
            return GetString(root, "content") ?? GetString(root, "token") ?? string.Empty;
        }
        catch
        {
            return trimmed;
        }
    }

    private static void EnsureCodeZero(JsonElement root, string fallbackMessage)
    {
        int code = GetInt(root, "code", -1);
        if (code != 0)
        {
            string? msg = GetString(root, "message");
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? $"{fallbackMessage} (code={code})" : msg);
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
