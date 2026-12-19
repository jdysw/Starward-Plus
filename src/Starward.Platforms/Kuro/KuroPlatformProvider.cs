using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Platforms.Install;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;

namespace Starward.Platforms.Kuro;

public sealed record KuroResourcePackInfo(
    string Tier,
    string DisplayName,
    string Description,
    string Version,
    long RemoteBytes,
    bool IsAvailableRemotely,
    bool IsInstalledLocally,
    long LocalBytes,
    string LocalRelativePath);

public sealed record KuroGameProfile(
    GameId GameId,
    string LauncherId,
    string DisplayName,
    string Subtitle,
    string ExeFileName,
    string FallbackShippingExeRelPath,
    string InstallDirName,
    string ScreenshotRelDir,
    string PrimaryHost,
    string GameCode,
    string AppIdKey,
    string NewApiAppIdKey,
    string ServerCode,
    string FallbackIconUrl)
{
    public string LegacyIndexUrl => $"{PrimaryHost}/pcstarter/prod/game/{GameCode}/{AppIdKey}/index.json";
    public string NewIndexUrl => $"{PrimaryHost}/launcher/game/{NewApiAppIdKey}/{GameCode}/{ServerCode}/index.json";
    public string InfoUrl => $"{PrimaryHost}/launcher/app/{NewApiAppIdKey}/{GameCode}/{ServerCode}/information/zh-Hans.json";
    public string BackgroundUrl(string hash) => $"{PrimaryHost}/launcher/game/{NewApiAppIdKey}/{GameCode}/{ServerCode}/background/{hash}/zh-Hans.json";
}

/// <summary>
/// Kuro Games platform provider (Wuthering Waves CN & Global).
/// Implements official index.json version detection, official backgrounds & notices,
/// and full FileManifest install/update/repair plan with CDN failover.
/// </summary>
public sealed class KuroPlatformProvider : IPlatformInstallableProvider
{
    private const string ChinaHost = "https://prod-cn-alicdn-gamestarter.kurogame.com";
    private const string GlobalHost = "https://prod-alicdn-gamestarter.kurogame.com";
    private const string BackupHost = "https://prod-volcdn-gamestarter.kurogame.net";

    private static readonly string[] QualityTierOrder = ["uhd", "hd", "sd"];

    public static readonly IReadOnlyList<string> ProtectedQualityTierPrefixes = ["Client/Content/UHD/", "Client/Content/HD/", "Client/Content/SD/"];

