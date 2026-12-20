using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Platforms.Install;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Platforms.Hypergryph;

public sealed record HypergryphGameProfile(
    GameId GameId,
    string LauncherId,
    string DisplayName,
    string Subtitle,
    string ExeFileName,
    string InstallDirName,
    string ScreenshotRelDir,
    string BatchProxyUrl,
    string WebBatchProxyUrl,
    string LauncherAppCode,
    string GameAppCode,
    string Channel,
    string SubChannel,
    string FallbackIconUrl);

/// <summary>
/// Hypergryph / Gryphline platform provider (Arknights CN, Arknights: Endfield CN & Global).
/// Integrates official batch_proxy (version & package downloads) and web/batch_proxy (backgrounds, banners, notices).
/// </summary>
public sealed class HypergryphPlatformProvider : IPlatformInstallableProvider
{
    private const string ChinaBatchProxy = "https://launcher.hypergryph.com/api/proxy/batch_proxy";
    private const string GlobalBatchProxy = "https://launcher.gryphline.com/api/proxy/batch_proxy";
    private const string ChinaWebBatchProxy = "https://launcher.hypergryph.com/api/proxy/web/batch_proxy";
    private const string GlobalWebBatchProxy = "https://launcher.gryphline.com/api/proxy/web/batch_proxy";
    private const string ChinaLauncherAppCode = "abYeZZ16BPluCFyT";
    private const string GlobalLauncherAppCode = "TiaytKBUIEdoEwRT";

    // AES-256-CBC key/IV for Hypergryph local config.ini (MIT reference: HuaXiaoLing-Launcher / Hi3Helper)
    private static readonly byte[] ConfigAesKey =
    [
        192, 243, 14, 28, 231, 99, 187, 194, 28, 195, 85, 163, 67, 3, 172, 80,
        57, 148, 68, 191, 246, 140, 74, 34, 175, 57, 140, 10, 22, 110, 225, 67,
    ];
    private static readonly byte[] ConfigAesIv =
    [
        51, 70, 120, 97, 25, 39, 80, 100, 149, 1, 147, 114, 100, 96, 132, 0,
    ];

    private readonly HttpClient _httpClient;
    private readonly ILogger<HypergryphPlatformProvider> _logger;

    private static readonly IReadOnlyList<HypergryphGameProfile> Profiles =
    [
        new HypergryphGameProfile(
            PlatformIds.EndfieldCN,
            PlatformIds.LauncherHypergryphCN,
            "明日方舟：终末地",
            "明日方舟：终末地",
            "Endfield.exe",
            "Endfield",
            "Endfield_Data\\ScreenShots",
            ChinaBatchProxy,
            ChinaWebBatchProxy,
            ChinaLauncherAppCode,
            "6LL0KJuqHBVz33WK",
            "1",
            "1",
            "ms-appx:///Assets/Image/icon_endfield.png"),
        new HypergryphGameProfile(
            PlatformIds.ArknightsCN,
            PlatformIds.LauncherHypergryphCN,
            "明日方舟",
            "明日方舟",
            "Arknights.exe",
            "Arknights",
            "ScreenShots",
            ChinaBatchProxy,
            ChinaWebBatchProxy,
            ChinaLauncherAppCode,
            "GzD1CpaWgmSq1wew",
            "1",
            "1",
            "ms-appx:///Assets/Image/icon_arknights.png"),
        new HypergryphGameProfile(
            PlatformIds.EndfieldGlobal,
            PlatformIds.LauncherHypergryphGlobal,
            "明日方舟：终末地",
            "明日方舟：终末地",
            "Endfield.exe",
            "Endfield",
            "Endfield_Data\\ScreenShots",
            GlobalBatchProxy,
            GlobalWebBatchProxy,
            GlobalLauncherAppCode,
            "YDUTE5gscDZ229CW",
            "6",
            "6",
            "ms-appx:///Assets/Image/icon_endfield.png"),
    ];

    public string ProviderId => "hypergryph";

    public PlatformCapabilities Capabilities =>
        PlatformCapabilities.Launch
        | PlatformCapabilities.PlayTime
        | PlatformCapabilities.Screenshot
        | PlatformCapabilities.OfficialBackground
        | PlatformCapabilities.OfficialNotices
        | PlatformCapabilities.InstallAndUpdate
        | PlatformCapabilities.GachaLog
        | PlatformCapabilities.MultiServer;

