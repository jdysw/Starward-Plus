using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Platforms.Gacha;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Platforms.DailyNote;

/// <summary>
/// DailyNote &amp; Daily Check-in provider for Hypergryph / Gryphline games via Skland CN &amp; Skport Global:
/// - Arknights CN (明日方舟国服): Skland CN (/api/v1/game/player/info &amp; /api/v1/game/attendance)
/// - Arknights: Endfield CN (终末地国服): Skland CN (/api/v1/game/endfield/card/detail &amp; /api/v1/game/endfield/attendance)
/// - Arknights: Endfield Global (终末地国际服): Skport (/api/v1/game/endfield/card/detail &amp; /web/v1/game/endfield/attendance)
///
/// Reuses the exact Hypergryph CN / Gryphline Global official account token saved by Phase 2A.
/// References verified open-source implementations:
/// - xjwwjx/skland-auto-sign (NOTES.md)
/// - AixLnyt/skport-api-docs
/// - ProbiusOfficial/Skland_API
/// - ArkMowers/arknights-mower
/// </summary>
public sealed class SklandDailyNoteProvider : IPlatformDailyNoteProvider
{
    private const string SklandCnAppCode = "4ca99fa6b56cc2ba";
    private const string SkportGlobalAppCode = "6eb76d4e13aa36e6";

    private const string HgCnGrantUrl = "https://as.hypergryph.com/user/oauth2/v2/grant";
    private const string HgGlobalGrantUrl = "https://as.gryphline.com/user/oauth2/v2/grant";

    private const string SklandCnBase = "https://zonai.skland.com";
    private const string SkportGlobalBase = "https://zonai.skport.com";

    private readonly ILogger<SklandDailyNoteProvider> _logger;
    private readonly HttpClient _httpClient;

    public SklandDailyNoteProvider(ILogger<SklandDailyNoteProvider> logger, HttpClient httpClient)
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