    private readonly HttpClient _httpClient;
    private readonly ILogger<KuroPlatformProvider> _logger;
    private readonly ConcurrentDictionary<string, string> _preferredTiers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _useDx11 = new(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyList<KuroGameProfile> Profiles =
    [
        new KuroGameProfile(
            PlatformIds.WuwaCN,
            PlatformIds.LauncherKuroCN,
            "鸣潮",
            "鸣潮",
            "Wuthering Waves.exe",
            "Client\\Binaries\\Win64\\Client-Win64-Shipping.exe",
            "Wuthering Waves Game",
            "Client\\Saved\\ScreenShot",
            ChinaHost,
            "G152",
            "10003_Y8xXrXk65DqFHEDgApn3cpK5lfczpFx5",
            "10003_oLNgHF1CESo51DGHN2odtp40e3oI1HfZ",
            "official",
            "ms-appx:///Assets/Image/icon_wuwa.png"),
        new KuroGameProfile(
            PlatformIds.WuwaGlobal,
            PlatformIds.LauncherKuroGlobal,
            "鸣潮",
            "鸣潮",
            "Wuthering Waves.exe",
            "Client\\Binaries\\Win64\\Client-Win64-Shipping.exe",
            "Wuthering Waves Game",
            "Client\\Saved\\ScreenShot",
            GlobalHost,
            "G153",
            "50004_obOHXFrFanqsaIEOmuKroCcbZkQRBC7c",
            "50004_P7xcUZnEr1AXIGON25E6KjpOgTlVrg6e",
            "official",
            "ms-appx:///Assets/Image/icon_wuwa.png"),
    ];

    public string ProviderId => "kuro";

    public IReadOnlyList<string> GetFallbackProcessNames(GameId gameId) => ["Client-Win64-Shipping"];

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
            PlatformIds.LauncherKuroCN,
            "库洛游戏 (国服)",
            ServerRegion.miHoYo,
            "ms-appx:///Assets/Image/icon_hyperion.png",
            "ms-appx:///Assets/Image/gameicon_hyperion.png",
            PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.OfficialBackground | PlatformCapabilities.OfficialNotices | PlatformCapabilities.InstallAndUpdate | PlatformCapabilities.GachaLog,
            EnabledByDefault: true),
        new PlatformLauncherDescriptor(
            PlatformIds.LauncherKuroGlobal,
            "Kuro Games (国际服)",
            ServerRegion.HoYoverse,
            "ms-appx:///Assets/Image/icon_hoyolab.png",
            "ms-appx:///Assets/Image/gameicon_hoyolab.png",
            PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.OfficialBackground | PlatformCapabilities.OfficialNotices | PlatformCapabilities.InstallAndUpdate | PlatformCapabilities.GachaLog,
            EnabledByDefault: false),
    ];

    public KuroPlatformProvider(HttpClient httpClient, ILogger<KuroPlatformProvider> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public bool HandlesLauncher(string? launcherId) =>
        string.Equals(launcherId, PlatformIds.LauncherKuroCN, StringComparison.OrdinalIgnoreCase)
        || string.Equals(launcherId, PlatformIds.LauncherKuroGlobal, StringComparison.OrdinalIgnoreCase);

    public bool HandlesGame(GameId gameId) => Profiles.Any(p => p.GameId == gameId);

    public IHoYoPlayClient CreateClient(LauncherConfig config, string language)
        => new KuroHoYoPlayClient(this, config, language);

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

        string cfgPath = Path.Combine(installPath, "launcherDownloadConfig.json");
        if (File.Exists(cfgPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                if (doc.RootElement.TryGetProperty("version", out var v)
                    && BasePlatformClient.TryParseLooseVersion(v.GetString(), out var parsed))
                {
                    return Task.FromResult(parsed);
                }
            }
            catch { }
        }

        var exe = ResolveExeSync(profile, installPath);
        return Task.FromResult(BasePlatformClient.ReadExeFileVersionOrFallback(exe));
    }

    public async Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null)
        {
            return (null, null);
        }
        try
        {
            using var doc = await FetchJsonWithGzipAsync(profile.NewIndexUrl, profile.LegacyIndexUrl, cancellationToken).ConfigureAwait(false);
            if (doc is null) return (null, null);

            Version? latest = null;
            Version? predownload = null;
            if (doc.RootElement.TryGetProperty("resourcePacks", out var packs)
                && packs.TryGetProperty("uhd", out var uhd)
                && uhd.TryGetProperty("version", out var uhdVer))
            {
                BasePlatformClient.TryParseLooseVersion(uhdVer.GetString(), out latest);
            }
            if (latest is null && doc.RootElement.TryGetProperty("default", out var def)
                && def.TryGetProperty("version", out var verEl))
            {
                BasePlatformClient.TryParseLooseVersion(verEl.GetString(), out latest);
            }
            bool predownloadDisabled = doc.RootElement.TryGetProperty("predownloadSwitch", out var swEl)
                && swEl.ValueKind == JsonValueKind.Number && swEl.TryGetInt32(out int swVal) && swVal == 0;
            if (!predownloadDisabled
                && doc.RootElement.TryGetProperty("predownload", out var pre)
                && pre.ValueKind == JsonValueKind.Object
                && pre.TryGetProperty("version", out var preVerEl))
            {
                BasePlatformClient.TryParseLooseVersion(preVerEl.GetString(), out predownload);
            }
            return (latest, predownload);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Kuro GetLatestVersionAsync failed for {GameId}", gameId.Id);
            return (null, null);
        }
    }

    public static string NormalizeQualityTier(string? tier)
    {
        return tier?.Trim().ToLowerInvariant() switch
        {
            "uhd" => "uhd",
            "sd" => "sd",
            _ => "hd",
        };
    }

    public static string GetTierDisplayName(string? tier) => NormalizeQualityTier(tier) switch
    {
        "uhd" => "超清 (UHD)",
        "sd" => "标清 (SD)",
        _ => "高清 (HD)",
    };

    public static string GetTierDescription(string? tier) => NormalizeQualityTier(tier) switch
    {
        "uhd" => "最高画质纹理资源，适合高分辨率/高配设备",
        "sd" => "轻量标清画质资源，占用磁盘空间最小",
        _ => "标准高清画质资源，画质与体积均衡",
    };

    public static string GetTierRelativeDir(string tier)
        => Path.Combine("Client", "Content", NormalizeQualityTier(tier).ToUpperInvariant());

    public string GetPreferredQualityTier(GameId gameId)
    {
        if (_preferredTiers.TryGetValue(gameId.Id, out string? saved))
        {
            return NormalizeQualityTier(saved);
        }
        return "hd";
    }

    public void SetPreferredQualityTier(GameId gameId, string? tier)
    {
        _preferredTiers[gameId.Id] = NormalizeQualityTier(tier);
    }

    public bool GetUseDx11(GameId gameId) => _useDx11.TryGetValue(gameId.Id, out bool enabled) && enabled;

    public void SetUseDx11(GameId gameId, bool enabled) => _useDx11[gameId.Id] = enabled;

    public static (long LogBytes, long ShaderCacheBytes) GetCacheAndLogStats(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            return (0, 0);
        }
        long logs = GetDirectorySizeBytes(Path.Combine(installPath, "Client", "Saved", "Logs"))
            + GetDirectorySizeBytes(Path.Combine(installPath, "Client", "Saved", "Crashes"));
        long shaders = GetDirectorySizeBytes(Path.Combine(installPath, "Client", "Saved", "PSO"))
            + GetDirectorySizeBytes(Path.Combine(installPath, "Client", "Saved", "ShaderCache"))
            + GetDirectorySizeBytes(Path.Combine(installPath, "Client", "Saved", "D3DShaderCache"));
        return (logs, shaders);
    }

    public static long ClearCacheAndLogs(string installPath, bool clearLogs = true, bool clearShaderCache = true)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            return 0;
        }
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installPath)) + Path.DirectorySeparatorChar;
        var targets = new List<string>();
        if (clearLogs)
        {
            targets.Add(Path.Combine(installPath, "Client", "Saved", "Logs"));
            targets.Add(Path.Combine(installPath, "Client", "Saved", "Crashes"));
        }
        if (clearShaderCache)
        {
            targets.Add(Path.Combine(installPath, "Client", "Saved", "PSO"));
            targets.Add(Path.Combine(installPath, "Client", "Saved", "ShaderCache"));
            targets.Add(Path.Combine(installPath, "Client", "Saved", "D3DShaderCache"));
        }
        long freed = 0;
        foreach (string dir in targets)
        {
            string full = Path.GetFullPath(dir);
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(full))
            {
                continue;
            }
            foreach (string file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            {
                try
                {
                    long len = new FileInfo(file).Length;
                    File.Delete(file);
                    freed += len;
                }
                catch { }
            }
        }
        return freed;
    }

    public static (string ChannelName, bool IsBilibili) DetectLocalChannel(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            return ("未知", false);
        }
        try
        {
            string[] biliMarkers =
            [
                Path.Combine(installPath, "Client", "Binaries", "Win64", "ThirdParty", "KrPcSdk_Mainland", "KRSDKRes", "Bilibili"),
                Path.Combine(installPath, "Client", "Binaries", "Win64", "PCGameSDK.dll"),
            ];
            foreach (string m in biliMarkers)
            {
                if (Directory.Exists(m) || File.Exists(m))
                {
                    return ("Bilibili 渠道服", true);
                }
            }
            string sdkCfg = Path.Combine(installPath, "Client", "Binaries", "Win64", "ThirdParty", "KrPcSdk_Mainland", "KRSDKRes", "KRSDKConfig.json");
            if (File.Exists(sdkCfg))
            {
                string txt = File.ReadAllText(sdkCfg);
                if (txt.Contains("bilibili", StringComparison.OrdinalIgnoreCase) || txt.Contains("\"channel_id\": \"205\"", StringComparison.OrdinalIgnoreCase))
                {
                    return ("Bilibili 渠道服", true);
                }
            }
        }
        catch { }
        return ("官服", false);
    }

    public static IReadOnlyList<string> GetLocalInstalledTiers(string? installPath)
    {
        var installed = new List<string>();
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            return installed;
        }
        foreach (string tier in QualityTierOrder)
        {
            string dir = Path.Combine(installPath, GetTierRelativeDir(tier));
            if (Directory.Exists(dir))
            {
                try
                {
                    if (Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any())
                    {
                        installed.Add(tier);
                    }
                }
                catch { }
            }
        }
        return installed;
    }

    public string ResolveEffectiveLaunchTier(GameId gameId, string? installPath)
    {
        string preferred = GetPreferredQualityTier(gameId);
        var installed = GetLocalInstalledTiers(installPath);
        if (installed.Count == 0 || installed.Contains(preferred, StringComparer.OrdinalIgnoreCase))
        {
            return preferred;
        }
        return installed[0];
    }

    public static long GetDirectorySizeBytes(string path)
    {
        if (!Directory.Exists(path))
        {
            return 0;
        }
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch { }
            }
        }
        catch { }
        return total;
    }

    public static long DeleteLocalResourcePack(string installPath, string tier)
    {
        string normalized = NormalizeQualityTier(tier);
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            return 0;
        }
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installPath)) + Path.DirectorySeparatorChar;
        string targetFull = Path.GetFullPath(Path.Combine(installPath, GetTierRelativeDir(normalized)));
        string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(targetFull));
        if (!targetFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)
            || !(folderName.Equals("UHD", StringComparison.OrdinalIgnoreCase)
                || folderName.Equals("HD", StringComparison.OrdinalIgnoreCase)
                || folderName.Equals("SD", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"拒绝删除非画质资源包目录：{targetFull}");
        }
        if (!Directory.Exists(targetFull))
        {
            return 0;
        }
        long freed = GetDirectorySizeBytes(targetFull);
        Directory.Delete(targetFull, recursive: true);
        return freed;
    }

    public async Task<IReadOnlyList<KuroResourcePackInfo>> GetResourcePacksAsync(
        GameId gameId,
        string? installPath,
        CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        var results = new List<KuroResourcePackInfo>();
        if (profile is null)
        {
            return results;
        }

        JsonDocument? indexDoc = null;
        try
        {
            indexDoc = await FetchJsonWithGzipAsync(profile.NewIndexUrl, profile.LegacyIndexUrl, cancellationToken).ConfigureAwait(false);
        }
        catch { }

        using (indexDoc)
        {
            bool hasPacksObj = indexDoc is not null
                && indexDoc.RootElement.TryGetProperty("resourcePacks", out var packsObj)
                && packsObj.ValueKind == JsonValueKind.Object;
            JsonElement packs = hasPacksObj ? indexDoc!.RootElement.GetProperty("resourcePacks") : default;

            string defaultVersion = string.Empty;
            long defaultSize = 0;
            if (indexDoc is not null && indexDoc.RootElement.TryGetProperty("default", out var defEl) && defEl.ValueKind == JsonValueKind.Object)
            {
                if (defEl.TryGetProperty("version", out var dv)) defaultVersion = dv.GetString() ?? string.Empty;
                if (defEl.TryGetProperty("config", out var dc) && dc.ValueKind == JsonValueKind.Object)
                {
                    defaultSize = TryReadPackSize(dc);
                }
            }

            foreach (string tier in QualityTierOrder)
            {
                string relDir = GetTierRelativeDir(tier);
                string fullDir = !string.IsNullOrWhiteSpace(installPath) ? Path.Combine(installPath, relDir) : string.Empty;
                long localBytes = !string.IsNullOrWhiteSpace(fullDir) ? GetDirectorySizeBytes(fullDir) : 0;
                bool installed = localBytes > 0;

                bool remoteAvailable = false;
                string version = defaultVersion;
                long remoteBytes = 0;

                if (hasPacksObj && packs.TryGetProperty(tier, out var tierEl) && tierEl.ValueKind == JsonValueKind.Object)
                {
                    remoteAvailable = true;
                    if (tierEl.TryGetProperty("version", out var tv) && !string.IsNullOrWhiteSpace(tv.GetString()))
                    {
                        version = tv.GetString()!;
                    }
                    remoteBytes = TryReadPackSize(tierEl);
                }
                else if (!hasPacksObj && !string.IsNullOrWhiteSpace(defaultVersion) && tier == "hd")
                {
                    remoteAvailable = true;
                    remoteBytes = defaultSize;
                }

                results.Add(new KuroResourcePackInfo(
                    tier,
                    GetTierDisplayName(tier),
                    GetTierDescription(tier),
                    version,
                    remoteBytes,
                    remoteAvailable,
                    installed,
                    localBytes,
                    relDir));
            }
        }

        return results;
    }

    private static long TryReadPackSize(JsonElement el)
    {
        string[] sizeKeys = ["size", "packageSize", "unCompressSize", "totalSize"];
        foreach (string key in sizeKeys)
        {
            if (el.TryGetProperty(key, out var s))
            {
                if (s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out long v) && v > 0) return v;
                if (s.ValueKind == JsonValueKind.String && long.TryParse(s.GetString(), out long sv) && sv > 0) return sv;
            }
        }
        return 0;
    }

    public Task<PlatformInstallPlan?> BuildInstallPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
        => BuildInstallPlanForTierAsync(gameId, localVersion, GetPreferredQualityTier(gameId), cancellationToken);

    public async Task<PlatformInstallPlan?> BuildInstallPlanForTierAsync(
        GameId gameId,
        string? localVersion,
        string? qualityTier,
        CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null) return null;

        string requestedTier = NormalizeQualityTier(qualityTier);
        using var indexDoc = await FetchJsonWithGzipAsync(profile.NewIndexUrl, profile.LegacyIndexUrl, cancellationToken).ConfigureAwait(false);
        if (indexDoc is null)
        {
            throw new InvalidDataException("无法获取库洛官方版本索引（index.json）。");
        }

        string version = "1.0.0";
        var cdnBases = new List<string>();
        string? indexFilePath = null;
        string? baseRel = null;
        string resolvedTier = requestedTier;

        if (indexDoc.RootElement.TryGetProperty("cdnList", out var topCdns) && topCdns.ValueKind == JsonValueKind.Array)
        {
            foreach (var cdn in topCdns.EnumerateArray())
            {
                if (cdn.TryGetProperty("url", out var urlEl) && !string.IsNullOrWhiteSpace(urlEl.GetString()))
                {
                    cdnBases.Add(urlEl.GetString()!.TrimEnd('/'));
                }
            }
        }

        bool matchedPack = false;
        JsonElement matchedPackEl = default;
        if (indexDoc.RootElement.TryGetProperty("resourcePacks", out var packs) && packs.ValueKind == JsonValueKind.Object)
        {
            string[] probeOrder = [requestedTier, "hd", "uhd", "sd"];
            foreach (string candidate in probeOrder)
            {
                if (packs.TryGetProperty(candidate, out var packEl) && packEl.ValueKind == JsonValueKind.Object)
                {
                    if (packEl.TryGetProperty("version", out var vEl)) version = vEl.GetString() ?? version;
                    if (packEl.TryGetProperty("indexFile", out var iEl)) indexFilePath = iEl.GetString()?.TrimStart('/');
                    if (packEl.TryGetProperty("resourcesBasePath", out var rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())) baseRel = rEl.GetString()?.Trim('/');
                    else if (packEl.TryGetProperty("baseUrl", out var bEl)) baseRel = bEl.GetString()?.Trim('/');
                    resolvedTier = candidate;
                    matchedPackEl = packEl;
                    matchedPack = !string.IsNullOrWhiteSpace(indexFilePath) && !string.IsNullOrWhiteSpace(baseRel);
                    if (matchedPack) break;
                }
            }
        }

        if (!matchedPack && indexDoc.RootElement.TryGetProperty("default", out var def))
        {
            if (def.TryGetProperty("version", out var vEl)) version = vEl.GetString() ?? version;
            if (cdnBases.Count == 0 && def.TryGetProperty("cdnList", out var cdnList) && cdnList.ValueKind == JsonValueKind.Array)
            {
                foreach (var cdn in cdnList.EnumerateArray())
                {
                    if (cdn.TryGetProperty("url", out var urlEl) && !string.IsNullOrWhiteSpace(urlEl.GetString()))
                    {
                        cdnBases.Add(urlEl.GetString()!.TrimEnd('/'));
                    }
                }
            }
            if (def.TryGetProperty("config", out var configEl))
            {
                matchedPackEl = configEl;
                if (configEl.TryGetProperty("indexFile", out var iEl)) indexFilePath = iEl.GetString()?.TrimStart('/');
                if (configEl.TryGetProperty("resourcesBasePath", out var rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())) baseRel = rEl.GetString()?.Trim('/');
                else if (configEl.TryGetProperty("baseUrl", out var bEl)) baseRel = bEl.GetString()?.Trim('/');
            }
            if (string.IsNullOrWhiteSpace(baseRel) && def.TryGetProperty("resourcesBasePath", out var defResBase))
            {
                baseRel = defResBase.GetString()?.Trim('/');
            }
        }

        if (cdnBases.Count == 0 || string.IsNullOrWhiteSpace(indexFilePath) || string.IsNullOrWhiteSpace(baseRel))
        {
            throw new InvalidDataException("库洛官方索引缺少 CDN 节点或资源清单路径。");
        }
        string manifestUrl = $"{cdnBases[0]}/{indexFilePath}";
        string? backupManifestUrl = cdnBases.Count > 1 ? $"{cdnBases[1]}/{indexFilePath}" : null;

        using var manifestDoc = await FetchJsonWithGzipAsync(manifestUrl, backupManifestUrl, cancellationToken).ConfigureAwait(false);
        if (manifestDoc is null || !manifestDoc.RootElement.TryGetProperty("resource", out var resources) || resources.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("无法解析库洛游戏资源清单（indexFile.json）。");
        }

        // Optional: resolve Kuro binary diff (.krpdiff) entries from patchConfig when upgrading from a known localVersion
        var diffMap = await TryLoadKuroPatchDiffMapAsync(matchedPackEl, localVersion, cdnBases, cancellationToken).ConfigureAwait(false);

        var items = new List<PlatformDownloadItem>();
        foreach (var res in resources.EnumerateArray())
        {
            string? dest = res.TryGetProperty("dest", out var dEl) ? dEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(dest)) continue;
            string cleanDest = dest.TrimStart('/');
            long size = res.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0;
            string? md5 = res.TryGetProperty("md5", out var mEl) ? mEl.GetString() : null;

            string primary = $"{cdnBases[0]}/{baseRel}/{cleanDest}";
            var backups = cdnBases.Skip(1).Select(b => $"{b}/{baseRel}/{cleanDest}").ToList();

            if (diffMap is not null && diffMap.TryGetValue(cleanDest, out var diffEntry))
            {
                items.Add(new PlatformDownloadItem(cleanDest, diffEntry.PrimaryUrl, diffEntry.BackupUrls, diffEntry.DiffSize, diffEntry.DiffMd5)
                {
                    IsBinaryDiff = true,
                    SourceFileMd5 = diffEntry.SourceMd5,
                    TargetSize = size,
                    TargetMd5 = md5,
                    FallbackPrimaryUrl = primary,
                    FallbackBackupUrls = backups,
                });
            }
            else
            {
                items.Add(new PlatformDownloadItem(cleanDest, primary, backups, size, md5));
            }
        }

        var deleteFiles = ReadDeleteFilesList(manifestDoc.RootElement);
        string displayLabel = $"{profile.DisplayName} · {GetTierDisplayName(resolvedTier)}";
        return new PlatformInstallPlan(gameId, displayLabel, version, PlatformInstallMode.FileManifest, items, DeleteFiles: deleteFiles);
    }

    public Task<PlatformInstallPlan?> BuildPredownloadPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
        => BuildPredownloadPlanForTierAsync(gameId, localVersion, GetPreferredQualityTier(gameId), cancellationToken);

    public async Task<PlatformInstallPlan?> BuildPredownloadPlanForTierAsync(
        GameId gameId,
        string? localVersion,
        string? qualityTier,
        CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null) return null;

        string requestedTier = NormalizeQualityTier(qualityTier);
        using var indexDoc = await FetchJsonWithGzipAsync(profile.NewIndexUrl, profile.LegacyIndexUrl, cancellationToken).ConfigureAwait(false);
        bool predownloadDisabled = indexDoc is not null
            && indexDoc.RootElement.TryGetProperty("predownloadSwitch", out var swEl)
            && swEl.ValueKind == JsonValueKind.Number && swEl.TryGetInt32(out int swVal) && swVal == 0;
        if (indexDoc is null
            || predownloadDisabled
            || !indexDoc.RootElement.TryGetProperty("predownload", out var pre)
            || pre.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string version = pre.TryGetProperty("version", out var verEl) ? (verEl.GetString() ?? "") : "";
        var cdnBases = new List<string>();
        if (pre.TryGetProperty("cdnList", out var preCdns) && preCdns.ValueKind == JsonValueKind.Array)
        {
            foreach (var cdn in preCdns.EnumerateArray())
            {
                if (cdn.TryGetProperty("url", out var uEl) && !string.IsNullOrWhiteSpace(uEl.GetString()))
                {
                    cdnBases.Add(uEl.GetString()!.TrimEnd('/'));
                }
            }
        }
        if (cdnBases.Count == 0 && indexDoc.RootElement.TryGetProperty("cdnList", out var topCdns) && topCdns.ValueKind == JsonValueKind.Array)
        {
            foreach (var cdn in topCdns.EnumerateArray())
            {
                if (cdn.TryGetProperty("url", out var uEl) && !string.IsNullOrWhiteSpace(uEl.GetString()))
                {
                    cdnBases.Add(uEl.GetString()!.TrimEnd('/'));
                }
            }
        }

        string? indexFilePath = null;
        string? baseRel = null;
        string resolvedTier = requestedTier;
        bool matchedPack = false;
        if (pre.TryGetProperty("resourcePacks", out var prePacks) && prePacks.ValueKind == JsonValueKind.Object)
        {
            string[] probeOrder = [requestedTier, "hd", "uhd", "sd"];
            foreach (string candidate in probeOrder)
            {
                if (prePacks.TryGetProperty(candidate, out var packEl) && packEl.ValueKind == JsonValueKind.Object)
                {
                    if (packEl.TryGetProperty("version", out var pv) && !string.IsNullOrWhiteSpace(pv.GetString())) version = pv.GetString()!;
                    if (packEl.TryGetProperty("indexFile", out var iEl)) indexFilePath = iEl.GetString()?.TrimStart('/');
                    if (packEl.TryGetProperty("resourcesBasePath", out var rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())) baseRel = rEl.GetString()?.Trim('/');
                    else if (packEl.TryGetProperty("baseUrl", out var bEl)) baseRel = bEl.GetString()?.Trim('/');
                    resolvedTier = candidate;
                    matchedPack = !string.IsNullOrWhiteSpace(indexFilePath) && !string.IsNullOrWhiteSpace(baseRel);
                    if (matchedPack) break;
                }
            }
        }
        if (!matchedPack && pre.TryGetProperty("config", out var cfgEl) && cfgEl.ValueKind == JsonValueKind.Object)
        {
            if (cfgEl.TryGetProperty("indexFile", out var iEl)) indexFilePath = iEl.GetString()?.TrimStart('/');
            if (cfgEl.TryGetProperty("resourcesBasePath", out var rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())) baseRel = rEl.GetString()?.Trim('/');
            else if (cfgEl.TryGetProperty("baseUrl", out var bEl)) baseRel = bEl.GetString()?.Trim('/');
        }
        if (string.IsNullOrWhiteSpace(indexFilePath) && pre.TryGetProperty("indexFile", out var i2))
        {
            indexFilePath = i2.GetString()?.TrimStart('/');
        }
        if (string.IsNullOrWhiteSpace(baseRel) && pre.TryGetProperty("resourcesBasePath", out var r2) && !string.IsNullOrWhiteSpace(r2.GetString()))
        {
            baseRel = r2.GetString()?.Trim('/');
        }
        if (string.IsNullOrWhiteSpace(baseRel) && pre.TryGetProperty("baseUrl", out var b2))
        {
            baseRel = b2.GetString()?.Trim('/');
        }

        if (cdnBases.Count == 0 || string.IsNullOrWhiteSpace(indexFilePath) || string.IsNullOrWhiteSpace(baseRel))
        {
            return null;
        }

        string manifestUrl = $"{cdnBases[0]}/{indexFilePath}";
        string? backupManifestUrl = cdnBases.Count > 1 ? $"{cdnBases[1]}/{indexFilePath}" : null;
        using var manifestDoc = await FetchJsonWithGzipAsync(manifestUrl, backupManifestUrl, cancellationToken).ConfigureAwait(false);
        if (manifestDoc is null || !manifestDoc.RootElement.TryGetProperty("resource", out var resources) || resources.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var items = new List<PlatformDownloadItem>();
        foreach (var res in resources.EnumerateArray())
        {
            string? dest = res.TryGetProperty("dest", out var dEl) ? dEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(dest)) continue;
            string cleanDest = dest.TrimStart('/');
            long size = res.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0;
            string? md5 = res.TryGetProperty("md5", out var mEl) ? mEl.GetString() : null;
            string primary = $"{cdnBases[0]}/{baseRel}/{cleanDest}";
            var backups = cdnBases.Skip(1).Select(b => $"{b}/{baseRel}/{cleanDest}").ToList();
            items.Add(new PlatformDownloadItem(cleanDest, primary, backups, size, md5));
        }

        string displayLabel = $"{profile.DisplayName} · {GetTierDisplayName(resolvedTier)}";
        return items.Count > 0
            ? new PlatformInstallPlan(gameId, displayLabel, string.IsNullOrWhiteSpace(version) ? "predownload" : version, PlatformInstallMode.FileManifest, items, IsPredownload: true)
            : null;
    }

    private sealed record KuroPatchDiffEntry(string PrimaryUrl, IReadOnlyList<string> BackupUrls, long DiffSize, string? DiffMd5, string? SourceMd5);

    private async Task<Dictionary<string, KuroPatchDiffEntry>?> TryLoadKuroPatchDiffMapAsync(
        JsonElement packOrConfigEl,
        string? localVersion,
        IReadOnlyList<string> cdnBases,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(localVersion)
            || packOrConfigEl.ValueKind != JsonValueKind.Object
            || !packOrConfigEl.TryGetProperty("patchConfig", out var patchArr)
            || patchArr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? patchIndexPath = null;
        string? patchBaseRel = null;
        foreach (var entry in patchArr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            string? fromVer = entry.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
            if (string.Equals(fromVer?.Trim(), localVersion.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                if (entry.TryGetProperty("indexFile", out var iEl)) patchIndexPath = iEl.GetString()?.TrimStart('/');
                if (entry.TryGetProperty("baseUrl", out var bEl)) patchBaseRel = bEl.GetString()?.Trim('/');
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(patchIndexPath) || string.IsNullOrWhiteSpace(patchBaseRel))
        {
            return null;
        }

        try
        {
            string primaryManifest = $"{cdnBases[0]}/{patchIndexPath}";
            string? backupManifest = cdnBases.Count > 1 ? $"{cdnBases[1]}/{patchIndexPath}" : null;
            using var patchDoc = await FetchJsonWithGzipAsync(primaryManifest, backupManifest, cancellationToken).ConfigureAwait(false);
            if (patchDoc is null || !patchDoc.RootElement.TryGetProperty("resource", out var resArr) || resArr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var map = new Dictionary<string, KuroPatchDiffEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in resArr.EnumerateArray())
            {
                string? dest = item.TryGetProperty("dest", out var dEl) ? dEl.GetString()?.TrimStart('/') : null;
                if (string.IsNullOrWhiteSpace(dest)) continue;
                // Note: Kuro .krdiff/.krpdiff use Kuro-modified HDIFF19 directory-mode KrDiff (not single-file HDIFF13).
                // Only match standard single-file .hdiff for Starward.HPatch to avoid wasting bandwidth on guaranteed-to-fail KrDiff downloads.
                if (!dest.EndsWith(".hdiff", StringComparison.OrdinalIgnoreCase)) continue;

                string targetRel = dest[..dest.LastIndexOf('.')];
                long diffSize = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0;
                string? diffMd5 = item.TryGetProperty("md5", out var mEl) ? mEl.GetString() : null;
                string? srcMd5 = item.TryGetProperty("fromMd5", out var fmEl) ? fmEl.GetString() : null;
                string primary = $"{cdnBases[0]}/{patchBaseRel}/{dest}";
                var backups = cdnBases.Skip(1).Select(b => $"{b}/{patchBaseRel}/{dest}").ToList();
                map[targetRel] = new KuroPatchDiffEntry(primary, backups, diffSize, diffMd5, srcMd5);
            }
            return map.Count > 0 ? map : null;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string>? ReadDeleteFilesList(JsonElement root)
    {
        if (!root.TryGetProperty("deleteFiles", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var list = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            string? s = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            if (!string.IsNullOrWhiteSpace(s))
            {
                list.Add(s.TrimStart('/'));
            }
        }
        return list.Count > 0 ? list : null;
    }

    public IReadOnlyDictionary<string, (long Size, string? Md5)>? TryReadLocalManifest(GameId gameId, string installPath)
    {
        if (!HandlesGame(gameId) || string.IsNullOrWhiteSpace(installPath))
        {
            return null;
        }
        string dlRoot = Path.Combine(installPath, "launcherDownload");
        if (!Directory.Exists(dlRoot))
        {
            return null;
        }
        try
        {
            var latestOrigin = Directory.EnumerateFiles(dlRoot, "OriginResource.json", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (latestOrigin is null)
            {
                return null;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(latestOrigin.FullName));
            if (!doc.RootElement.TryGetProperty("resource", out var resArr) || resArr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var map = new Dictionary<string, (long Size, string? Md5)>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in resArr.EnumerateArray())
            {
                string? dest = item.TryGetProperty("dest", out var d) ? d.GetString()?.Trim() : null;
                string? md5 = item.TryGetProperty("md5", out var m) ? m.GetString()?.Trim().ToLowerInvariant() : null;
                long size = 0;
                if (item.TryGetProperty("size", out var s))
                {
                    if (s.ValueKind == JsonValueKind.Number) s.TryGetInt64(out size);
                    else if (s.ValueKind == JsonValueKind.String) long.TryParse(s.GetString(), out size);
                }
                if (!string.IsNullOrWhiteSpace(dest) && size >= 0)
                {
                    map[dest.Replace('\\', '/').TrimStart('/')] = (size, md5);
                }
            }
            return map.Count > 0 ? map : null;
        }
        catch
        {
            return null;
        }
    }

    public Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        var profile = Profiles.FirstOrDefault(p => p.GameId == gameId);
        if (profile is null || string.IsNullOrWhiteSpace(installPath))
        {
            return Task.FromResult<string?>(null);
        }
        return Task.FromResult(ResolveExeSync(profile, installPath));
    }

    public Task<string?> ResolveLaunchArgumentsAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        if (!HandlesGame(gameId))
        {
            return Task.FromResult<string?>(null);
        }
        // Since Wuthering Waves 3.7.0, launching without -krqlv=<uhd|hd|sd> triggers
        // Fatal error: [File:Unknown] [Line: 54] kuro: Use launcher to start game!
        string tier = GetPreferredQualityTier(gameId);
        string args = GetUseDx11(gameId) ? $"-krqlv={tier} -dx11" : $"-krqlv={tier}";
        return Task.FromResult<string?>(args);
    }

    private async Task<JsonDocument?> FetchJsonWithGzipAsync(string primaryUrl, string? backupUrl, CancellationToken cancellationToken)
    {
        string?[] urls = backupUrl is not null ? [primaryUrl, backupUrl] : [primaryUrl];
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            try
            {
                using var resp = await PlatformHttpHelper.SendWithRetryAsync(
                    _httpClient,
                    () => new HttpRequestMessage(HttpMethod.Get, url),
                    cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
                {
                    await using var ms = new MemoryStream(bytes);
                    await using var gz = new GZipStream(ms, CompressionMode.Decompress);
                    return await JsonDocument.ParseAsync(gz, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                return JsonDocument.Parse(bytes);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Kuro JSON fetch failed for {Url}", url);
            }
        }
        return null;
    }

    private static string? FindBackgroundHash(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("functionCode", out var fc)
                && fc.ValueKind == JsonValueKind.Object
                && fc.TryGetProperty("background", out var bgEl)
                && !string.IsNullOrWhiteSpace(bgEl.GetString()))
            {
                return bgEl.GetString();
            }
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    var found = FindBackgroundHash(prop.Value);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }
        }
        return null;
    }

    private async Task<(string? ImageUrl, string? VideoUrl)> FetchOfficialBackgroundAsync(KuroGameProfile profile, CancellationToken cancellationToken)
    {
        try
        {
            using var indexDoc = await FetchJsonWithGzipAsync(profile.NewIndexUrl, profile.NewIndexUrl.Replace(profile.PrimaryHost, BackupHost), cancellationToken).ConfigureAwait(false);
            string? bgHash = indexDoc is not null ? FindBackgroundHash(indexDoc.RootElement) : null;
            if (string.IsNullOrWhiteSpace(bgHash)) return (null, null);

            string bgUrl = profile.BackgroundUrl(bgHash);
            using var bgDoc = await FetchJsonWithGzipAsync(bgUrl, bgUrl.Replace(profile.PrimaryHost, BackupHost), cancellationToken).ConfigureAwait(false);
            if (bgDoc is null) return (null, null);

            string? img = bgDoc.RootElement.TryGetProperty("firstFrameImage", out var imgEl) ? imgEl.GetString() : null;
            string? vid = bgDoc.RootElement.TryGetProperty("backgroundFile", out var vidEl) ? vidEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(img) && !string.IsNullOrWhiteSpace(vid) && !vid.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                img = vid;
                vid = null;
            }
            return (img, vid);
        }
        catch
        {
            return (null, null);
        }
    }

    private async Task<GameContent> FetchOfficialContentAsync(KuroGameProfile profile, string language, CancellationToken cancellationToken)
    {
        var content = new GameContent
        {
            GameId = profile.GameId,
            Language = language,
            Banners = [],
            Posts = [],
            SocialMediaList = [],
        };
        try
        {
            using var infoDoc = await FetchJsonWithGzipAsync(profile.InfoUrl, profile.InfoUrl.Replace(profile.PrimaryHost, BackupHost), cancellationToken).ConfigureAwait(false);
            if (infoDoc is null) return content;

            if (infoDoc.RootElement.TryGetProperty("slideshow", out var slides) && slides.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (var slide in slides.EnumerateArray())
                {
                    string? imgUrl = slide.TryGetProperty("url", out var u) ? u.GetString() : null;
                    string? jumpUrl = slide.TryGetProperty("jumpUrl", out var j) ? j.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(imgUrl))
                    {
                        content.Banners.Add(new GameBanner
                        {
                            Id = $"kuro_banner_{i++}",
                            Image = new GameImage { Url = imgUrl, Link = jumpUrl ?? "" },
                        });
                    }
                }
            }

            if (infoDoc.RootElement.TryGetProperty("guidance", out var guidance))
            {
                AppendKuroPosts(content.Posts, guidance, "activity", GamePostType.POST_TYPE_ACTIVITY);
                AppendKuroPosts(content.Posts, guidance, "notice", GamePostType.POST_TYPE_ANNOUNCE);
                AppendKuroPosts(content.Posts, guidance, "news", GamePostType.POST_TYPE_INFO);
            }
        }
        catch { }
        return content;
    }

    private static void AppendKuroPosts(List<GamePost> target, JsonElement guidance, string propName, string postType)
    {
        if (!guidance.TryGetProperty(propName, out var section)
            || !section.TryGetProperty("contents", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        int idx = 0;
        foreach (var item in items.EnumerateArray())
        {
            string? title = item.TryGetProperty("content", out var c) ? c.GetString() : null;
            string? link = item.TryGetProperty("jumpUrl", out var j) ? j.GetString() : null;
            string? time = item.TryGetProperty("time", out var t) ? t.GetString() : "";
            if (!string.IsNullOrWhiteSpace(title))
            {
                target.Add(new GamePost
                {
                    Id = $"kuro_{propName}_{idx++}",
                    Type = postType,
                    Title = title,
                    Link = link ?? "",
                    Date = time ?? "",
                });
            }
        }
    }

    private static string? ResolveExeSync(KuroGameProfile profile, string installPath)
    {
        string direct = Path.Combine(installPath, profile.ExeFileName);
        if (File.Exists(direct))
        {
            return direct;
        }
        string shipping = Path.Combine(installPath, profile.FallbackShippingExeRelPath);
        if (File.Exists(shipping))
        {
            return shipping;
        }
        return null;
    }

    private sealed class KuroHoYoPlayClient : BasePlatformClient
    {
        private readonly KuroPlatformProvider _owner;
        private readonly IReadOnlyList<KuroGameProfile> _profiles;

        public KuroHoYoPlayClient(KuroPlatformProvider owner, LauncherConfig config, string language)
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
                    Logo = CreateImage("ms-appx:///Assets/Image/logo_wuwa.png"),
                    TopLeftLogo = CreateImage("ms-appx:///Assets/Image/logo_wuwa.png"),
                    Thumbnail = CreateImage("ms-appx:///Assets/Image/card_wuwa.jpg"),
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
                var (img, vid) = await _owner.FetchOfficialBackgroundAsync(p, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(img) && string.IsNullOrWhiteSpace(vid)) continue;
                list.Add(new GameBackgroundInfo
                {
                    GameId = p.GameId,
                    Backgrounds =
                    [
                        new GameBackground
                        {
                            Id = $"kurobg{p.GameId.Id.Replace("_", "")}",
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
            return await _owner.FetchOfficialContentAsync(profile, Language, cancellationToken).ConfigureAwait(false);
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
