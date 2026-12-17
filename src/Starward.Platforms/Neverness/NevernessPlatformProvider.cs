using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Platforms.Install;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Starward.Platforms.Neverness;

/// <summary>
/// Neverness to Everness (异环 / Hotta Studio / Perfect World) platform provider.
/// Implements official launcher-side resource download, update, and MD5 verification/repair
/// via Version.ini -> AllFiles.xml -> per-file single-entry .zip archives, plus official website notices.
/// Protocol reference: Sparkle0v0Hxl/HuaXiaoLing-Launcher (MIT License).
/// </summary>
public sealed class NevernessPlatformProvider : IPlatformInstallableProvider
{
    private const string DefaultVersionIniUrl = "https://yhcdn1.wmupd.com/hd/publish_ob/launcher/Version.ini";
    private const string OfficialWebsiteUrl = "https://yh.wanmei.com/";
    private const string ExeFileName = "NTELauncher.exe";
    private const string InstallDirName = "NevernessToEverness";
    private const string ScreenshotRelDir = "Saved\\Screenshots";

    private static readonly string[] AlternateExeRelPaths =
    [
        "NTELauncher\\NTELauncher.exe",
        "HT\\Binaries\\Win64\\HT-Win64-Shipping.exe",
        "NTE.exe",
        "Client\\Binaries\\Win64\\NTE-Win64-Shipping.exe",
    ];

    private readonly HttpClient _httpClient;
    private readonly ILogger<NevernessPlatformProvider> _logger;
    private (string Version, string FileListUrl)? _cachedVersion;
    private DateTimeOffset _cachedVersionAt;

    public string ProviderId => "neverness";

    public IReadOnlyList<string> GetFallbackProcessNames(GameId gameId) => ["HT-Win64-Shipping", "NTE-Win64-Shipping"];

    public PlatformCapabilities Capabilities =>
        PlatformCapabilities.Launch
        | PlatformCapabilities.PlayTime
        | PlatformCapabilities.Screenshot
        | PlatformCapabilities.OfficialBackground
        | PlatformCapabilities.InstallAndUpdate;

    public IReadOnlyList<PlatformLauncherDescriptor> Launchers { get; } =
    [
        new PlatformLauncherDescriptor(
            PlatformIds.LauncherNevernessCN,
            "异环",
            ServerRegion.miHoYo,
            "ms-appx:///Assets/Image/card_neverness.jpg",
            "ms-appx:///Assets/Image/Transparent.png",
            PlatformCapabilities.Launch
            | PlatformCapabilities.PlayTime
            | PlatformCapabilities.Screenshot
            | PlatformCapabilities.OfficialBackground
            | PlatformCapabilities.InstallAndUpdate,
            EnabledByDefault: true),
    ];

    public NevernessPlatformProvider(HttpClient httpClient, ILogger<NevernessPlatformProvider> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public bool HandlesLauncher(string? launcherId) =>
        string.Equals(launcherId, PlatformIds.LauncherNevernessCN, StringComparison.OrdinalIgnoreCase);

    public bool HandlesGame(GameId gameId) => gameId == PlatformIds.NevernessCN;

    public IHoYoPlayClient CreateClient(LauncherConfig config, string language)
        => new NevernessHoYoPlayClient(_httpClient, config, language);

    public Task<Version?> GetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return Task.FromResult<Version?>(null);
        }

        if (PlatformInstallRunner.ReadVersionMarker(installPath) is Version markerVer)
        {
            return Task.FromResult<Version?>(markerVer);
        }

        // Read NTELauncher/Config/Config.ini (UTF-16LE or UTF-8)
        string configIni = Path.Combine(installPath, "NTELauncher", "Config", "Config.ini");
        if (File.Exists(configIni))
        {
            try
            {
                string text = ReadIniWithEncodingDetection(configIni);
                var m = Regex.Match(text, @"^Version\s*=\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (m.Success && BasePlatformClient.TryParseLooseVersion(m.Groups[1].Value.Trim(), out var ver))
                {
                    return Task.FromResult(ver);
                }
            }
            catch { }
        }

        return Task.FromResult(BasePlatformClient.ReadExeFileVersionOrFallback(ResolveExeSync(installPath)));
    }

    public async Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        try
        {
            var info = await FetchVersionInfoCachedAsync(cancellationToken).ConfigureAwait(false);
            if (info is not null && BasePlatformClient.TryParseLooseVersion(info.Value.Version, out var latest))
            {
                return (latest, null);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Neverness GetLatestVersionAsync failed");
        }
        return (null, null);
    }

