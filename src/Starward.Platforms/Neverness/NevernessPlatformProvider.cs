using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Platforms.Install;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Starward.Platforms.Neverness;

/// <summary>
/// Neverness to Everness (异环 / Hotta Studio / Perfect World) platform provider.
/// Implements full official PatcherSDK game-client download, update, MD5 verification/repair,
/// and pre-download via config.xml -> ResList.bin.zip (PatcherXML0 AES-128-CBC + Zlib) -> CDN /Res/{shard}/{md5}.{size}.
/// Protocol references: Tobiichi-Origuchi/nte_patcher (MIT) &amp; Sparkle0v0Hxl/HuaXiaoLing-Launcher (MIT).
/// </summary>
public sealed class NevernessPlatformProvider : IPlatformInstallableProvider
{
    private const string ClientResPrimaryBase = "https://yhcdn1.wmupd.com/clientRes/PC_160_FHD";
    private const string ClientResBackupBase = "https://yhcdn2.wmupd.com/clientRes/PC_160_FHD";
    private const string ClientVersionConfigPrimaryUrl = ClientResPrimaryBase + "/Version/Windows/config.xml";
    private const string ClientVersionConfigBackupUrl = ClientResBackupBase + "/Version/Windows/config.xml";
    private const string PatcherXmlMagic = "PatcherXML0";
    private const string PatcherAesKey = "1289@Patcher0000";
    private const string PatcherAesIv = "PatcherSDK000000";
    private const string DefaultVersionIniUrl = "https://yhcdn1.wmupd.com/hd/publish_ob/launcher/Version.ini";
    private const string OfficialWebsiteUrl = "https://yh.wanmei.com/";
    public const string ExeFileName = "HTGame.exe";
    private const string InstallDirName = "NevernessToEverness";
    private const string ScreenshotRelDir = "Client\\WindowsNoEditor\\HT\\Saved\\Screenshots";

    // Used for installation and process detection. The launcher is not a game process.
    private static readonly string[] PreferredExeRelPaths =
    [
        "Client\\WindowsNoEditor\\HT\\Binaries\\Win64\\HTGame.exe",
        "WindowsNoEditor\\HT\\Binaries\\Win64\\HTGame.exe",
        "HT\\Binaries\\Win64\\HTGame.exe",
        "HTGame.exe",
        "Client\\WindowsNoEditor\\HT\\Binaries\\Win64\\HT-Win64-Shipping.exe",
        "HT\\Binaries\\Win64\\HT-Win64-Shipping.exe",
        "Client\\Binaries\\Win64\\NTE-Win64-Shipping.exe",
        "NTE.exe",
    ];

    private readonly HttpClient _httpClient;
    private readonly ILogger<NevernessPlatformProvider> _logger;
    private (string Version, string FileListUrl)? _cachedVersion;
    private DateTimeOffset _cachedVersionAt;
    private (Version? Latest, Version? Predownload)? _cachedClientVersion;
    private DateTimeOffset _cachedClientVersionAt;

    public string ProviderId => "neverness";

    // The official CN host owns the login window and SDK connection for the
    // lifetime of HTGame. Starting HTGame alone only reaches the title screen.
    public static ProcessStartInfo CreateLoginHostStartInfo(string? installPath)
        => NevernessLaunchHelper.InspectAndBuildHostStartInfo(installPath).StartInfo;

    public IReadOnlyList<string> GetFallbackProcessNames(GameId gameId) => ["HTGame", "HT-Win64-Shipping", "NTE-Win64-Shipping"];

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
            "ms-appx:///Assets/Image/icon_neverness.png",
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

        // 1. Prefer real game client version from PatcherSDK/config.xml (<ResVersion>)
        string[] patcherConfigs =
        [
            Path.Combine(installPath, "NTELauncher", "UserData", "Patcher", "PatcherSDK", "config.xml"),
            Path.Combine(installPath, "NTELauncher", "UserData", "Patcher", "hd", "PatcherSDK", "config.xml"),
        ];
        foreach (string patcherXml in patcherConfigs)
        {
            if (File.Exists(patcherXml))
            {
                try
                {
                    var doc = XDocument.Load(patcherXml);
                    string? resVer = doc.Root?.Element("ResVersion")?.Value?.Trim();
                    if (BasePlatformClient.TryParseLooseVersion(resVer, out var parsed) && parsed is not null && parsed > new Version(0, 0))
                    {
                        return Task.FromResult<Version?>(parsed);
                    }
                }
                catch { }
            }
        }