    public IReadOnlyList<PlatformLauncherDescriptor> Launchers { get; } =
    [
        new PlatformLauncherDescriptor(
            PlatformIds.LauncherHypergryphCN,
            "鹰角网络 (国服)",
            ServerRegion.miHoYo,
            "ms-appx:///Assets/Image/icon_hyperion.png",
            "ms-appx:///Assets/Image/gameicon_hyperion.png",
            PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.OfficialBackground | PlatformCapabilities.OfficialNotices | PlatformCapabilities.InstallAndUpdate | PlatformCapabilities.GachaLog,
            EnabledByDefault: true),
        new PlatformLauncherDescriptor(
            PlatformIds.LauncherHypergryphGlobal,
            "Gryphline (国际服)",
            ServerRegion.HoYoverse,
            "ms-appx:///Assets/Image/icon_hoyolab.png",
            "ms-appx:///Assets/Image/gameicon_hoyolab.png",
            PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.OfficialBackground | PlatformCapabilities.OfficialNotices | PlatformCapabilities.InstallAndUpdate | PlatformCapabilities.GachaLog,
            EnabledByDefault: false),
    ];

    public HypergryphPlatformProvider(HttpClient httpClient, ILogger<HypergryphPlatformProvider> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public bool HandlesLauncher(string? launcherId) =>
        string.Equals(launcherId, PlatformIds.LauncherHypergryphCN, StringComparison.OrdinalIgnoreCase)
        || string.Equals(launcherId, PlatformIds.LauncherHypergryphGlobal, StringComparison.OrdinalIgnoreCase);

    public bool HandlesGame(GameId gameId) => Profiles.Any(p => p.GameId == gameId);

    public IHoYoPlayClient CreateClient(LauncherConfig config, string language)
        => new HypergryphHoYoPlayClient(this, config, language);

    public Task<Version?> GetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null || string.IsNullOrWhiteSpace(installPath))
        {
            return Task.FromResult<Version?>(null);
        }

        if (PlatformInstallRunner.ReadVersionMarker(installPath) is Version markerVer)
        {
            return Task.FromResult<Version?>(markerVer);
        }