    public async Task<PlatformInstallPlan?> BuildInstallPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        if (gameId != PlatformIds.NevernessCN)
        {
            return null;
        }

        var info = await FetchVersionInfoAsync(DefaultVersionIniUrl, cancellationToken).ConfigureAwait(false);
        string xmlText = await _httpClient.GetStringAsync(info.FileListUrl, cancellationToken).ConfigureAwait(false);
        string zipBase = info.FileListUrl[..(info.FileListUrl.LastIndexOf('/') + 1)];

        var doc = XDocument.Parse(xmlText);
        var items = new List<PlatformDownloadItem>();

        foreach (var el in doc.Descendants("File"))
        {
            string? relPath = el.Attribute("Path")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(relPath))
            {
                continue;
            }
            string normalized = relPath.Replace('\\', '/').TrimStart('/');
            if (normalized.Contains("..", StringComparison.Ordinal))
            {
                continue;
            }
            long.TryParse(el.Attribute("Size")?.Value, out long size);
            string? checksum = el.Attribute("Checksum")?.Value?.Trim();
            string? zipChecksum = el.Attribute("ZipChecksum")?.Value?.Trim();

            string zipUrl = zipBase + string.Join("/", normalized.Split('/').Select(Uri.EscapeDataString)) + ".zip";
            string destRelPath = "NTELauncher/" + normalized;