        // 2. Fallback to Collapse/third-party local version metadata if present
        string collapseResList = Path.Combine(installPath, ".collapse-nte", "installed", "1289", "ResList.xml");
        if (File.Exists(collapseResList))
        {
            try
            {
                string text = ReadIniWithEncodingDetection(collapseResList);
                var m = Regex.Match(text, @"<ResList\b[^>]*\bversion=""([^""]+)""", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (m.Success && BasePlatformClient.TryParseLooseVersion(m.Groups[1].Value.Trim(), out var ver) && ver is not null && ver > new Version(0, 0))
                {
                    return Task.FromResult<Version?>(ver);
                }
            }
            catch { }
        }
        string collapseCfg = Path.Combine(installPath, ".collapse_nte_config");
        if (File.Exists(collapseCfg))
        {
            try
            {
                string text = ReadIniWithEncodingDetection(collapseCfg);
                var m = Regex.Match(text, @"^GameVersion\s*=\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (m.Success && BasePlatformClient.TryParseLooseVersion(m.Groups[1].Value.Trim(), out var ver) && ver is not null && ver > new Version(0, 0))
                {
                    return Task.FromResult<Version?>(ver);
                }
            }
            catch { }
        }

        // 3. Fallback to NTELauncher/Config/Config.ini (UTF-16LE or UTF-8)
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
        if (_cachedClientVersion is not null && DateTimeOffset.UtcNow - _cachedClientVersionAt < TimeSpan.FromMinutes(10))
        {
            return _cachedClientVersion.Value;
        }
        try
        {
            var clientVer = await FetchClientVersionAsync(cancellationToken).ConfigureAwait(false);
            if (clientVer.Latest is not null)
            {
                _cachedClientVersion = clientVer;
                _cachedClientVersionAt = DateTimeOffset.UtcNow;
                return clientVer;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Neverness client config.xml version check failed, falling back to launcher Version.ini");
        }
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

    private async Task<(Version? Latest, Version? Predownload)> FetchClientVersionAsync(CancellationToken cancellationToken)
    {
        foreach (string url in new[] { ClientVersionConfigPrimaryUrl, ClientVersionConfigBackupUrl })
        {
            try
            {
                string xmlText = await PlatformHttpHelper.GetStringWithRetryAsync(_httpClient, url, cancellationToken).ConfigureAwait(false);
                var doc = XDocument.Parse(xmlText);
                string? resVerStr = doc.Root?.Element("ResVersion")?.Value?.Trim();
                string? preVerStr = doc.Root?.Element("UpdateResVersion")?.Value?.Trim();
                if (BasePlatformClient.TryParseLooseVersion(resVerStr, out var latest) && latest is not null && latest > new Version(0, 0))
                {
                    Version? pre = null;
                    if (BasePlatformClient.TryParseLooseVersion(preVerStr, out var preParsed) && preParsed is not null && preParsed > latest)
                    {
                        pre = preParsed;
                    }
                    return (latest, pre);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }
        return (null, null);
    }

    public async Task<PlatformInstallPlan?> BuildInstallPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        if (gameId != PlatformIds.NevernessCN)
        {
            return null;
        }
        return await BuildClientPlanAsync(gameId, isPredownload: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlatformInstallPlan?> BuildPredownloadPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        if (gameId != PlatformIds.NevernessCN)
        {
            return null;
        }
        return await BuildClientPlanAsync(gameId, isPredownload: true, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyDictionary<string, (long Size, string? Md5)>? TryReadLocalManifest(GameId gameId, string installPath)
    {
        if (gameId != PlatformIds.NevernessCN || string.IsNullOrWhiteSpace(installPath))
        {
            return null;
        }
        string[] candidates =
        [
            Path.Combine(installPath, "NTELauncher", "UserData", "Patcher", "PatcherSDK", "ResList.xml"),
            Path.Combine(installPath, "NTELauncher", "UserData", "Patcher", "hd", "PatcherSDK", "ResList.xml"),
        ];
        foreach (string path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                byte[] xmlBytes = DecodePatcherXml0(File.ReadAllBytes(path));
                var doc = XDocument.Parse(Encoding.UTF8.GetString(xmlBytes));
                var map = new Dictionary<string, (long Size, string? Md5)>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in ReadManifestItems(doc))
                {
                    map[item.RelativePath] = (item.Size, item.Md5);
                }
                if (map.Count > 0)
                {
                    return map;
                }
            }
            catch
            {
            }
        }
        return null;
    }

    // Res is a standalone object. Pak/Entry is a raw slice of the parent object;
    // "start" includes the record header, "offset" points to the file itself.
    private static IEnumerable<PlatformDownloadItem> ReadManifestItems(XDocument doc)
    {
        static string Hash(XElement element)
        {
            string? hash = ((string?)element.Attribute("md5"))?.Trim().ToLowerInvariant();
            return hash is { Length: 32 } && hash.All(Uri.IsHexDigit)
                ? hash : throw new InvalidDataException("异环资源清单 MD5 无效。");
        }

        static long Number(XElement element, string key) =>
            long.TryParse((string?)element.Attribute(key), out long value) && value >= 0
                ? value : throw new InvalidDataException($"异环资源清单 {key} 无效。");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in doc.Descendants().Where(e => e.Name == "Res" || e.Name == "Entry"))
        {
            bool packed = el.Name == "Entry";
            var source = packed ? el.Parent! : el;
            string path = ((string?)el.Attribute(packed ? "name" : "filename") ?? "").Trim().Replace('\\', '/');
            if (path.Contains(':') || path.Split('/').Any(p => p is "" or "." or "..") || !seen.Add(path))
                throw new InvalidDataException($"异环资源路径无效或重复：{path}");

            string hash = Hash(source);
            long length = Number(source, "filesize");
            long size = packed ? Number(el, "size") : length;
            long offset = packed ? Number(el, "offset") : 0;
            if (packed && (source.Name != "Pak" || size == 0 || offset > length - size))
                throw new InvalidDataException($"异环包内文件范围无效：{path}");

            string suffix = $"/Res/{hash[0]}/{hash}.{length}";
            yield return new PlatformDownloadItem(path, ClientResPrimaryBase + suffix,
                [ClientResBackupBase + suffix], size, packed ? Hash(el) : hash)
            {
                SourceRange = packed ? (offset, length) : null
            };
        }
    }

    private async Task<PlatformInstallPlan?> BuildClientPlanAsync(GameId gameId, bool isPredownload, CancellationToken cancellationToken)
    {
        var cfg = await FetchClientConfigXmlAsync(cancellationToken).ConfigureAwait(false);
        string? targetVersion = isPredownload ? cfg.PredownloadVersion : cfg.ResVersion;
        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return null;
        }

        byte[] zipBytes = await DownloadBytesWithFailoverAsync(
            $"{ClientResPrimaryBase}/Version/Windows/version/{targetVersion}/ResList.bin.zip",
            $"{ClientResBackupBase}/Version/Windows/version/{targetVersion}/ResList.bin.zip",
            cancellationToken).ConfigureAwait(false);

        byte[] binBytes;
        using (var msZip = new MemoryStream(zipBytes))
        using (var archive = new ZipArchive(msZip, ZipArchiveMode.Read))
        {
            var entry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                ?? archive.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Name))
                ?? throw new InvalidDataException("异环 ResList.bin.zip 压缩包为空。");
            using var es = entry.Open();
            using var msBin = new MemoryStream();
            await es.CopyToAsync(msBin, cancellationToken).ConfigureAwait(false);
            binBytes = msBin.ToArray();
        }

        byte[] xmlBytes = DecodePatcherXml0(binBytes);
        if (!isPredownload && !string.IsNullOrWhiteSpace(cfg.ListHash))
        {
            string actualMd5 = Convert.ToHexStringLower(MD5.HashData(xmlBytes));
            if (!string.Equals(actualMd5, cfg.ListHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"异环 ResList.xml 校验失败：期望 {cfg.ListHash}，实际 {actualMd5}");
            }
        }

        var doc = XDocument.Parse(Encoding.UTF8.GetString(xmlBytes));
        var items = ReadManifestItems(doc).ToList();

        if (items.Count == 0)
        {
            throw new InvalidDataException("异环官方客户端资源清单（ResList.xml）为空。");
        }

        return new PlatformInstallPlan(
            gameId,
            "异环",
            targetVersion,
            PlatformInstallMode.FileManifest,
            items,
            IsPredownload: isPredownload);
    }

    private async Task<(string ResVersion, string? PredownloadVersion, string? ListHash)> FetchClientConfigXmlAsync(CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (string url in new[] { ClientVersionConfigPrimaryUrl, ClientVersionConfigBackupUrl })
        {
            try
            {
                string xmlText = await PlatformHttpHelper.GetStringWithRetryAsync(_httpClient, url, cancellationToken).ConfigureAwait(false);
                var doc = XDocument.Parse(xmlText);
                string? resVer = doc.Root?.Element("ResVersion")?.Value?.Trim();
                string? preVer = doc.Root?.Element("UpdateResVersion")?.Value?.Trim();
                string? listHash = doc.Root?.Element("Extra")?.Element("listHash")?.Value?.Trim();
                if (BasePlatformClient.TryParseLooseVersion(resVer, out var latest) && latest is not null && latest > new Version(0, 0))
                {
                    string? validPre = null;
                    if (BasePlatformClient.TryParseLooseVersion(preVer, out var preParsed) && preParsed is not null && preParsed > latest)
                    {
                        validPre = preVer;
                    }
                    return (resVer!, validPre, listHash);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }
        throw new IOException("无法获取异环官方客户端版本配置（config.xml）。", lastError);
    }

    private async Task<byte[]> DownloadBytesWithFailoverAsync(string primaryUrl, string backupUrl, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (string url in new[] { primaryUrl, backupUrl })
        {
            try
            {
                return await PlatformHttpHelper.GetByteArrayWithRetryAsync(_httpClient, url, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }
        throw new IOException($"无法下载异环资源清单：{primaryUrl}", lastError);
    }

    private static byte[] DecodePatcherXml0(byte[] data)
    {
        if (data.Length <= 16 || !Encoding.ASCII.GetString(data, 0, PatcherXmlMagic.Length).Equals(PatcherXmlMagic, StringComparison.Ordinal))
        {
            return data;
        }
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = Encoding.ASCII.GetBytes(PatcherAesKey);
        aes.IV = Encoding.ASCII.GetBytes(PatcherAesIv);
        using var decryptor = aes.CreateDecryptor();
        byte[] compressed = decryptor.TransformFinalBlock(data, 16, data.Length - 16);
        using var msIn = new MemoryStream(compressed);
        using var zlib = new ZLibStream(msIn, CompressionMode.Decompress);
        using var msOut = new MemoryStream();
        zlib.CopyTo(msOut);
        return msOut.ToArray();
    }

    public Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ResolveExeSync(installPath));
    }

    internal static string? ResolveExeSync(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return null;
        }
        foreach (var rel in PreferredExeRelPaths)
        {
            string candidate = Path.Combine(installPath, rel);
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

    internal static string ReadIniWithEncodingDetection(string path)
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
                        Icon = CreateImage("ms-appx:///Assets/Image/icon_neverness.png"),
                        Background = CreateImage("ms-appx:///Assets/Image/bg_neverness.jpg"),
                        Logo = CreateImage("ms-appx:///Assets/Image/logo_neverness.png"),
                        TopLeftLogo = CreateImage("ms-appx:///Assets/Image/logo_neverness.png"),
                        Thumbnail = CreateImage("ms-appx:///Assets/Image/card_neverness.jpg"),
                        Shortcut = CreateImage("ms-appx:///Assets/Image/icon_neverness.png"),
                        WpfIcon = CreateImage("ms-appx:///Assets/Image/icon_neverness.png"),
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
                            Icon = CreateImage("ms-appx:///Assets/Image/icon_neverness.png"),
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
