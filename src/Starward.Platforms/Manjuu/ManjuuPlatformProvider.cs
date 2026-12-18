using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Platforms.Install;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Platforms.Manjuu;

/// <summary>
/// Manjuu platform provider (Azur Promilia CN / 蓝色星原：旅谣).
/// Implements signed Manjuu launcher API queries, AES-192-CBC manifest decryption,
/// multi-CDN file-by-file install/update/repair plan, and required launcher argument injection.
/// </summary>
public sealed class ManjuuPlatformProvider : IPlatformInstallableProvider
{
    private const string ApiBaseUrl = "https://api-grp.manjuu.com";
    private const string ApiBackupBaseUrl = "https://api-grp-l2.manjuu.com";
    private const string CdnBaseUrl = "https://syncstation.manjuu.com";
    private const string CdnBackupBaseUrl = "https://l2-syncstation.manjuu.com";

    private const string LauncherIdCode = "93cdd43e096046138053253dc56d3562";
    private const string LauncherAppId = "354";
    private const string ChannelCode = "C000";
    private const string SubChannelCode = "SC000";
    private const string SecretKey = "20bccb31-fb57-4683-b6d8-6314d43811f2";
    private const string LauncherVersion = "1.0.1.1";
    private const string IndexAesKey = "mJ9dH2bR7fT1zW4eQ6cY8a==";
    private const string IndexAesIV = "aP3sD8fG0hJ6kL9z";
    private const string LaunchArgument = "-start=azurpromilia_launcher";
    private const string ExeFileName = "AzurPromilia.exe";

    private readonly HttpClient _httpClient;
    private readonly ILogger<ManjuuPlatformProvider> _logger;

    public string ProviderId => "manjuu";

    public bool RequiresAdministrator(GameId gameId) => true;

    public PlatformCapabilities Capabilities =>
        PlatformCapabilities.Launch
        | PlatformCapabilities.PlayTime
        | PlatformCapabilities.Screenshot
        | PlatformCapabilities.OfficialBackground
        | PlatformCapabilities.OfficialNotices
        | PlatformCapabilities.InstallAndUpdate;

    public IReadOnlyList<PlatformLauncherDescriptor> Launchers { get; } =
    [
        new PlatformLauncherDescriptor(
            PlatformIds.LauncherManjuuCN,
            "蛮啾网络 (国服)",
            ServerRegion.miHoYo,
            "ms-appx:///Assets/Image/icon_hyperion.png",
            "ms-appx:///Assets/Image/gameicon_hyperion.png",
            PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.OfficialBackground | PlatformCapabilities.InstallAndUpdate,
            EnabledByDefault: true),
    ];