            items.Add(new PlatformDownloadItem(
                destRelPath,
                zipUrl,
                [],
                size,
                checksum,
                IsArchive: false,
                IsSingleEntryZip: true,
                ZipMd5: zipChecksum));
        }

        if (items.Count == 0)
        {
            throw new InvalidDataException("异环官方启动器资源清单（AllFiles.xml）为空。");
        }

        return new PlatformInstallPlan(
            gameId,
            "异环（官方启动器侧资源）",
            info.Version,
            PlatformInstallMode.FileManifest,
            items);
    }

    public async Task<PlatformInstallPlan?> BuildPredownloadPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        var plan = await BuildInstallPlanAsync(gameId, localVersion, cancellationToken).ConfigureAwait(false);
        return plan is not null ? plan with { IsPredownload = true } : null;
    }

    public Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ResolveExeSync(installPath));
    }

    private static string? ResolveExeSync(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return null;
        }
        string direct = Path.Combine(installPath, ExeFileName);
        if (File.Exists(direct))
        {
            return direct;
        }
        foreach (var alt in AlternateExeRelPaths)
        {
            string candidate = Path.Combine(installPath, alt);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private async Task<(string Version, string FileListUrl)?> FetchVersionInfoCachedAsync(CancellationToken cancellationToken)
    {
        if (_cachedVersion is not null && DateTimeOffset.UtcNow - _cachedVersionAt < TimeSpan.FromMinutes(10))
        {
            return _cachedVersion;
        }
        var info = await FetchVersionInfoAsync(DefaultVersionIniUrl, cancellationToken).ConfigureAwait(false);
        _cachedVersion = info;
        _cachedVersionAt = DateTimeOffset.UtcNow;
        return info;
    }

    private async Task<(string Version, string FileListUrl)> FetchVersionInfoAsync(string versionIniUrl, CancellationToken cancellationToken)
    {
        string text = await _httpClient.GetStringAsync(versionIniUrl, cancellationToken).ConfigureAwait(false);
        var verMatch = Regex.Match(text, @"^Version\s*=\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        var urlMatch = Regex.Match(text, @"^FileListURL\s*=\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        string version = verMatch.Success ? verMatch.Groups[1].Value.Trim() : "1.0.0";
        string fileListUrl = urlMatch.Success ? urlMatch.Groups[1].Value.Trim() : "";
        if (string.IsNullOrWhiteSpace(fileListUrl))
        {
            throw new InvalidDataException("异环 Version.ini 缺少 FileListURL 字段。");
        }
        return (version, fileListUrl);
    }

    private static string ReadIniWithEncodingDetection(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        // Heuristic for BOM-less UTF-16LE (common in NTELauncher Config.ini)
        int zeroCount = 0;
        int sampleLen = Math.Min(bytes.Length, 200);
        for (int i = 1; i < sampleLen; i += 2)
        {
            if (bytes[i] == 0) zeroCount++;
        }
        if (sampleLen >= 20 && zeroCount > sampleLen / 4)
        {
            return Encoding.Unicode.GetString(bytes);
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private sealed class NevernessHoYoPlayClient : BasePlatformClient
    {
        private readonly HttpClient _http;

        public NevernessHoYoPlayClient(HttpClient http, LauncherConfig config, string language)
            : base(config, language)
        {
            _http = http;
        }

        public override Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<List<GameInfo>>(
            [
                new GameInfo
                {
                    Id = PlatformIds.NevernessCN.Id,
                    GameBiz = PlatformIds.NevernessCN.GameBiz,
                    DisplayStatus = GameInfoDisplayStatus.LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE,
                    GameServerConfigs = [],
                    Display = new GameInfoDisplay
                    {
                        Language = Language,
                        Name = "异环",
                        Title = "异环",
                        Subtitle = "异环",
                        Introduction = "异环",
                        Icon = CreateImage("ms-appx:///Assets/Image/card_neverness.jpg"),
                        Background = CreateImage("ms-appx:///Assets/Image/bg_neverness.jpg"),
                        Logo = CreateImage("ms-appx:///Assets/Image/logo_neverness.png"),
                        TopLeftLogo = CreateImage("ms-appx:///Assets/Image/logo_neverness.png"),
                        Thumbnail = CreateImage("ms-appx:///Assets/Image/card_neverness.jpg"),
                        Shortcut = CreateImage("ms-appx:///Assets/Image/card_neverness.jpg"),
                        WpfIcon = CreateImage("ms-appx:///Assets/Image/card_neverness.jpg"),
                    },
                }
            ]);
        }

        public override Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<List<GameBackgroundInfo>>(
            [
                new GameBackgroundInfo
                {
                    GameId = PlatformIds.NevernessCN,
                    Backgrounds =
                    [
                        new GameBackground
                        {
                            Id = "nevernessbgcn",
                            Type = GameBackground.BACKGROUND_TYPE_UNSPECIFIED,
                            Background = CreateImage("ms-appx:///Assets/Image/bg_neverness.jpg"),
                            Video = CreateImage(""),
                            Icon = CreateImage("ms-appx:///Assets/Image/card_neverness.jpg"),
                            Theme = CreateImage(""),
                        }
                    ],
                }
            ]);
        }

        public override async Task<GameContent> GetGameContentAsync(GameId gameId, CancellationToken cancellationToken = default)
        {
            var content = new GameContent
            {
                GameId = gameId,
                Language = Language,
                Banners = [],
                Posts = [],
                SocialMediaList = [],
            };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://yh.wanmei.com/news/index.html");
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    var matches = Regex.Matches(
                        html,
                        @"<a[^>]+href=[""']([^""']*?/news/[^""']+?\.html)[""'][^>]*>(.*?)</a>",
                        RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    int idx = 0;
                    foreach (Match m in matches)
                    {
                        if (content.Posts.Count >= 6) break;
                        string href = m.Groups[1].Value.Trim();
                        string inner = Regex.Replace(m.Groups[2].Value, "<.*?>", " ");
                        string title = WebUtility.HtmlDecode(Regex.Replace(inner, @"\s+", " ").Trim());
                        if (title.Length < 4 || !seen.Add(href)) continue;
                        string fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? href
                            : href.StartsWith("//")
                                ? "https:" + href
                                : "https://yh.wanmei.com" + (href.StartsWith('/') ? href : "/" + href);
                        content.Posts.Add(new GamePost
                        {
                            Id = $"yh_news_{idx++}",
                            Type = GamePostType.POST_TYPE_ANNOUNCE,
                            Title = title,
                            Link = fullUrl,
                            Date = "",
                        });
                    }
                }
            }
            catch { }

            content.Banners.Add(new GameBanner
            {
                Id = "yh_banner_0",
                Image = new GameImage
                {
                    Url = "ms-appx:///Assets/Image/bg_neverness.jpg",
                    Link = OfficialWebsiteUrl,
                    HoverUrl = "ms-appx:///Assets/Image/bg_neverness.jpg",
                },
            });

            if (content.Posts.Count == 0)
            {
                content.Posts.Add(new GamePost
                {
                    Id = "officialsite_neverness",
                    Type = GamePostType.POST_TYPE_INFO,
                    Title = "异环官方网站与最新公告",
                    Link = OfficialWebsiteUrl,
                    Date = "",
                });
            }

            return content;
        }

        public override Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        {
            if (gameIds is not null && !gameIds.Contains(PlatformIds.NevernessCN))
            {
                return Task.FromResult<List<GameConfig>>([]);
            }
            return Task.FromResult<List<GameConfig>>(
            [
                new GameConfig
                {
                    GameId = PlatformIds.NevernessCN,
                    ExeFileName = ExeFileName,
                    InstallationDir = InstallDirName,
                    GameScreenshotDir = ScreenshotRelDir,
                    DefaultDownloadMode = DownloadMode.DOWNLOAD_MODE_FILE,
                }
            ]);
        }
    }
}
