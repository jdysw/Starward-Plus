using Starward.Core;
using Starward.Core.HoYoPlay;
using System.Net;
using System.Text.RegularExpressions;

namespace Starward.Platforms.Publishers;

public sealed record PublisherGameDescriptor(
    GameId GameId,
    string LauncherId,
    string LauncherName,
    ServerRegion Region,
    string DisplayName,
    string Subtitle,
    string ExeFileName,
    string[] AlternateExeRelPaths,
    string InstallDirName,
    string ScreenshotRelDir,
    string IconUrl,
    string SmallIconUrl,
    string FallbackBackgroundUrl,
    string OfficialWebsiteUrl,
    PlatformCapabilities Capabilities);

/// <summary>
/// Clean descriptor-driven provider for publishers whose official download/update protocols
/// are staged in Phase 2 (Manjuu: Azur Promilia, Perfect World: Neverness to Everness, Silver Palace),
/// while immediately providing full Stage 1 launcher integration (locate, launch, playtime, screenshots).
/// </summary>
public sealed class DescriptorPlatformProvider : IGamePlatformProvider
{
    private readonly PublisherGameDescriptor _descriptor;

    public string ProviderId => _descriptor.LauncherId;

    public PlatformCapabilities Capabilities => _descriptor.Capabilities;

    public IReadOnlyList<PlatformLauncherDescriptor> Launchers { get; }

    public DescriptorPlatformProvider(PublisherGameDescriptor descriptor)
    {
        _descriptor = descriptor;
        Launchers =
        [
            new PlatformLauncherDescriptor(
                descriptor.LauncherId,
                descriptor.LauncherName,
                descriptor.Region,
                descriptor.IconUrl,
                descriptor.SmallIconUrl,
                descriptor.Capabilities,
                EnabledByDefault: true),
        ];
    }

    public bool HandlesLauncher(string? launcherId) =>
        string.Equals(launcherId, _descriptor.LauncherId, StringComparison.OrdinalIgnoreCase);

    public bool HandlesGame(GameId gameId) => _descriptor.GameId == gameId;

    public IHoYoPlayClient CreateClient(LauncherConfig config, string language)
        => new DescriptorHoYoPlayClient(_descriptor, config, language);