        string[] candidateFiles =
        [
            Path.Combine(installPath, "config.json"),
            Path.Combine(installPath, "version.txt"),
        ];
        foreach (var file in candidateFiles)
        {
            if (File.Exists(file))
            {
                try
                {
                    var text = File.ReadAllText(file);
                    if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        using var doc = JsonDocument.Parse(text);
                        if (doc.RootElement.TryGetProperty("version", out var verProp)
                            && BasePlatformClient.TryParseLooseVersion(verProp.GetString(), out var ver))
                        {
                            return Task.FromResult(ver);
                        }
                    }
                    else if (BasePlatformClient.TryParseLooseVersion(text, out var ver))
                    {
                        return Task.FromResult(ver);
                    }
                }
                catch { }
            }
        }

        string configIni = Path.Combine(installPath, "config.ini");
        if (File.Exists(configIni))
        {
            try
            {
                string? iniText = TryReadHypergryphConfigIni(configIni);
                if (!string.IsNullOrWhiteSpace(iniText))
                {
                    foreach (var line in iniText.Split('\n'))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.StartsWith("version=", StringComparison.OrdinalIgnoreCase))
                        {
                            string raw = trimmed["version=".Length..].Trim();
                            if (BasePlatformClient.TryParseLooseVersion(raw, out var parsed))
                            {
                                return Task.FromResult(parsed);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        var exePath = Path.Combine(installPath, profile.ExeFileName);
        return Task.FromResult(BasePlatformClient.ReadExeFileVersionOrFallback(exePath));
    }

    private static string? TryReadHypergryphConfigIni(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length >= 16 && raw.Length % 16 == 0)
        {
            try
            {
                using var aes = Aes.Create();
                aes.Key = ConfigAesKey;
                aes.IV = ConfigAesIv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using var dec = aes.CreateDecryptor();
                byte[] plain = dec.TransformFinalBlock(raw, 0, raw.Length);
                string text = Encoding.UTF8.GetString(plain);
                if (text.Contains("version=", StringComparison.OrdinalIgnoreCase))
                {
                    return text;
                }
            }
            catch { }
        }
        return Encoding.UTF8.GetString(raw);
    }

    public async Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null) return (null, null);

        try
        {
            using var doc = await QueryLatestGameAsync(profile, null, cancellationToken).ConfigureAwait(false);
            if (doc is not null && TryGetLatestGameRsp(doc.RootElement, out var gameRsp))
            {
                Version? latest = null;
                Version? predownload = null;
                if (gameRsp.TryGetProperty("version", out var verEl))
                {
                    BasePlatformClient.TryParseLooseVersion(verEl.GetString(), out latest);
                }
                if (gameRsp.TryGetProperty("pre_patch", out var prePatch)
                    && prePatch.ValueKind == JsonValueKind.Object
                    && prePatch.TryGetProperty("version", out var preVerEl))
                {
                    BasePlatformClient.TryParseLooseVersion(preVerEl.GetString(), out predownload);
                }
                else if (gameRsp.TryGetProperty("pre_download_game", out var preGame)
                    && preGame.ValueKind == JsonValueKind.Object
                    && preGame.TryGetProperty("version", out var preVerEl2))
                {
                    BasePlatformClient.TryParseLooseVersion(preVerEl2.GetString(), out predownload);
                }
                return (latest, predownload);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hypergryph GetLatestVersionAsync failed for {GameId}", gameId.Id);
        }
        return (null, null);
    }

    public static (string ChannelName, bool IsBilibili) DetectLocalChannel(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            return ("未知", false);
        }
        try
        {
            string configIni = Path.Combine(installPath, "config.ini");
            if (File.Exists(configIni))
            {
                string? iniText = TryReadHypergryphConfigIni(configIni);
                if (!string.IsNullOrWhiteSpace(iniText))
                {
                    foreach (string line in iniText.Split('\n'))
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("channel=", StringComparison.OrdinalIgnoreCase))
                        {
                            string ch = trimmed["channel=".Length..].Trim();
                            if (ch == "2") return ("Bilibili 渠道服", true);
                            if (ch == "6") return ("Gryphline 国际服", false);
                            if (ch == "1") return ("鹰角官服", false);
                        }
                    }
                }
            }
        }
        catch { }
        return ("鹰角官服", false);
    }

    public async Task<PlatformInstallPlan?> BuildInstallPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null) return null;

        using var doc = await QueryLatestGameAsync(profile, localVersion, cancellationToken).ConfigureAwait(false);
        if (doc is null || !TryGetLatestGameRsp(doc.RootElement, out var gameRsp))
        {
            throw new InvalidDataException($"无法获取鹰角官方 {profile.DisplayName} 安装包信息。");
        }

        string version = gameRsp.TryGetProperty("version", out var vEl) ? (vEl.GetString() ?? "1.0.0") : "1.0.0";
        var items = new List<PlatformDownloadItem>();
        List<string>? deleteFiles = null;

        void CollectArchivePacks(JsonElement arr, string prefix)
        {
            int idx = 0;
            foreach (var pack in arr.EnumerateArray())
            {
                string? url = pack.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(url)) continue;
                long size = 0;
                if (pack.TryGetProperty("package_size", out var sEl) || pack.TryGetProperty("size", out sEl))
                {
                    if (sEl.ValueKind == JsonValueKind.Number) sEl.TryGetInt64(out size);
                    else if (sEl.ValueKind == JsonValueKind.String) long.TryParse(sEl.GetString(), out size);
                }
                string? md5 = pack.TryGetProperty("md5", out var mEl) ? mEl.GetString() : null;
                string fileName = Path.GetFileName(new Uri(url).AbsolutePath);
                if (string.IsNullOrWhiteSpace(fileName)) fileName = $"{prefix}_{idx++}.zip";
                items.Add(new PlatformDownloadItem(fileName, url, [], size, md5, IsArchive: true));
            }
        }

        // Prefer incremental patch when localVersion is known and official API returned a matching patch
        bool usingIncrementalPatch = false;
        if (!string.IsNullOrWhiteSpace(localVersion)
            && gameRsp.TryGetProperty("patch", out var patchEl)
            && patchEl.ValueKind == JsonValueKind.Object)
        {
            if (patchEl.TryGetProperty("patches", out var patches) && patches.ValueKind == JsonValueKind.Array)
            {
                CollectArchivePacks(patches, "patch");
            }
            else if (patchEl.TryGetProperty("packs", out var patchPacks) && patchPacks.ValueKind == JsonValueKind.Array)
            {
                CollectArchivePacks(patchPacks, "patch");
            }
            if (items.Count > 0)
            {
                usingIncrementalPatch = true;
                if (patchEl.TryGetProperty("delete_files", out var delArr) && delArr.ValueKind == JsonValueKind.Array)
                {
                    deleteFiles = delArr.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                        .Select(x => x.GetString()!.TrimStart('/'))
                        .ToList();
                }
            }
        }

        if (!usingIncrementalPatch
            && gameRsp.TryGetProperty("pkg", out var pkg)
            && pkg.TryGetProperty("packs", out var packs)
            && packs.ValueKind == JsonValueKind.Array)
        {
            CollectArchivePacks(packs, "pack");
        }

        if (items.Count == 0)
        {
            throw new InvalidDataException($"鹰角官方接口未返回 {profile.DisplayName} 的可下载安装包列表。");
        }

        string label = usingIncrementalPatch ? $"{profile.DisplayName}（增量补丁）" : profile.DisplayName;
        return new PlatformInstallPlan(gameId, label, version, PlatformInstallMode.ArchiveParts, items, DeleteFiles: deleteFiles);
    }

    public async Task<PlatformInstallPlan?> BuildPredownloadPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null) return null;

        using var doc = await QueryLatestGameAsync(profile, null, cancellationToken).ConfigureAwait(false);
        if (doc is null || !TryGetLatestGameRsp(doc.RootElement, out var gameRsp))
        {
            return null;
        }

        string version = "";
        var items = new List<PlatformDownloadItem>();

        void CollectPacks(JsonElement arr)
        {
            int idx = 0;
            foreach (var pack in arr.EnumerateArray())
            {
                string? url = pack.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(url)) continue;
                long size = 0;
                if (pack.TryGetProperty("package_size", out var sEl) || pack.TryGetProperty("size", out sEl))
                {
                    if (sEl.ValueKind == JsonValueKind.Number) sEl.TryGetInt64(out size);
                    else if (sEl.ValueKind == JsonValueKind.String) long.TryParse(sEl.GetString(), out size);
                }
                string? md5 = pack.TryGetProperty("md5", out var mEl) ? mEl.GetString() : null;
                string fileName = Path.GetFileName(new Uri(url).AbsolutePath);
                if (string.IsNullOrWhiteSpace(fileName)) fileName = $"pre_pack_{idx++}.zip";
                items.Add(new PlatformDownloadItem(fileName, url, [], size, md5, IsArchive: true));
            }
        }

        if (gameRsp.TryGetProperty("pre_patch", out var prePatch) && prePatch.ValueKind == JsonValueKind.Object)
        {
            if (prePatch.TryGetProperty("version", out var pv)) version = pv.GetString() ?? "";
            if (prePatch.TryGetProperty("patches", out var patches) && patches.ValueKind == JsonValueKind.Array) CollectPacks(patches);
            else if (prePatch.TryGetProperty("packs", out var packs) && packs.ValueKind == JsonValueKind.Array) CollectPacks(packs);
        }
        else if (gameRsp.TryGetProperty("pre_download_game", out var preGame) && preGame.ValueKind == JsonValueKind.Object)
        {
            if (preGame.TryGetProperty("version", out var pv)) version = pv.GetString() ?? "";
            if (preGame.TryGetProperty("pkg", out var pkg) && pkg.TryGetProperty("packs", out var packs) && packs.ValueKind == JsonValueKind.Array)
            {
                CollectPacks(packs);
            }
        }

        return items.Count > 0
            ? new PlatformInstallPlan(gameId, profile.DisplayName, string.IsNullOrWhiteSpace(version) ? "predownload" : version, PlatformInstallMode.ArchiveParts, items, IsPredownload: true)
            : null;
    }

    public Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null || string.IsNullOrWhiteSpace(installPath))
        {
            return Task.FromResult<string?>(null);
        }
        string direct = Path.Combine(installPath, profile.ExeFileName);
        return Task.FromResult<string?>(File.Exists(direct) ? direct : null);
    }

    private async Task<JsonDocument?> QueryLatestGameAsync(HypergryphGameProfile profile, string? localVersion, CancellationToken cancellationToken)
    {
        var payload = new
        {
            seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            proxy_reqs = new object[]
            {
                new
                {
                    kind = "get_latest_game",
                    get_latest_game_req = new
                    {
                        appcode = profile.GameAppCode,
                        channel = profile.Channel,
                        launcher_appcode = profile.LauncherAppCode,
                        sub_channel = profile.SubChannel,
                        version = localVersion ?? "",
                    }
                }
            }
        };
        using var resp = await PlatformHttpHelper.PostAsJsonWithRetryAsync(_httpClient, profile.BatchProxyUrl, payload, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static bool TryGetLatestGameRsp(JsonElement root, out JsonElement gameRsp)
    {
        gameRsp = default;
        if (!root.TryGetProperty("proxy_rsps", out var rsps) || rsps.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        foreach (var item in rsps.EnumerateArray())
        {
            if (item.TryGetProperty("kind", out var k) && k.GetString() == "get_latest_game"
                && item.TryGetProperty("get_latest_game_rsp", out gameRsp))
            {
                return true;
            }
        }
        return false;
    }

    private async Task<(string? ImageUrl, string? VideoUrl, List<GameBanner> Banners, List<GamePost> Posts)> FetchWebContentAsync(
        HypergryphGameProfile profile,
        string language,
        CancellationToken cancellationToken)
    {
        string? img = null;
        string? vid = null;
        var banners = new List<GameBanner>();
        var posts = new List<GamePost>();

        try
        {
            var reqBody = new
            {
                appcode = profile.GameAppCode,
                language = string.IsNullOrWhiteSpace(language) ? "zh-cn" : language.ToLowerInvariant(),
                channel = profile.Channel,
                sub_channel = profile.SubChannel,
                platform = "Windows",
                source = "launcher",
            };
            var payload = new
            {
                proxy_reqs = new object[]
                {
                    new { kind = "get_main_bg_image", get_main_bg_image_req = reqBody },
                    new { kind = "get_banner", get_banner_req = reqBody },
                    new { kind = "get_announcement", get_announcement_req = reqBody },
                }
            };

            using var resp = await _httpClient.PostAsJsonAsync(profile.WebBatchProxyUrl, payload, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, null, banners, posts);

            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("proxy_rsps", out var rsps) || rsps.ValueKind != JsonValueKind.Array)
            {
                return (null, null, banners, posts);
            }

            foreach (var rsp in rsps.EnumerateArray())
            {
                string? kind = rsp.TryGetProperty("kind", out var k) ? k.GetString() : null;
                if (kind == "get_main_bg_image" && rsp.TryGetProperty("get_main_bg_image_rsp", out var bgRsp)
                    && bgRsp.TryGetProperty("main_bg_image", out var bgObj))
                {
                    img = bgObj.TryGetProperty("url", out var u) ? u.GetString() : null;
                    vid = bgObj.TryGetProperty("video_url", out var v) ? v.GetString() : null;
                }
                else if (kind == "get_banner" && rsp.TryGetProperty("get_banner_rsp", out var bannerRsp)
                    && bannerRsp.TryGetProperty("banners", out var bannerArr) && bannerArr.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var b in bannerArr.EnumerateArray())
                    {
                        string? url = b.TryGetProperty("url", out var u) ? u.GetString() : null;
                        string? jump = b.TryGetProperty("jump_url", out var j) ? j.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            banners.Add(new GameBanner
                            {
                                Id = $"hg_banner_{idx++}",
                                Image = new GameImage { Url = url, Link = jump ?? "" },
                            });
                        }
                    }
                }
                else if (kind == "get_announcement" && rsp.TryGetProperty("get_announcement_rsp", out var annRsp)
                    && annRsp.TryGetProperty("tabs", out var tabs) && tabs.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var tab in tabs.EnumerateArray())
                    {
                        if (!tab.TryGetProperty("announcements", out var anns) || anns.ValueKind != JsonValueKind.Array) continue;
                        foreach (var a in anns.EnumerateArray())
                        {
                            string? title = a.TryGetProperty("content", out var c) ? c.GetString() : null;
                            string? link = a.TryGetProperty("jump_url", out var j) ? j.GetString() : null;
                            string? date = a.TryGetProperty("date", out var d) ? d.GetString() : "";
                            if (!string.IsNullOrWhiteSpace(title))
                            {
                                posts.Add(new GamePost
                                {
                                    Id = $"hg_post_{idx++}",
                                    Type = GamePostType.POST_TYPE_ANNOUNCE,
                                    Title = title,
                                    Link = link ?? "",
                                    Date = date ?? "",
                                });
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hypergryph FetchWebContentAsync failed for {GameId}", profile.GameId.Id);
        }

        return (img, vid, banners, posts);
    }

    private sealed class HypergryphHoYoPlayClient : BasePlatformClient
    {
        private readonly HypergryphPlatformProvider _owner;
        private readonly IReadOnlyList<HypergryphGameProfile> _profiles;

        public HypergryphHoYoPlayClient(HypergryphPlatformProvider owner, LauncherConfig config, string language)
            : base(config, language)
        {
            _owner = owner;
            _profiles = Profiles.Where(p => string.Equals(p.LauncherId, config.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public override Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default)
        {
            var list = _profiles.Select(p => new GameInfo
            {
                Id = p.GameId.Id,
                GameBiz = p.GameId.GameBiz,
                DisplayStatus = GameInfoDisplayStatus.LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE,
                GameServerConfigs = [],
                Display = new GameInfoDisplay
                {
                    Language = Language,
                    Name = p.DisplayName,
                    Title = p.DisplayName,
                    Subtitle = p.Subtitle,
                    Introduction = p.Subtitle,
                    Icon = CreateImage(p.FallbackIconUrl),
                    Background = CreateImage(""),
                    Logo = CreateImage(p.GameId == PlatformIds.ArknightsCN ? "ms-appx:///Assets/Image/logo_arknights.png" : "ms-appx:///Assets/Image/logo_endfield.png"),
                    TopLeftLogo = CreateImage(p.GameId == PlatformIds.ArknightsCN ? "ms-appx:///Assets/Image/logo_arknights.png" : "ms-appx:///Assets/Image/logo_endfield.png"),
                    Thumbnail = CreateImage(p.GameId == PlatformIds.ArknightsCN ? "ms-appx:///Assets/Image/card_arknights.jpg" : "ms-appx:///Assets/Image/card_endfield.jpg"),
                    Shortcut = CreateImage(p.FallbackIconUrl),
                    WpfIcon = CreateImage(p.FallbackIconUrl),
                },
            }).ToList();
            return Task.FromResult(list);
        }

        public override async Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
        {
            var list = new List<GameBackgroundInfo>();
            foreach (var p in _profiles)
            {
                var (img, vid, _, _) = await _owner.FetchWebContentAsync(p, Language, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(img) && string.IsNullOrWhiteSpace(vid)) continue;
                list.Add(new GameBackgroundInfo
                {
                    GameId = p.GameId,
                    Backgrounds =
                    [
                        new GameBackground
                        {
                            Id = $"hgbg{p.GameId.Id.Replace("_", "")}",
                            Type = !string.IsNullOrWhiteSpace(vid) ? GameBackground.BACKGROUND_TYPE_VIDEO : GameBackground.BACKGROUND_TYPE_UNSPECIFIED,
                            Background = CreateImage(img ?? vid),
                            Video = CreateImage(vid),
                            Icon = CreateImage(p.FallbackIconUrl),
                            Theme = CreateImage(""),
                        }
                    ],
                });
            }
            return list;
        }

        public override async Task<GameContent> GetGameContentAsync(GameId gameId, CancellationToken cancellationToken = default)
        {
            var profile = _profiles.FirstOrDefault(p => p.GameId == gameId);
            if (profile is null) return await base.GetGameContentAsync(gameId, cancellationToken).ConfigureAwait(false);
            var (_, _, banners, posts) = await _owner.FetchWebContentAsync(profile, Language, cancellationToken).ConfigureAwait(false);
            return new GameContent
            {
                GameId = gameId,
                Language = Language,
                Banners = banners,
                Posts = posts,
                SocialMediaList = [],
            };
        }

        public override Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        {
            var filter = gameIds?.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var list = _profiles
                .Where(p => filter is null || filter.Contains(p.GameId.Id))
                .Select(p => new GameConfig
                {
                    GameId = p.GameId,
                    ExeFileName = p.ExeFileName,
                    InstallationDir = p.InstallDirName,
                    GameScreenshotDir = p.ScreenshotRelDir,
                    DefaultDownloadMode = DownloadMode.DOWNLOAD_MODE_FILE,
                })
                .ToList();
            return Task.FromResult(list);
        }
    }
}
