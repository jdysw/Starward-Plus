using System.Net.Http.Json;
using System.Text.Json;

namespace Starward.Platforms.Gacha;

/// <summary>
/// Shared Hypergryph CN account token exchange helper (used by Arknights and Arknights: Endfield).
/// References verified open-source implementations:
/// - Gordenghost/arklog &amp; Gordenghost/endlog
/// - xqf946/gacha-query (hg_account.py)
/// - AceDroidX/arknights-gacha-export
///
/// Flow:
///   account_token (copied from web-api.hypergryph.com/account/info/hg or /account/info/ak-b)
///   -> POST as.{host}/user/oauth2/v2/grant (appCode = be36d44aa36bfb5b, type = 1)
///   -> GET  binding-api-account-prod.{host}/account/binding/v1/binding_list?token=...&amp;appCode=...
///   -> POST binding-api-account-prod.{host}/account/binding/v1/u8_token_by_uid
/// </summary>
internal static class HypergryphAccountClient
{
    public const string DefaultHost = "hypergryph.com";
    public const string GlobalHost = "gryphline.com";
    public const string UserCenterAppCode = "be36d44aa36bfb5b";

    public static PlatformAccountDescriptor CreateHypergryphCnDescriptor() => new(
        PublisherKey: "hypergryph_cn",
        DisplayName: "鹰角通行证",
        LoginUrl: $"https://user.{DefaultHost}/",
        OfficialTokenProbeUrl: $"https://web-api.{DefaultHost}/account/info/hg",
        BilibiliTokenProbeUrl: $"https://web-api.{DefaultHost}/account/info/ak-b",
        Host: DefaultHost,
        IsGlobal: false);

    public static PlatformAccountDescriptor CreateGryphlineGlobalDescriptor() => new(
        PublisherKey: "gryphline_global",
        DisplayName: "Gryphline 账号",
        LoginUrl: $"https://user.{GlobalHost}/",
        OfficialTokenProbeUrl: $"https://web-api.{GlobalHost}/account/info/hg",
        BilibiliTokenProbeUrl: null,
        Host: GlobalHost,
        IsGlobal: true);

    public sealed record RoleCredentials(long Uid, string UidText, string U8Token, int ChannelMasterId, string? NickName);