    public async Task<PlatformDailyNoteData> GetDailyNoteAsync(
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
            var binding = await GetArknightsBindingAsync(session, cancellationToken).ConfigureAwait(false);
            return await FetchArknightsDailyNoteAsync(gameBiz, session, binding, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var binding = await GetEndfieldBindingAsync(session, isGlobal, cancellationToken).ConfigureAwait(false);
            return await FetchEndfieldDailyNoteAsync(gameBiz, session, binding, isGlobal, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<PlatformCheckInResult> CheckInAsync(
        GameBiz gameBiz,
        string tokenPayload,
        PlatformDailyNoteData? cachedNote = null,
        CancellationToken cancellationToken = default)
    {
        string accountToken = ExtractAccountToken(tokenPayload);
        if (string.IsNullOrWhiteSpace(accountToken))
        {
            return new PlatformCheckInResult(false, false, "官方账号令牌无效，请先登录。");
        }

        bool isGlobal = string.Equals(gameBiz.Value, PlatformIds.BizEndfieldGlobal, StringComparison.OrdinalIgnoreCase);
        bool isArknights = string.Equals(gameBiz.Value, PlatformIds.BizArknightsCN, StringComparison.OrdinalIgnoreCase);

        var session = await CreateSklandSessionAsync(accountToken, isGlobal, cancellationToken).ConfigureAwait(false);

        if (isArknights)
        {
            string uid = cachedNote?.RoleId ?? string.Empty;
            string gameId = cachedNote?.ServerId ?? "1";
            if (string.IsNullOrWhiteSpace(uid))
            {
                var binding = await GetArknightsBindingAsync(session, cancellationToken).ConfigureAwait(false);
                uid = binding.Uid;
                gameId = binding.ChannelMasterId;
            }
            string body = JsonSerializer.Serialize(new { uid, gameId });
            using var doc = await SendSignedAsync(
                session,
                HttpMethod.Post,
                SklandCnBase,
                "/api/v1/game/attendance",
                query: string.Empty,
                jsonBody: body,
                isEndfield: false,
                isGlobal: false,
                skGameRole: null,
                cancellationToken).ConfigureAwait(false);

            int code = GetInt(doc.RootElement, "code", -1);
            string msg = GetString(doc.RootElement, "message") ?? string.Empty;
            if (code == 10001)
            {
                return new PlatformCheckInResult(true, true, "今日已完成森空岛明日方舟签到");
            }
            if (code != 0)
            {
                return new PlatformCheckInResult(false, false, string.IsNullOrWhiteSpace(msg) ? $"签到失败 (code={code})" : msg);
            }
            string awards = FormatSklandAwards(doc.RootElement);
            return new PlatformCheckInResult(true, false, string.IsNullOrWhiteSpace(awards) ? "森空岛签到成功" : $"签到成功：{awards}");
        }
        else
        {
            string roleId = cachedNote?.RoleId ?? string.Empty;
            string serverId = cachedNote?.ServerId ?? string.Empty;
            if (string.IsNullOrWhiteSpace(roleId) || string.IsNullOrWhiteSpace(serverId))
            {
                var binding = await GetEndfieldBindingAsync(session, isGlobal, cancellationToken).ConfigureAwait(false);
                roleId = binding.RoleId;
                serverId = binding.ServerId;
            }
            string skGameRole = $"3_{roleId}_{serverId}";
            string baseUrl = isGlobal ? SkportGlobalBase : SklandCnBase;
            string path = isGlobal ? "/web/v1/game/endfield/attendance" : "/api/v1/game/endfield/attendance";
            string body = isGlobal ? "{}" : string.Empty;

            using var doc = await SendSignedAsync(
                session,
                HttpMethod.Post,
                baseUrl,
                path,
                query: string.Empty,
                jsonBody: body,
                isEndfield: true,
                isGlobal: isGlobal,
                skGameRole: skGameRole,
                cancellationToken).ConfigureAwait(false);

            int code = GetInt(doc.RootElement, "code", -1);
            string msg = GetString(doc.RootElement, "message") ?? string.Empty;
            if (code == 10001)
            {
                return new PlatformCheckInResult(true, true, isGlobal ? "今日已完成 Skport 终末地签到" : "今日已完成森空岛终末地签到");
            }
            if (code != 0)
            {
                return new PlatformCheckInResult(false, false, string.IsNullOrWhiteSpace(msg) ? $"签到失败 (code={code})" : msg);
            }
            return new PlatformCheckInResult(true, false, isGlobal ? "Skport 终末地签到成功" : "森空岛终末地签到成功");
        }
    }

    private sealed record SklandSession(string Cred, string SignToken);
    private sealed record ArknightsBinding(string Uid, string NickName, string ChannelMasterId, string ChannelName);
    private sealed record EndfieldBinding(string RoleId, string ServerId, string NickName, string ServerName, int Level);

    private async Task<SklandSession> CreateSklandSessionAsync(string accountToken, bool isGlobal, CancellationToken ct)
    {
        // Step 1: OAuth2 grant -> code
        string grantUrl = isGlobal ? HgGlobalGrantUrl : HgCnGrantUrl;
        string appCode = isGlobal ? SkportGlobalAppCode : SklandCnAppCode;
        string grantBody = JsonSerializer.Serialize(new { token = accountToken, appCode, type = 0 });

        using var grantReq = new HttpRequestMessage(HttpMethod.Post, grantUrl)
        {
            Content = new StringContent(grantBody, Encoding.UTF8, "application/json"),
        };
        grantReq.Headers.TryAddWithoutValidation("User-Agent", "Skland/1.5.1 (com.hypergryph.skland; build:100501001; Android 33; ) Okhttp/4.11.0");
        if (isGlobal)
        {
            grantReq.Headers.TryAddWithoutValidation("x-language", "zh-tw");
        }

        using var grantResp = await _httpClient.SendAsync(grantReq, ct).ConfigureAwait(false);
        string grantJson = await grantResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var grantDoc = JsonDocument.Parse(grantJson);
        int status = GetInt(grantDoc.RootElement, "status", -1);
        if (status != 0)
        {
            string errMsg = GetString(grantDoc.RootElement, "msg") ?? $"OAuth grant 失败 (status={status})";
            throw new InvalidOperationException($"通行证授权失败：{errMsg}（请尝试重新登录）");
        }
        string? code = grantDoc.RootElement.TryGetProperty("data", out var gd) ? GetString(gd, "code") : null;
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException("OAuth grant 未返回授权码，请重新登录。");
        }

        // Step 2: generate_cred_by_code -> cred + sign_token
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
        if (GetInt(credDoc.RootElement, "code", -1) != 0)
        {
            string errMsg = GetString(credDoc.RootElement, "message") ?? "生成森空岛凭证失败";
            throw new InvalidOperationException(errMsg);
        }

        var credData = credDoc.RootElement.GetProperty("data");
        string cred = GetString(credData, "cred") ?? throw new InvalidOperationException("未获取到 cred 凭证。");
        string? signToken = GetString(credData, "token");

        // Step 3 (Skport Global): refresh to get salt if token missing or always refresh for Skport
        if (isGlobal || string.IsNullOrWhiteSpace(signToken))
        {
            string refreshUrl = $"{baseUrl}/web/v1/auth/refresh";
            using var refreshReq = new HttpRequestMessage(HttpMethod.Get, refreshUrl);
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
                if (!string.IsNullOrWhiteSpace(refreshed))
                {
                    signToken = refreshed;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(signToken))
        {
            throw new InvalidOperationException("未获取到签名密钥 token。");
        }

        return new SklandSession(cred, signToken);
    }

    private async Task<ArknightsBinding> GetArknightsBindingAsync(SklandSession session, CancellationToken ct)
    {
        using var doc = await SendSignedAsync(
            session,
            HttpMethod.Get,
            SklandCnBase,
            "/api/v1/game/player/binding",
            query: string.Empty,
            jsonBody: string.Empty,
            isEndfield: false,
            isGlobal: false,
            skGameRole: null,
            ct).ConfigureAwait(false);

        EnsureCodeZero(doc.RootElement, "获取明日方舟绑定角色失败");
        if (doc.RootElement.TryGetProperty("data", out var data)
            && data.TryGetProperty("list", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var app in list.EnumerateArray())
            {
                if (!string.Equals(GetString(app, "appCode"), "arknights", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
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
                        return new ArknightsBinding(
                            GetString(item, "uid") ?? string.Empty,
                            GetString(item, "nickName") ?? "博士",
                            GetString(item, "channelMasterId") ?? "1",
                            GetString(item, "channelName") ?? "官服");
                    }
                }
            }
        }
        throw new InvalidOperationException("当前鹰角账号未在森空岛绑定明日方舟角色。");
    }

    private async Task<EndfieldBinding> GetEndfieldBindingAsync(SklandSession session, bool isGlobal, CancellationToken ct)
    {
        string baseUrl = isGlobal ? SkportGlobalBase : SklandCnBase;
        using var doc = await SendSignedAsync(
            session,
            HttpMethod.Get,
            baseUrl,
            "/api/v1/game/player/binding",
            query: string.Empty,
            jsonBody: string.Empty,
            isEndfield: true,
            isGlobal: isGlobal,
            skGameRole: null,
            ct).ConfigureAwait(false);

        EnsureCodeZero(doc.RootElement, "获取终末地绑定角色失败");
        if (doc.RootElement.TryGetProperty("data", out var data)
            && data.TryGetProperty("list", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var app in list.EnumerateArray())
            {
                if (!string.Equals(GetString(app, "appCode"), "endfield", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (app.TryGetProperty("bindingList", out var bindings) && bindings.ValueKind == JsonValueKind.Array)
                {
                    foreach (var b in bindings.EnumerateArray())
                    {
                        if (b.TryGetProperty("defaultRole", out var dr) && dr.ValueKind == JsonValueKind.Object)
                        {
                            string rid = GetString(dr, "roleId") ?? string.Empty;
                            string sid = GetString(dr, "serverId") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(rid))
                            {
                                return new EndfieldBinding(
                                    rid,
                                    sid,
                                    GetString(dr, "nickname") ?? GetString(dr, "nickName") ?? "管理员",
                                    GetString(dr, "serverName") ?? (isGlobal ? "Global" : "国服"),
                                    GetInt(dr, "level", 0));
                            }
                        }
                        if (b.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var r in roles.EnumerateArray())
                            {
                                string rid = GetString(r, "roleId") ?? string.Empty;
                                string sid = GetString(r, "serverId") ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(rid))
                                {
                                    return new EndfieldBinding(
                                        rid,
                                        sid,
                                        GetString(r, "nickname") ?? GetString(r, "nickName") ?? "管理员",
                                        GetString(r, "serverName") ?? (isGlobal ? "Global" : "国服"),
                                        GetInt(r, "level", 0));
                                }
                            }
                        }
                    }
                }
            }
        }
        throw new InvalidOperationException(isGlobal
            ? "当前 Gryphline 账号未在 Skport 绑定终末地角色。"
            : "当前鹰角账号未在森空岛绑定终末地角色。");
    }

    private async Task<PlatformDailyNoteData> FetchArknightsDailyNoteAsync(
        GameBiz gameBiz,
        SklandSession session,
        ArknightsBinding binding,
        CancellationToken ct)
    {
        string query = $"uid={Uri.EscapeDataString(binding.Uid)}";
        using var doc = await SendSignedAsync(
            session,
            HttpMethod.Get,
            SklandCnBase,
            "/api/v1/game/player/info",
            query: query,
            jsonBody: string.Empty,
            isEndfield: false,
            isGlobal: false,
            skGameRole: null,
            ct).ConfigureAwait(false);

        EnsureCodeZero(doc.RootElement, "获取明日方舟实时便笺失败");
        var data = doc.RootElement.GetProperty("data");
        var status = data.TryGetProperty("status", out var st) ? st : default;

        string name = GetString(status, "name") ?? binding.NickName;
        int level = GetInt(status, "level", 0);

        int curAp = 0;
        int maxAp = 135;
        DateTimeOffset? fullRecovery = null;
        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("ap", out var ap))
        {
            curAp = GetInt(ap, "current", 0);
            maxAp = GetInt(ap, "max", 135);
            long completeTs = GetLong(ap, "completeRecoveryTime", 0);
            if (completeTs > 0)
            {
                fullRecovery = DateTimeOffset.FromUnixTimeSeconds(completeTs);
                // Recompute live AP from lastApAddTime if available
                long lastAddTs = GetLong(ap, "lastApAddTime", 0);
                if (lastAddTs > 0 && curAp < maxAp)
                {
                    long nowTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if (nowTs > lastAddTs)
                    {
                        int gained = (int)((nowTs - lastAddTs) / 360); // 1 AP per 6 minutes
                        curAp = Math.Min(maxAp, curAp + gained);
                    }
                }
            }
        }

        var metrics = new List<PlatformDailyNoteMetric>();

        // Routine daily & weekly
        if (data.TryGetProperty("routine", out var routine) && routine.ValueKind == JsonValueKind.Object)
        {
            if (routine.TryGetProperty("daily", out var daily))
            {
                int cur = GetInt(daily, "current", 0);
                int total = GetInt(daily, "total", 0);
                if (total > 0)
                {
                    metrics.Add(new PlatformDailyNoteMetric("每日任务", $"{cur} / {total}", IsHighlight: cur < total));
                }
            }
            if (routine.TryGetProperty("weekly", out var weekly))
            {
                int cur = GetInt(weekly, "current", 0);
                int total = GetInt(weekly, "total", 0);
                if (total > 0)
                {
                    metrics.Add(new PlatformDailyNoteMetric("每周任务", $"{cur} / {total}"));
                }
            }
        }

        // Campaign weekly orundum
        if (data.TryGetProperty("campaign", out var campaign)
            && campaign.ValueKind == JsonValueKind.Object
            && campaign.TryGetProperty("reward", out var reward))
        {
            int cur = GetInt(reward, "current", 0);
            int total = GetInt(reward, "total", 0);
            if (total > 0)
            {
                metrics.Add(new PlatformDailyNoteMetric("剿灭合成玉", $"{cur} / {total}", IsHighlight: cur < total));
            }
        }

        // Building labor (drones) & tired operators
        if (data.TryGetProperty("building", out var building) && building.ValueKind == JsonValueKind.Object)
        {
            if (building.TryGetProperty("labor", out var labor))
            {
                int cur = GetInt(labor, "value", 0);
                int max = GetInt(labor, "maxValue", 200);
                metrics.Add(new PlatformDailyNoteMetric("基建无人机", $"{cur} / {max}", IsHighlight: cur >= max));
            }
            if (building.TryGetProperty("tiredChars", out var tired) && tired.ValueKind == JsonValueKind.Array)
            {
                int count = tired.GetArrayLength();
                metrics.Add(new PlatformDailyNoteMetric("基建疲劳干员", count == 0 ? "无" : $"{count} 人", IsHighlight: count > 0));
            }
        }

        // Public recruitment slots
        if (data.TryGetProperty("recruit", out var recruit) && recruit.ValueKind == JsonValueKind.Array)
        {
            int totalSlots = recruit.GetArrayLength();
            int finishedSlots = 0;
            long nowTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var slot in recruit.EnumerateArray())
            {
                int state = GetInt(slot, "state", 0);
                long finishTs = GetLong(slot, "finishTs", 0);
                if (state == 3 || (state == 2 && finishTs > 0 && finishTs <= nowTs))
                {
                    finishedSlots++;
                }
            }
            if (totalSlots > 0)
            {
                metrics.Add(new PlatformDailyNoteMetric("公开招募完成", $"{finishedSlots} / {totalSlots}", IsHighlight: finishedSlots > 0));
            }
        }

        return new PlatformDailyNoteData
        {
            GameBiz = gameBiz,
            PublisherKey = HypergryphAccountClient.CreateHypergryphCnDescriptor().PublisherKey,
            RoleId = binding.Uid,
            RoleName = name,
            ServerId = binding.ChannelMasterId,
            ServerName = binding.ChannelName,
            LevelText = level > 0 ? $"Lv.{level}" : string.Empty,
            StaminaName = "理智",
            CurrentStamina = curAp,
            MaxStamina = maxAp,
            FullRecoveryTime = fullRecovery,
            StaminaSubText = PlatformDailyNoteData.FormatRecoveryText(curAp, maxAp, fullRecovery),
            SupportsCheckIn = true,
            Metrics = metrics,
            UpdatedAt = DateTimeOffset.Now,
        };
    }