    public Task<Version?> GetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        if (Install.PlatformInstallRunner.ReadVersionMarker(installPath) is Version markerVer)
        {
            return Task.FromResult<Version?>(markerVer);
        }
        // Silver Palace native version file (MIT reference: NagiYume/Starward)
        if (gameId == PlatformIds.SilverPalaceCN && !string.IsNullOrWhiteSpace(installPath))
        {
            string spVer = Path.Combine(installPath, "SilverPalace", "Content", "Paks", "version.txt");
            if (File.Exists(spVer))
            {
                try
                {
                    string raw = File.ReadAllText(spVer).Trim();
                    if (raw.StartsWith("version:", StringComparison.OrdinalIgnoreCase)) raw = raw["version:".Length..];
                    if (BasePlatformClient.TryParseLooseVersion(raw, out var parsed)) return Task.FromResult(parsed);
                }
                catch { }
            }
        }
        var exe = ResolveExeSync(installPath);
        return Task.FromResult(BasePlatformClient.ReadExeFileVersionOrFallback(exe));
    }

    public Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
        => Task.FromResult<(Version?, Version?)>((null, null));

    public Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
        => Task.FromResult(ResolveExeSync(installPath));

    private string? ResolveExeSync(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return null;
        }
        string direct = Path.Combine(installPath, _descriptor.ExeFileName);
        if (File.Exists(direct))
        {
            return direct;
        }
        foreach (var alt in _descriptor.AlternateExeRelPaths)
        {
            string candidate = Path.Combine(installPath, alt);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private sealed class DescriptorHoYoPlayClient : BasePlatformClient
    {
        private readonly PublisherGameDescriptor _descriptor;

        public DescriptorHoYoPlayClient(PublisherGameDescriptor descriptor, LauncherConfig config, string language)
            : base(config, language)
        {
            _descriptor = descriptor;
        }

        public override Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<List<GameInfo>>(
            [
                new GameInfo
                {
                    Id = _descriptor.GameId.Id,
                    GameBiz = _descriptor.GameId.GameBiz,
                    DisplayStatus = GameInfoDisplayStatus.LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE,
                    GameServerConfigs = [],
                    Display = new GameInfoDisplay
                    {
                        Language = Language,
                        Name = _descriptor.DisplayName,
                        Title = _descriptor.DisplayName,
                        Subtitle = _descriptor.Subtitle,
                        Introduction = _descriptor.Subtitle,
                        Icon = CreateImage(_descriptor.IconUrl),
                        Background = CreateImage(_descriptor.FallbackBackgroundUrl),
                        Logo = CreateImage(_descriptor.GameId == PlatformIds.NevernessCN ? "ms-appx:///Assets/Image/logo_neverness.png" : _descriptor.GameId == PlatformIds.SilverPalaceCN ? "ms-appx:///Assets/Image/logo_silver_palace.png" : ""),
                        TopLeftLogo = CreateImage(_descriptor.GameId == PlatformIds.NevernessCN ? "ms-appx:///Assets/Image/logo_neverness.png" : _descriptor.GameId == PlatformIds.SilverPalaceCN ? "ms-appx:///Assets/Image/logo_silver_palace.png" : ""),
                        Thumbnail = CreateImage(_descriptor.GameId == PlatformIds.NevernessCN ? "ms-appx:///Assets/Image/card_neverness.jpg" : _descriptor.GameId == PlatformIds.SilverPalaceCN ? "ms-appx:///Assets/Image/card_silver_palace.jpg" : _descriptor.FallbackBackgroundUrl),
                        Shortcut = CreateImage(_descriptor.IconUrl),
                        WpfIcon = CreateImage(_descriptor.IconUrl),
                    },
                }
            ]);
        }

        public override Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(_descriptor.FallbackBackgroundUrl))
            {
                return Task.FromResult<List<GameBackgroundInfo>>([]);
            }
            return Task.FromResult<List<GameBackgroundInfo>>(
            [
                new GameBackgroundInfo
                {
                    GameId = _descriptor.GameId,
                    Backgrounds =
                    [
                        new GameBackground
                        {
                            Id = $"descbg{_descriptor.GameId.Id.Replace("_", "")}",
                            Type = GameBackground.BACKGROUND_TYPE_UNSPECIFIED,
                            Background = CreateImage(_descriptor.FallbackBackgroundUrl),
                            Video = CreateImage(""),
                            Icon = CreateImage(_descriptor.IconUrl),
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

            // Neverness to Everness official website news fallback (MIT reference: HuaXiaoLing-Launcher)
            if (gameId == PlatformIds.NevernessCN)
            {
                content.Banners.Add(new GameBanner
                {
                    Id = "ntebanner1",
                    Image = new GameImage { Url = "https://yh.wanmei.com/images/cover261105/box3Slide2.jpg", Link = "https://yh.wanmei.com/" },
                });
                content.Banners.Add(new GameBanner
                {
                    Id = "ntebanner2",
                    Image = new GameImage { Url = "https://yh.wanmei.com/images/cover261105/box3Slide3.jpg", Link = "https://yh.wanmei.com/" },
                });
                try
                {
                    using var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
                    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                    string html = await http.GetStringAsync("https://yh.wanmei.com/news/gamebroad/index.html", cancellationToken).ConfigureAwait(false);
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    int idx = 0;
                    foreach (Match m in Regex.Matches(html, @"<a\b([^>]*)>([\s\S]*?)</a>", RegexOptions.IgnoreCase))
                    {
                        var hrefMatch = Regex.Match(m.Groups[1].Value, @"\bhref=""([^""]+)""", RegexOptions.IgnoreCase);
                        string href = hrefMatch.Success ? hrefMatch.Groups[1].Value : "";
                        if (!Regex.IsMatch(href, @"^/news/gamebroad/\d+/\d+\.html$")) continue;
                        var titleMatch = Regex.Match(m.Groups[2].Value, @"<h2[^>]*class=""[^""]*title[^""]*""[^>]*>([\s\S]*?)</h2>", RegexOptions.IgnoreCase);
                        if (!titleMatch.Success) continue;
                        string link = $"https://yh.wanmei.com{href}";
                        if (!seen.Add(link)) continue;
                        string title = WebUtility.HtmlDecode(Regex.Replace(titleMatch.Groups[1].Value, "<[^>]+>", "")).Trim();
                        var dateMatch = Regex.Match(m.Groups[2].Value, @"<p[^>]*class=""[^""]*date[^""]*""[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase);
                        string date = dateMatch.Success ? WebUtility.HtmlDecode(Regex.Replace(dateMatch.Groups[1].Value, "<[^>]+>", "")).Trim() : "";
                        content.Posts.Add(new GamePost
                        {
                            Id = $"ntepost{idx++}",
                            Type = GamePostType.POST_TYPE_ANNOUNCE,
                            Title = title,
                            Link = link,
                            Date = date,
                        });
                        if (content.Posts.Count >= 6) break;
                    }
                }
                catch { }
            }
            else if (gameId == PlatformIds.SilverPalaceCN && !string.IsNullOrWhiteSpace(_descriptor.FallbackBackgroundUrl))
            {
                content.Banners.Add(new GameBanner
                {
                    Id = "spbanner1",
                    Image = new GameImage { Url = _descriptor.FallbackBackgroundUrl, Link = _descriptor.OfficialWebsiteUrl },
                });
            }

            if (content.Posts.Count == 0 && !string.IsNullOrWhiteSpace(_descriptor.OfficialWebsiteUrl))
            {
                content.Posts.Add(new GamePost
                {
                    Id = $"officialsite{_descriptor.GameId.Id.Replace("_", "")}",
                    Type = GamePostType.POST_TYPE_INFO,
                    Title = $"访问《{_descriptor.DisplayName}》官方网站查看最新动态",
                    Link = _descriptor.OfficialWebsiteUrl,
                    Date = "",
                });
            }

            return content;
        }

        public override Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        {
            if (gameIds is not null && !gameIds.Contains(_descriptor.GameId))
            {
                return Task.FromResult<List<GameConfig>>([]);
            }
            return Task.FromResult<List<GameConfig>>(
            [
                new GameConfig
                {
                    GameId = _descriptor.GameId,
                    ExeFileName = _descriptor.ExeFileName,
                    InstallationDir = _descriptor.InstallDirName,
                    GameScreenshotDir = _descriptor.ScreenshotRelDir,
                    DefaultDownloadMode = DownloadMode.DOWNLOAD_MODE_FILE,
                }
            ]);
        }
    }

    public static DescriptorPlatformProvider CreateManjuu() => new(new PublisherGameDescriptor(
        PlatformIds.AzurPromiliaCN,
        PlatformIds.LauncherManjuuCN,
        "蛮啾网络 (国服)",
        ServerRegion.miHoYo,
        "蓝色星原：旅谣",
        "Azur Promilia",
        "AzurPromilia.exe",
        [],
        "AzurPromilia_Game",
        "ScreenShot",
        "ms-appx:///Assets/Image/card_neverness.jpg",
        "ms-appx:///Assets/Image/Transparent.png",
        "",
        "https://azurpromilia.manjuu.com/",
        PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.InstallAndUpdate));

    public static DescriptorPlatformProvider CreateNeverness() => new(new PublisherGameDescriptor(
        PlatformIds.NevernessCN,
        PlatformIds.LauncherNevernessCN,
        "异环",
        ServerRegion.miHoYo,
        "异环",
        "异环",
        "NTELauncher.exe",
        ["HT\\Binaries\\Win64\\HT-Win64-Shipping.exe", "NTE.exe", "Client\\Binaries\\Win64\\NTE-Win64-Shipping.exe"],
        "NevernessToEverness",
        "Saved\\Screenshots",
        "ms-appx:///Assets/Image/card_neverness.jpg",
        "ms-appx:///Assets/Image/Transparent.png",
        "ms-appx:///Assets/Image/bg_neverness.jpg",
        "https://yh.wanmei.com/",
        PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.InstallAndUpdate));

    public static DescriptorPlatformProvider CreateSilverPalace() => new(new PublisherGameDescriptor(
        PlatformIds.SilverPalaceCN,
        PlatformIds.LauncherSilverPalaceCN,
        "白银之城",
        ServerRegion.miHoYo,
        "白银之城",
        "白银之城",
        "SilverPalaceClient.exe",
        ["SilverPalace\\Binaries\\Win64\\SilverPalaceClient-Win64-Shipping.exe", "SilverPalace.exe"],
        "Silver Palace",
        "SilverPalace\\Saved\\Screenshots",
        "ms-appx:///Assets/Image/icon_silver_palace.png",
        "ms-appx:///Assets/Image/Transparent.png",
        "ms-appx:///Assets/Image/bg_silver_palace.jpg",
        "https://silverpalace.cn/",
        PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.InstallAndUpdate));
}