    public ManjuuPlatformProvider(HttpClient httpClient, ILogger<ManjuuPlatformProvider> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public bool HandlesLauncher(string? launcherId) =>
        string.Equals(launcherId, PlatformIds.LauncherManjuuCN, StringComparison.OrdinalIgnoreCase);

    public bool HandlesGame(GameId gameId) => gameId == PlatformIds.AzurPromiliaCN;

    public IHoYoPlayClient CreateClient(LauncherConfig config, string language)
        => new ManjuuHoYoPlayClient(this, config, language);

    public Task<Version?> GetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installPath)) return Task.FromResult<Version?>(null);
        string indexVerFile = Path.Combine(installPath, "_index", "version");
        if (File.Exists(indexVerFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(indexVerFile));
                string? raw = (doc.RootElement.TryGetProperty("versionName", out var vn) && vn.ValueKind == JsonValueKind.String ? vn.GetString() : null)
                    ?? (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null);
                if (BasePlatformClient.TryParseLooseVersion(raw, out var parsed))
                {
                    return Task.FromResult(parsed);
                }
            }
            catch { }
        }

        if (PlatformInstallRunner.ReadVersionMarker(installPath) is Version markerVer)
        {
            return Task.FromResult<Version?>(markerVer);
        }
        return Task.FromResult(BasePlatformClient.ReadExeFileVersionOrFallback(Path.Combine(installPath, ExeFileName)));
    }

    public async Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var doc = await SignedGetAsync("/pc-launcher/client/gameversion/config", new() { ["launcherId"] = LauncherIdCode }, cancellationToken).ConfigureAwait(false);
            if (doc is not null && doc.RootElement.TryGetProperty("data", out var data))
            {
                Version? latest = null;
                Version? predownload = null;
                if (data.TryGetProperty("released", out var released) && released.ValueKind == JsonValueKind.Object)
                {
                    string? rawVer = (released.TryGetProperty("versionName", out var vn) ? vn.GetString() : null)
                        ?? (released.TryGetProperty("version", out var v) ? v.GetString() : null);
                    BasePlatformClient.TryParseLooseVersion(rawVer, out latest);
                }
                if (data.TryGetProperty("preload", out var preload) && preload.ValueKind == JsonValueKind.Object)
                {
                    string? rawPre = (preload.TryGetProperty("versionName", out var pvn) ? pvn.GetString() : null)
                        ?? (preload.TryGetProperty("version", out var pv) ? pv.GetString() : null);
                    BasePlatformClient.TryParseLooseVersion(rawPre, out predownload);
                }
                return (latest, predownload);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Manjuu GetLatestVersionAsync failed");
        }
        return (null, null);
    }

    public Task<PlatformInstallPlan?> BuildInstallPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
        => BuildPlanInternalAsync(gameId, isPredownload: false, cancellationToken);

    public Task<PlatformInstallPlan?> BuildPredownloadPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
        => BuildPlanInternalAsync(gameId, isPredownload: true, cancellationToken);

    private async Task<PlatformInstallPlan?> BuildPlanInternalAsync(GameId gameId, bool isPredownload, CancellationToken cancellationToken)
    {
        using var pkgDoc = await SignedGetAsync("/pc-launcher/client/gameversion/packageconfig", new() { ["launcherId"] = LauncherIdCode, ["uid"] = "" }, cancellationToken).ConfigureAwait(false);
        if (pkgDoc is null || !pkgDoc.RootElement.TryGetProperty("data", out var data))
        {
            if (isPredownload) return null;
            throw new InvalidDataException("无法获取蛮啾（蓝色星原）官方下载配置。");
        }

        JsonElement targetNode = data;
        if (isPredownload)
        {
            if (!data.TryGetProperty("preload", out targetNode) || targetNode.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
        }
        else if (data.TryGetProperty("released", out var relNode) && relNode.ValueKind == JsonValueKind.Object)
        {
            targetNode = relNode;
        }

        string version = (targetNode.TryGetProperty("versionName", out var vnEl) ? vnEl.GetString() : null)
            ?? (targetNode.TryGetProperty("version", out var vEl) ? vEl.GetString() : null)
            ?? "1.0.0";
        string? downloadUrl = null;
        var cdnBases = new List<string>();

        if (targetNode.TryGetProperty("gamePackageList", out var pkgList) && pkgList.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in pkgList.EnumerateArray())
            {
                if (entry.TryGetProperty("packageType", out var pt) && pt.ValueKind == JsonValueKind.Number && pt.GetInt32() == 2)
                {
                    downloadUrl = (entry.TryGetProperty("downloadUrl", out var du) ? du.GetString() : null)
                        ?? (entry.TryGetProperty("url", out var u) ? u.GetString() : null);
                    break;
                }
            }
        }
        if (targetNode.TryGetProperty("domainList", out var domainArr) && domainArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in domainArr.EnumerateArray())
            {
                if (!string.IsNullOrWhiteSpace(d.GetString())) cdnBases.Add(d.GetString()!.TrimEnd('/'));
            }
        }
        if (string.IsNullOrWhiteSpace(downloadUrl) && targetNode.TryGetProperty("package", out var pkgObj))
        {
            downloadUrl = pkgObj.TryGetProperty("downloadUrl", out var dEl) ? dEl.GetString() : null;
            if (pkgObj.TryGetProperty("cdnBaseUrls", out var cdnArr) && cdnArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cdnArr.EnumerateArray())
                {
                    if (!string.IsNullOrWhiteSpace(c.GetString())) cdnBases.Add(c.GetString()!.TrimEnd('/'));
                }
            }
        }
        if (cdnBases.Count == 0)
        {
            cdnBases.Add(CdnBaseUrl);
            cdnBases.Add(CdnBackupBaseUrl);
        }
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            if (isPredownload) return null;
            throw new InvalidDataException("蛮啾官方接口当前未开放可下载的游戏包索引（可能尚未开服/开测）。");
        }

        byte[]? encryptedIndex = null;
        foreach (string cdn in cdnBases)
        {
            try
            {
                string indexUrl = $"{cdn}/{downloadUrl.TrimStart('/')}";
                using var resp = await _httpClient.GetAsync(indexUrl, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                encryptedIndex = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch { }
        }
        if (encryptedIndex is null)
        {
            throw new InvalidDataException("下载蛮啾版本索引文件失败。");
        }

        string plainText = DecryptIndex(encryptedIndex);
        var items = new List<PlatformDownloadItem>();
        foreach (string rawLine in plainText.Split('\n'))
        {
            string line = rawLine.Trim().TrimEnd(',');
            if (line.Length == 0) continue;
            string[] parts = line.Split(',');
            if (parts.Length >= 5 && !string.IsNullOrWhiteSpace(parts[4]))
            {
                long size = long.TryParse(parts[1], out var s) ? s : 0;
                string md5 = parts[2].Trim();
                string relPath = parts[3].Trim().TrimStart('/');
                string remotePath = parts[4].Trim().TrimStart('/');
                string primary = $"{cdnBases[0]}/{remotePath}";
                var backups = cdnBases.Skip(1).Select(b => $"{b}/{remotePath}").ToList();
                items.Add(new PlatformDownloadItem(relPath, primary, backups, size, md5));
            }
        }

        return new PlatformInstallPlan(gameId, "蓝色星原：旅谣", version, PlatformInstallMode.FileManifest, items, IsPredownload: isPredownload);
    }

    public Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installPath)) return Task.FromResult<string?>(null);
        string exe = Path.Combine(installPath, ExeFileName);
        return Task.FromResult<string?>(File.Exists(exe) ? exe : null);
    }

    public Task<string?> ResolveLaunchArgumentsAsync(GameId gameId, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(LaunchArgument);

    private static string DecryptIndex(byte[] encrypted)
    {
        string b64 = Encoding.UTF8.GetString(encrypted).Trim();
        byte[] cipher = Convert.FromBase64String(b64);
        using Aes aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(IndexAesKey);
        aes.IV = Encoding.UTF8.GetBytes(IndexAesIV);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using ICryptoTransform dec = aes.CreateDecryptor();
        byte[] plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
        return Encoding.UTF8.GetString(plain);
    }

    private async Task<JsonDocument?> SignedGetAsync(string path, Dictionary<string, string> query, CancellationToken cancellationToken)
    {
        string queryString = string.Join('&', query.Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        string signSource = string.Concat(timestamp, queryString, "", LauncherAppId, ChannelCode, SecretKey);
        string sign = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(signSource)));

        foreach (string baseUrl in new[] { ApiBaseUrl, ApiBackupBaseUrl })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{path}?{queryString}");
                req.Headers.TryAddWithoutValidation("timestamp", timestamp);
                req.Headers.TryAddWithoutValidation("sign", sign);
                req.Headers.TryAddWithoutValidation("device-id", Guid.NewGuid().ToString());
                req.Headers.TryAddWithoutValidation("grp-app-id", LauncherAppId);
                req.Headers.TryAddWithoutValidation("grp-platform", "Launcher");
                req.Headers.TryAddWithoutValidation("grp-channel-code", ChannelCode);
                req.Headers.TryAddWithoutValidation("grp-sub-channel-code", SubChannelCode);
                req.Headers.TryAddWithoutValidation("sdk-version", LauncherVersion);
                req.Headers.TryAddWithoutValidation("channel-sdk-version", LauncherVersion);
                req.Headers.TryAddWithoutValidation("grp-launcher-version-code", LauncherVersion);
                req.Headers.TryAddWithoutValidation("grp-trace-id", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
                req.Headers.TryAddWithoutValidation("lang", "zh-Hans");

                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.GetInt32() == 0)
                {
                    return doc;
                }
                doc.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Manjuu SignedGetAsync failed on {BaseUrl}", baseUrl);
            }
        }
        return null;
    }

    private async Task<string?> FetchBackgroundUrlAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var doc = await SignedGetAsync("/pc-launcher/client/launcher/contentconfig", new() { ["launcherId"] = LauncherIdCode }, cancellationToken).ConfigureAwait(false);
            if (doc is not null && doc.RootElement.TryGetProperty("data", out var data))
            {
                if (data.TryGetProperty("bgImageUrl", out var bg) && !string.IsNullOrWhiteSpace(bg.GetString()))
                    return bg.GetString();
                if (data.TryGetProperty("backgroundUrl", out var bg2) && !string.IsNullOrWhiteSpace(bg2.GetString()))
                    return bg2.GetString();
            }
        }
        catch { }
        return null;
    }

    private async Task<JsonDocument?> WebNoticeGetAsync(string path, string queryString, CancellationToken cancellationToken)
    {
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        string sign = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(string.Concat(timestamp, queryString))));

        foreach (string baseUrl in new[] { ApiBaseUrl, ApiBackupBaseUrl })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{path}?{queryString}");
                req.Headers.TryAddWithoutValidation("device-id", Guid.NewGuid().ToString());
                req.Headers.TryAddWithoutValidation("grp-trace-id", "");
                req.Headers.TryAddWithoutValidation("sdk-version", "2.4.1");
                req.Headers.TryAddWithoutValidation("lang", "zh-Hans");
                req.Headers.TryAddWithoutValidation("timestamp", timestamp);
                req.Headers.TryAddWithoutValidation("sign", sign);

                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.GetInt32() == 0)
                {
                    return doc;
                }
                doc.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Manjuu WebNoticeGetAsync failed on {BaseUrl}", baseUrl);
            }
        }
        return null;
    }

    private async Task<GameContent> FetchOfficialContentAsync(string language, CancellationToken cancellationToken)
    {
        var content = new GameContent
        {
            GameId = PlatformIds.AzurPromiliaCN,
            Language = language,
            Banners = [],
            Posts = [],
            SocialMediaList = [],
        };
        try
        {
            using var doc = await WebNoticeGetAsync(
                "/announce/web/announcement/pagelatestlist",
                "gameId=35&pageSize=10",
                cancellationToken).ConfigureAwait(false);
            if (doc is null || !doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                return content;
            }
            int idx = 0;
            foreach (var row in rows.EnumerateArray())
            {
                string? id = row.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
                string? title = row.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;
                string link = $"https://azurpromilia.manjuu.com/home/news/detail/{id}/";
                string date = "";
                if (row.TryGetProperty("startTime", out var stEl) && stEl.TryGetInt64(out var ms) && ms > 0)
                {
                    date = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("MM/dd");
                }
                string rawType = row.TryGetProperty("type", out var tyEl) ? (tyEl.GetString() ?? "") : "";
                string postType = string.Equals(rawType, "activity", StringComparison.OrdinalIgnoreCase)
                    ? GamePostType.POST_TYPE_ACTIVITY
                    : GamePostType.POST_TYPE_ANNOUNCE;

                content.Posts.Add(new GamePost
                {
                    Id = $"manjuupost{idx}",
                    Type = postType,
                    Title = title,
                    Link = link,
                    Date = date,
                });

                if (content.Banners.Count < 4
                    && row.TryGetProperty("pcCoverImageUrl", out var imgEl)
                    && !string.IsNullOrWhiteSpace(imgEl.GetString()))
                {
                    content.Banners.Add(new GameBanner
                    {
                        Id = $"manjuubanner{idx}",
                        Image = new GameImage { Url = imgEl.GetString()!, Link = link },
                    });
                }
                idx++;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Manjuu FetchOfficialContentAsync failed");
        }
        return content;
    }

    private sealed class ManjuuHoYoPlayClient : BasePlatformClient
    {
        private readonly ManjuuPlatformProvider _owner;

        public ManjuuHoYoPlayClient(ManjuuPlatformProvider owner, LauncherConfig config, string language)
            : base(config, language)
        {
            _owner = owner;
        }

        public override Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<List<GameInfo>>(
            [
                new GameInfo
                {
                    Id = PlatformIds.AzurPromiliaCN.Id,
                    GameBiz = PlatformIds.AzurPromiliaCN.GameBiz,
                    DisplayStatus = GameInfoDisplayStatus.LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE,
                    GameServerConfigs = [],
                    Display = new GameInfoDisplay
                    {
                        Language = Language,
                        Name = "蓝色星原：旅谣",
                        Title = "蓝色星原：旅谣",
                        Subtitle = "蓝色星原：旅谣",
                        Introduction = "蓝色星原：旅谣",
                        Icon = CreateImage("ms-appx:///Assets/Image/icon_azur_promilia.png"),
                        Background = CreateImage("ms-appx:///Assets/Image/bg_azur_promilia.jpg"),
                        Logo = CreateImage("ms-appx:///Assets/Image/logo_azur_promilia.png"),
                        TopLeftLogo = CreateImage("ms-appx:///Assets/Image/logo_azur_promilia.png"),
                        Thumbnail = CreateImage("ms-appx:///Assets/Image/card_azur_promilia.jpg"),
                        Shortcut = CreateImage("ms-appx:///Assets/Image/icon_azur_promilia.png"),
                        WpfIcon = CreateImage("ms-appx:///Assets/Image/icon_azur_promilia.png"),
                    },
                }
            ]);
        }

        public override async Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
        {
            string? bg = await _owner.FetchBackgroundUrlAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(bg))
            {
                bg = "ms-appx:///Assets/Image/bg_azur_promilia.jpg";
            }
            return
            [
                new GameBackgroundInfo
                {
                    GameId = PlatformIds.AzurPromiliaCN,
                    Backgrounds =
                    [
                        new GameBackground
                        {
                            Id = "manjuubgazurpromilia",
                            Type = GameBackground.BACKGROUND_TYPE_UNSPECIFIED,
                            Background = CreateImage(bg),
                            Video = CreateImage(""),
                            Icon = CreateImage("ms-appx:///Assets/Image/icon_azur_promilia.png"),
                            Theme = CreateImage(""),
                        }
                    ],
                }
            ];
        }

        public override async Task<GameContent> GetGameContentAsync(GameId gameId, CancellationToken cancellationToken = default)
        {
            return await _owner.FetchOfficialContentAsync(Language, cancellationToken).ConfigureAwait(false);
        }

        public override Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        {
            if (gameIds is not null && !gameIds.Contains(PlatformIds.AzurPromiliaCN))
            {
                return Task.FromResult<List<GameConfig>>([]);
            }
            return Task.FromResult<List<GameConfig>>(
            [
                new GameConfig
                {
                    GameId = PlatformIds.AzurPromiliaCN,
                    ExeFileName = ExeFileName,
                    InstallationDir = "AzurPromilia_Game",
                    GameScreenshotDir = "ScreenShot",
                    DefaultDownloadMode = DownloadMode.DOWNLOAD_MODE_FILE,
                }
            ]);
        }
    }
}