    private async Task<PlatformDailyNoteData> FetchEndfieldDailyNoteAsync(
        GameBiz gameBiz,
        SklandSession session,
        EndfieldBinding binding,
        bool isGlobal,
        CancellationToken ct)
    {
        string baseUrl = isGlobal ? SkportGlobalBase : SklandCnBase;
        string query = $"roleId={Uri.EscapeDataString(binding.RoleId)}&serverId={Uri.EscapeDataString(binding.ServerId)}";
        string skGameRole = $"3_{binding.RoleId}_{binding.ServerId}";

        using var doc = await SendSignedAsync(
            session,
            HttpMethod.Get,
            baseUrl,
            "/api/v1/game/endfield/card/detail",
            query: query,
            jsonBody: string.Empty,
            isEndfield: true,
            isGlobal: isGlobal,
            skGameRole: skGameRole,
            ct).ConfigureAwait(false);

        EnsureCodeZero(doc.RootElement, "获取终末地实时便笺失败");
        var data = doc.RootElement.GetProperty("data");
        var detail = data.TryGetProperty("detail", out var d) ? d : data;

        var baseInfo = detail.TryGetProperty("base", out var b) ? b : default;
        string name = GetString(baseInfo, "name") ?? binding.NickName;
        string serverName = GetString(baseInfo, "serverName") ?? binding.ServerName;
        int level = GetInt(baseInfo, "level", binding.Level);
        int worldLevel = GetInt(baseInfo, "worldLevel", 0);
        string? avatarUrl = GetString(baseInfo, "avatarUrl");

        int curStamina = 0;
        int maxStamina = 240;
        DateTimeOffset? fullRecovery = null;
        if (detail.TryGetProperty("dungeon", out var dungeon) && dungeon.ValueKind == JsonValueKind.Object)
        {
            curStamina = GetInt(dungeon, "curStamina", 0);
            maxStamina = GetInt(dungeon, "maxStamina", 240);
            long maxTs = GetLong(dungeon, "maxTs", 0);
            if (maxTs > 0)
            {
                fullRecovery = DateTimeOffset.FromUnixTimeSeconds(maxTs);
            }
        }

        var metrics = new List<PlatformDailyNoteMetric>();

        if (detail.TryGetProperty("dailyMission", out var dm) && dm.ValueKind == JsonValueKind.Object)
        {
            int cur = GetInt(dm, "dailyActivation", 0);
            int max = GetInt(dm, "maxDailyActivation", 100);
            if (max > 0)
            {
                metrics.Add(new PlatformDailyNoteMetric("每日活跃度", $"{cur} / {max}", IsHighlight: cur < max));
            }
        }

        if (detail.TryGetProperty("bpSystem", out var bp) && bp.ValueKind == JsonValueKind.Object)
        {
            int cur = GetInt(bp, "curLevel", 0);
            int max = GetInt(bp, "maxLevel", 0);
            if (max > 0)
            {
                metrics.Add(new PlatformDailyNoteMetric("通行证等级", $"Lv.{cur} / {max}"));
            }
        }

        if (worldLevel > 0)
        {
            metrics.Add(new PlatformDailyNoteMetric("探索等级", $"Lv.{worldLevel}"));
        }

        int charNum = GetInt(baseInfo, "charNum", 0);
        int weaponNum = GetInt(baseInfo, "weaponNum", 0);
        if (charNum > 0 || weaponNum > 0)
        {
            metrics.Add(new PlatformDailyNoteMetric("干员 / 武器", $"{charNum} / {weaponNum}"));
        }

        if (detail.TryGetProperty("achieve", out var ach) && ach.ValueKind == JsonValueKind.Object)
        {
            int achCount = GetInt(ach, "count", 0);
            if (achCount > 0)
            {
                metrics.Add(new PlatformDailyNoteMetric("光荣之路", $"{achCount}"));
            }
        }

        return new PlatformDailyNoteData
        {
            GameBiz = gameBiz,
            PublisherKey = (isGlobal ? HypergryphAccountClient.CreateGryphlineGlobalDescriptor() : HypergryphAccountClient.CreateHypergryphCnDescriptor()).PublisherKey,
            RoleId = binding.RoleId,
            RoleName = name,
            ServerId = binding.ServerId,
            ServerName = serverName,
            LevelText = level > 0 ? $"Lv.{level}" : string.Empty,
            AvatarUrl = avatarUrl,
            StaminaName = "理智",
            CurrentStamina = curStamina,
            MaxStamina = maxStamina,
            FullRecoveryTime = fullRecovery,
            StaminaSubText = PlatformDailyNoteData.FormatRecoveryText(curStamina, maxStamina, fullRecovery),
            SupportsCheckIn = true,
            Metrics = metrics,
            UpdatedAt = DateTimeOffset.Now,
        };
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
        string dId = string.Empty;

        // Property order must match Skland/Skport verification: platform, timestamp, dId, vName
        string headerCaJson = $"{{\"platform\":\"{platform}\",\"timestamp\":\"{timestamp}\",\"dId\":\"{dId}\",\"vName\":\"{vName}\"}}";
        string payloadForSign = method == HttpMethod.Get ? query : jsonBody;
        string signSource = path + payloadForSign + timestamp + headerCaJson;

        string sign = ComputeSklandSign(session.SignToken, signSource);

        string fullUrl = string.IsNullOrEmpty(query) ? $"{baseUrl}{path}" : $"{baseUrl}{path}?{query}";
        using var req = new HttpRequestMessage(method, fullUrl);
        req.Headers.TryAddWithoutValidation("cred", session.Cred);
        req.Headers.TryAddWithoutValidation("sign", sign);
        req.Headers.TryAddWithoutValidation("platform", platform);
        req.Headers.TryAddWithoutValidation("timestamp", timestamp);
        req.Headers.TryAddWithoutValidation("dId", dId);
        req.Headers.TryAddWithoutValidation("vName", vName);
        req.Headers.TryAddWithoutValidation("User-Agent", "Skland/1.5.1 (com.hypergryph.skland; build:100501001; Android 33; ) Okhttp/4.11.0");
        if (!string.IsNullOrWhiteSpace(skGameRole))
        {
            req.Headers.TryAddWithoutValidation("sk-game-role", skGameRole);
        }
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

    private static string ComputeSklandSign(string signToken, string signSource)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signToken));
        byte[] hmacBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(signSource));
        string hmacHex = Convert.ToHexString(hmacBytes).ToLowerInvariant();
        byte[] md5Bytes = MD5.HashData(Encoding.UTF8.GetBytes(hmacHex));
        return Convert.ToHexString(md5Bytes).ToLowerInvariant();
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

    private static string FormatSklandAwards(JsonElement root)
    {
        try
        {
            if (root.TryGetProperty("data", out var data)
                && data.TryGetProperty("awards", out var awards)
                && awards.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var a in awards.EnumerateArray())
                {
                    string? name = a.TryGetProperty("resource", out var res) ? GetString(res, "name") : null;
                    int count = GetInt(a, "count", 1);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        list.Add($"{name}×{count}");
                    }
                }
                return string.Join("、", list);
            }
        }
        catch { }
        return string.Empty;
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