    /// <summary>
    /// Extracts a Hypergryph account token from either:
    /// 1. Full JSON copied from https://web-api.hypergryph.com/account/info/hg (or /account/info/ak-b):
    ///    {"code":0,"data":{"content":"&lt;token&gt;"}}
    /// 2. Plain token string pasted directly by the user.
    /// </summary>
    public static bool TryExtractAccountToken(string input, out string accountToken, out bool isExplicitJson)
    {
        accountToken = string.Empty;
        isExplicitJson = false;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string trimmed = input.Trim();

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var data))
                {
                    if (data.ValueKind == JsonValueKind.Object)
                    {
                        if (data.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                        {
                            string? val = content.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                accountToken = val;
                                isExplicitJson = true;
                                return true;
                            }
                        }
                        if (data.TryGetProperty("token", out var tok) && tok.ValueKind == JsonValueKind.String)
                        {
                            string? val = tok.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                accountToken = val;
                                isExplicitJson = true;
                                return true;
                            }
                        }
                    }
                    else if (data.ValueKind == JsonValueKind.String)
                    {
                        string? val = data.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            accountToken = val;
                            isExplicitJson = true;
                            return true;
                        }
                    }
                }
                if (root.TryGetProperty("content", out var topContent) && topContent.ValueKind == JsonValueKind.String)
                {
                    string? val = topContent.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        accountToken = val;
                        isExplicitJson = true;
                        return true;
                    }
                }
                if (root.TryGetProperty("token", out var topToken) && topToken.ValueKind == JsonValueKind.String)
                {
                    string? val = topToken.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        accountToken = val;
                        isExplicitJson = true;
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Length >= 16 && !trimmed.Any(char.IsWhiteSpace))
        {
            accountToken = trimmed;
            return true;
        }

        return false;
    }

    public static async Task<RoleCredentials> ExchangeAccountTokenAsync(
        HttpClient httpClient,
        string accountToken,
        string bindingAppCode,
        string host = DefaultHost,
        CancellationToken cancellationToken = default)
    {
        string grantUrl = $"https://as.{host}/user/oauth2/v2/grant";
        string bindingBaseUrl = $"https://binding-api-account-prod.{host}/account/binding/v1/binding_list";
        string u8TokenUrl = $"https://binding-api-account-prod.{host}/account/binding/v1/u8_token_by_uid";

        // Step 1: OAuth grant (type = 1 returns data.token, not data.code)
        using var grantResp = await httpClient.PostAsJsonAsync(
            grantUrl,
            new { token = accountToken, appCode = UserCenterAppCode, type = 1 },
            cancellationToken).ConfigureAwait(false);
        string grantText = await grantResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        EnsureNotHtml(grantText, "鹰角 OAuth 授权接口");

        string oauthToken;
        using (var doc = JsonDocument.Parse(grantText))
        {
            var root = doc.RootElement;
            int status = GetInt(root, "status", -1);
            if (status != 0)
            {
                string msg = GetString(root, "msg") ?? GetString(root, "message") ?? $"status={status}";
                throw new InvalidOperationException($"鹰角账号令牌无效或已过期（{msg}）。请重新登录官网并复制令牌。");
            }
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("鹰角 OAuth 授权响应缺少 data 字段。");
            }
            oauthToken = GetString(data, "token") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(oauthToken))
            {
                throw new InvalidOperationException("鹰角 OAuth 授权未返回 token（请确认使用的是官网账号令牌而非森空岛凭证）。");
            }
        }

        // Step 2: Binding list for the target game (e.g. "arknights" or "endfield")
        string bindingUrl = $"{bindingBaseUrl}?token={Uri.EscapeDataString(oauthToken)}&appCode={Uri.EscapeDataString(bindingAppCode)}";
        string bindingText = await httpClient.GetStringAsync(bindingUrl, cancellationToken).ConfigureAwait(false);
        EnsureNotHtml(bindingText, "鹰角角色绑定列表接口");

        string? uidText = null;
        int channelMasterId = 1;
        string? nickName = null;

        using (var doc = JsonDocument.Parse(bindingText))
        {
            var root = doc.RootElement;
            int status = GetInt(root, "status", -1);
            if (status != 0)
            {
                string msg = GetString(root, "msg") ?? $"status={status}";
                throw new InvalidOperationException($"查询鹰角绑定角色失败（{msg}）。");
            }
            if (root.TryGetProperty("data", out var data)
                && data.TryGetProperty("list", out var appList)
                && appList.ValueKind == JsonValueKind.Array)
            {
                foreach (var app in appList.EnumerateArray())
                {
                    if (!app.TryGetProperty("bindingList", out var bindings) || bindings.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }
                    foreach (var binding in bindings.EnumerateArray())
                    {
                        string? candidateUid = GetString(binding, "uid");
                        if (string.IsNullOrWhiteSpace(candidateUid))
                        {
                            continue;
                        }
                        uidText = candidateUid;
                        channelMasterId = GetInt(binding, "channelMasterId", 1);
                        nickName = GetString(binding, "nickName");
                        if (binding.TryGetProperty("isDefault", out var isDef) && isDef.ValueKind == JsonValueKind.True)
                        {
                            break;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(uidText))
                    {
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(uidText))
        {
            throw new InvalidOperationException($"当前鹰角账号下未查到 {bindingAppCode} 绑定角色（请确认官网登录账号与服务器对应：官服用 /account/info/hg，B 服用 /account/info/ak-b）。");
        }

        // Step 3: Exchange oauthToken + uid for u8_token
        using var u8Resp = await httpClient.PostAsJsonAsync(
            u8TokenUrl,
            new { token = oauthToken, uid = uidText },
            cancellationToken).ConfigureAwait(false);
        string u8Text = await u8Resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        EnsureNotHtml(u8Text, "鹰角角色凭证接口");

        string u8Token;
        using (var doc = JsonDocument.Parse(u8Text))
        {
            var root = doc.RootElement;
            int status = GetInt(root, "status", -1);
            if (status != 0)
            {
                string msg = GetString(root, "msg") ?? $"status={status}";
                throw new InvalidOperationException($"换取角色凭证 u8_token 失败（{msg}）。");
            }
            u8Token = root.TryGetProperty("data", out var data) ? (GetString(data, "token") ?? string.Empty) : string.Empty;
        }

        if (string.IsNullOrWhiteSpace(u8Token))
        {
            throw new InvalidOperationException("鹰角角色凭证接口未返回 u8_token。");
        }

        long parsedUid = long.TryParse(uidText, out long v) && v > 0 ? v : Math.Abs((long)uidText.GetHashCode());
        return new RoleCredentials(parsedUid, uidText, u8Token, channelMasterId, nickName);
    }

    internal static void EnsureNotHtml(string responseText, string endpointName)
    {
        if (responseText.TrimStart().StartsWith('<'))
        {
            throw new InvalidOperationException($"{endpointName}返回了网页而非 JSON，可能接口地址已变更或需要重新获取令牌。");
        }
    }

    internal static int GetInt(JsonElement element, string name, int fallback = 0)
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

    internal static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop))
        {
            return null;
        }
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : prop.ToString();
    }
}
