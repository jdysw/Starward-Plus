using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Platforms.Install;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Starward.Platforms.SilverPalace;

/// <summary>
/// Silver Palace (白银之城 / Elementa / Happy Elements) platform provider.
/// Implements official ECDH P-256 + AES-GCM release lookup and AES-CBC file manifest download/update/repair.
/// Protocol reference: NagiYume/Starward (MIT License).
/// </summary>
public sealed class SilverPalacePlatformProvider : IPlatformInstallableProvider
{
    private const string LauncherVersion = "1.2.8.2416";
    private const string ServerPublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEQ8VBykKJbU402qE1GM6+3Z7D4P+PDhuzi9ibuJzpNXCtsThy+I4c5DQhzA9OkjWq3QU+4TFoXU3f4lluzsACPg==";
    private const string RequestSignatureKey = "dnMwVTlKbzFJejNUcEVmblRPUkhtN0Vo";
    private const string ManifestKey = "dnMwVTlKbzFJejNUcEVmblRPUkhtN0Vo";
    private const string ManifestIv = "MWFPUkZnNXRDMkFUNU1CTQ==";
    private const string Service = "launch-server";
    private const string ReleaseEndpoint = "https://launch-server-ob.leyuansu.com/api/v2/launch/getGameDataV7";
    private const string TemplateEndpoint = "https://launch-server-ob.leyuansu.com/api/v2/template/getCurrentVersionV2";

    public const string ExeFileName = "SilverPalaceClient.exe";
    public const string ShippingProcessName = "SilverPalaceClient-Win64-Shipping";
    private const string ShippingExecutableName = ShippingProcessName + ".exe";
    private const string ShippingExeRelPath = "SilverPalace\\Binaries\\Win64\\" + ShippingExecutableName;
    private const string InstallDirName = "Silver Palace";
    private const string ScreenshotRelDir = "SilverPalace\\Saved\\Screenshots";
    private const string OfficialWebsiteUrl = "https://silverpalace.leyuansu.com/zh-cn";

    private readonly HttpClient _httpClient;
    private readonly ILogger<SilverPalacePlatformProvider> _logger;
    private SilverPalaceRelease? _cachedRelease;
    private DateTimeOffset _cachedReleaseAt;
    private JsonDocument? _cachedTemplateManifest;
    private DateTimeOffset _cachedTemplateAt;
    private readonly SemaphoreSlim _templateLock = new(1, 1);

    public string ProviderId => "silverpalace";

    public IReadOnlyList<string> GetFallbackProcessNames(GameId gameId) => [ShippingProcessName];

    // Adapted from WGecy/SilverPalaceQuickLaunch v1.2.0 (MIT).
    public static string? FindShippingExecutable(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string path = input.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1].Trim();
        if (File.Exists(path))
        {
            string fileName = Path.GetFileName(path);
            if (string.Equals(fileName, ShippingExecutableName, StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(path);
            if (!string.Equals(fileName, ExeFileName, StringComparison.OrdinalIgnoreCase))
                return null;
            string sibling = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, ShippingExeRelPath);
            return File.Exists(sibling) ? sibling : null;
        }
        if (!Directory.Exists(path)) return null;
        string folder = Path.GetFullPath(path);
        foreach (string relative in new[] { ShippingExeRelPath, ShippingExecutableName, Path.Combine(InstallDirName, ShippingExeRelPath) })
        {
            string candidate = Path.Combine(folder, relative);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public bool RequiresAdministrator(GameId gameId) => true;

    public PlatformCapabilities Capabilities =>
        PlatformCapabilities.Launch
        | PlatformCapabilities.PlayTime
        | PlatformCapabilities.Screenshot
        | PlatformCapabilities.OfficialBackground
        | PlatformCapabilities.InstallAndUpdate;

    public IReadOnlyList<PlatformLauncherDescriptor> Launchers { get; } =
    [
        new PlatformLauncherDescriptor(
            PlatformIds.LauncherSilverPalaceCN,
            "白银之城",
            ServerRegion.miHoYo,
            "ms-appx:///Assets/Image/icon_silver_palace.png",
            "ms-appx:///Assets/Image/Transparent.png",
            PlatformCapabilities.Launch
            | PlatformCapabilities.PlayTime
            | PlatformCapabilities.Screenshot
            | PlatformCapabilities.OfficialBackground
            | PlatformCapabilities.InstallAndUpdate,
            EnabledByDefault: true),
    ];

    public SilverPalacePlatformProvider(HttpClient httpClient, ILogger<SilverPalacePlatformProvider> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public bool HandlesLauncher(string? launcherId) =>
        string.Equals(launcherId, PlatformIds.LauncherSilverPalaceCN, StringComparison.OrdinalIgnoreCase);

    public bool HandlesGame(GameId gameId) => gameId == PlatformIds.SilverPalaceCN;

    public IHoYoPlayClient CreateClient(LauncherConfig config, string language)
        => new SilverPalaceHoYoPlayClient(this, config, language);

    public Task<Version?> GetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return Task.FromResult<Version?>(null);
        }

        string paksVersionFile = Path.Combine(installPath, "SilverPalace", "Content", "Paks", "version.txt");
        if (File.Exists(paksVersionFile))
        {
            try
            {
                string raw = File.ReadAllText(paksVersionFile).Trim();
                if (raw.StartsWith("version:", StringComparison.OrdinalIgnoreCase))
                {
                    raw = raw["version:".Length..];
                }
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

        return Task.FromResult(BasePlatformClient.ReadExeFileVersionOrFallback(ResolveExeSync(installPath)));
    }

    public async Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        try
        {
            var release = await GetReleaseCachedAsync(cancellationToken).ConfigureAwait(false);
            if (release is not null)
            {
                BasePlatformClient.TryParseLooseVersion(release.Version?.Current, out var latest);
                BasePlatformClient.TryParseLooseVersion(release.Version?.PreDownload, out var predownload);
                return (latest, predownload);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Silver Palace GetLatestVersionAsync failed");
        }
        return (null, null);
    }

    public async Task<PlatformInstallPlan?> BuildInstallPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        if (gameId != PlatformIds.SilverPalaceCN)
        {
            return null;
        }

        var release = await GetReleaseAsync(cancellationToken).ConfigureAwait(false);
        var manifest = await GetManifestAsync(release, cancellationToken).ConfigureAwait(false);

        var items = new List<PlatformDownloadItem>(manifest.Files.Length);
        foreach (var file in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path) || string.IsNullOrWhiteSpace(file.Url))
            {
                continue;
            }
            string cleanRel = file.Path.TrimStart('/', '\\');
            var urls = release.MainPackageCdnNodes
                .Select(node => GetCdnUri(node, file.Url).ToString())
                .ToList();
            if (urls.Count == 0)
            {
                continue;
            }
            items.Add(new PlatformDownloadItem(
                cleanRel,
                urls[0],
                urls.Count > 1 ? urls.Skip(1).ToList() : [],
                file.Size,
                file.Md5));
        }

        if (items.Count == 0)
        {
            throw new InvalidDataException("白银之城官方资源清单为空。");
        }

        return new PlatformInstallPlan(
            gameId,
            "白银之城",
            manifest.Version,
            PlatformInstallMode.FileManifest,
            items);
    }

    public async Task<PlatformInstallPlan?> BuildPredownloadPlanAsync(GameId gameId, string? localVersion = null, CancellationToken cancellationToken = default)
    {
        if (gameId != PlatformIds.SilverPalaceCN)
        {
            return null;
        }
        var release = await GetReleaseAsync(cancellationToken).ConfigureAwait(false);
        if (release.PreloadFileListManifest is null || string.IsNullOrWhiteSpace(release.Version?.PreDownload))
        {
            return null;
        }
        var preRelease = release with
        {
            Version = new SilverPalaceVersion(release.Version.PreDownload, release.Version.PreDownload),
            FileListManifest = release.PreloadFileListManifest,
        };
        var manifest = await GetManifestAsync(preRelease, cancellationToken).ConfigureAwait(false);
        var items = new List<PlatformDownloadItem>(manifest.Files.Length);
        foreach (var file in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path) || string.IsNullOrWhiteSpace(file.Url)) continue;
            string cleanRel = file.Path.TrimStart('/', '\\');
            var urls = release.MainPackageCdnNodes.Select(node => GetCdnUri(node, file.Url).ToString()).ToList();
            if (urls.Count == 0) continue;
            items.Add(new PlatformDownloadItem(cleanRel, urls[0], urls.Count > 1 ? urls.Skip(1).ToList() : [], file.Size, file.Md5));
        }
        return items.Count > 0
            ? new PlatformInstallPlan(gameId, "白银之城", manifest.Version, PlatformInstallMode.FileManifest, items, IsPredownload: true)
            : null;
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
        string shipping = Path.Combine(installPath, ShippingExeRelPath);
        if (File.Exists(shipping))
        {
            return shipping;
        }
        string nested = Path.Combine(installPath, InstallDirName, ExeFileName);
        if (File.Exists(nested))
        {
            return nested;
        }
        return null;
    }

    private async Task<SilverPalaceRelease?> GetReleaseCachedAsync(CancellationToken cancellationToken)
    {
        if (_cachedRelease is not null && DateTimeOffset.UtcNow - _cachedReleaseAt < TimeSpan.FromMinutes(10))
        {
            return _cachedRelease;
        }
        var release = await GetReleaseAsync(cancellationToken).ConfigureAwait(false);
        _cachedRelease = release;
        _cachedReleaseAt = DateTimeOffset.UtcNow;
        return release;
    }

    private async Task<byte[]> PostEncryptedAsync(string endpoint, object payload, CancellationToken cancellationToken)
    {
        using var clientKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var serverKey = ECDiffieHellman.Create();
        serverKey.ImportSubjectPublicKeyInfo(Convert.FromBase64String(ServerPublicKey), out _);
        using var cipher = new AesGcm(clientKey.DeriveKeyFromHash(serverKey.PublicKey, HashAlgorithmName.SHA256), 16);

        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] body = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(body.AsSpan(0, 12));
        cipher.Encrypt(body.AsSpan(0, 12), plain, body.AsSpan(12, plain.Length), body.AsSpan(^16));

        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string nonce = Guid.NewGuid().ToString();

        string encodedBody = Convert.ToBase64String(body);
        string clientPub = Convert.ToBase64String(clientKey.ExportSubjectPublicKeyInfo());
        string reqSign = Sign(body, timestamp, nonce);

        using var response = await PlatformHttpHelper.SendWithRetryAsync(_httpClient, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(encodedBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Lys-Client-Pub", clientPub);
            request.Headers.Add("Lys-Sign", reqSign);
            request.Headers.Add("Lys-Timestamp", timestamp);
            request.Headers.Add("Lys-Nonce", nonce);
            request.Headers.Add("Lys-Service", Service);
            request.Headers.Add("lys-request-base64encoded", "true");
            request.Headers.Add("X-Launch-Version", LauncherVersion);
            return request;
        }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var envelope = await response.Content.ReadFromJsonAsync<LauncherEnvelope>(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (envelope is not { Code: 0, Data: not null })
        {
            throw new InvalidDataException($"获取白银之城官方数据失败（错误码：{envelope?.Code}）。");
        }

        byte[] encrypted = Convert.FromBase64String(envelope.Data);
        if (encrypted.Length < 28)
        {
            throw new InvalidDataException("白银之城官方响应格式无效。");
        }
        if (response.Headers.TryGetValues("Lys-Sign", out var signatures))
        {
            string? sig = signatures.FirstOrDefault();
            if (!string.IsNullOrEmpty(sig)
                && !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(sig),
                    Encoding.ASCII.GetBytes(Sign(encrypted, timestamp, nonce))))
            {
                throw new InvalidDataException("白银之城官方响应签名校验失败。");
            }
        }

        byte[] decoded = new byte[encrypted.Length - 28];
        cipher.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(12, decoded.Length), encrypted.AsSpan(^16), decoded);
        return decoded;
    }

    private async Task<SilverPalaceRelease> GetReleaseAsync(CancellationToken cancellationToken)
    {
        byte[] decoded = await PostEncryptedAsync(ReleaseEndpoint, new
        {
            appId = "silver",
            baseVersion = "",
            clientIp = "",
            env = "",
            region = "",
            launchPlatform = "official",
        }, cancellationToken).ConfigureAwait(false);
        var release = JsonSerializer.Deserialize<SilverPalaceRelease>(decoded, JsonSerializerOptions.Web);
        if (release is null
            || !Version.TryParse(release.Version?.Current, out _)
            || release.FileListManifest is null
            || release.MainPackageCdnNodes is not { Length: > 0 })
        {
            throw new InvalidDataException("白银之城官方版本信息不完整。");
        }
        if (release.OpenCdnAuth)
        {
            throw new NotSupportedException("当前白银之城版本需要 CDN 鉴权下载，暂不支持直连。");
        }
        return release;
    }

    private async Task<JsonDocument?> GetTemplateManifestCachedAsync(CancellationToken cancellationToken)
    {
        if (_cachedTemplateManifest is not null && DateTimeOffset.UtcNow - _cachedTemplateAt < TimeSpan.FromMinutes(30))
        {
            return _cachedTemplateManifest;
        }
        await _templateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedTemplateManifest is not null && DateTimeOffset.UtcNow - _cachedTemplateAt < TimeSpan.FromMinutes(30))
            {
                return _cachedTemplateManifest;
            }
            byte[] decoded = await PostEncryptedAsync(TemplateEndpoint, new
            {
                appId = "silver",
                language = "zh-CN",
                region = "cn_release",
                env = "Release",
                launchPlatform = "official",
            }, cancellationToken).ConfigureAwait(false);
            using var infoDoc = JsonDocument.Parse(decoded);
            string? cdnPath = infoDoc.RootElement.TryGetProperty("cdnPath", out var cp) ? cp.GetString() : null;
            if (string.IsNullOrWhiteSpace(cdnPath))
            {
                return null;
            }
            byte[] zipBytes = await _httpClient.GetByteArrayAsync(cdnPath, cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return null;
            }
            using var stream = entry.Open();
            var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            _cachedTemplateManifest = doc;
            _cachedTemplateAt = DateTimeOffset.UtcNow;
            return doc;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch Silver Palace official launcher template.");
            return _cachedTemplateManifest;
        }
        finally
        {
            _templateLock.Release();
        }
    }

    private async Task<SilverPalaceManifest> GetManifestAsync(SilverPalaceRelease release, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (string node in release.MainPackageCdnNodes)
        {
            try
            {
                byte[] bytes = await PlatformHttpHelper.GetByteArrayWithRetryAsync(_httpClient, GetCdnUri(node, release.FileListManifest.ManifestFileUrl).ToString(), cancellationToken).ConfigureAwait(false);
                if (!string.Equals(Convert.ToHexString(MD5.HashData(bytes)), release.FileListManifest.ManifestFileMd5, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("白银之城资源清单 MD5 校验失败。");
                }
                using var wrapper = JsonDocument.Parse(bytes);
                byte[] encrypted = wrapper.RootElement.GetProperty("encryptData").GetBytesFromBase64();
                using var aes = Aes.Create();
                aes.Key = Convert.FromBase64String(ManifestKey);
                byte[] decoded = aes.DecryptCbc(encrypted, Convert.FromBase64String(ManifestIv));
                var manifest = JsonSerializer.Deserialize<SilverPalaceManifest>(decoded, JsonSerializerOptions.Web);
                if (manifest?.Version != release.Version.Current
                    || manifest.Files is not { Length: > 0 }
                    || manifest.Files.Any(file => file.Size < 0 || file.Md5?.Length != 32 || !file.Md5.All(Uri.IsHexDigit)))
                {
                    throw new InvalidDataException("白银之城资源清单内容校验失败。");
                }
                return manifest;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                lastError = ex;
            }
        }
        throw new IOException("无法从官方 CDN 下载白银之城资源清单。", lastError);
    }

    private static Uri GetCdnUri(string node, string path)
    {
        var origin = new Uri(node, UriKind.Absolute);
        var uri = new Uri(origin, path);
        if (origin.Scheme != Uri.UriSchemeHttps
            || uri.Scheme != origin.Scheme
            || uri.Authority != origin.Authority
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidDataException("白银之城 CDN 地址非法。");
        }
        return uri;
    }

    private static string Sign(byte[] bytes, string timestamp, string nonce)
    {
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        byte[] message = Encoding.UTF8.GetBytes($"{timestamp}\n{nonce}\n{Service}\n{digest}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromBase64String(RequestSignatureKey), message));
    }

    private sealed record LauncherEnvelope(int Code, string? Data);
    private sealed record SilverPalaceRelease(SilverPalaceVersion Version, SilverPalaceManifestReference FileListManifest, string[] MainPackageCdnNodes, bool OpenCdnAuth, SilverPalaceManifestReference? PreloadFileListManifest = null);
    private sealed record SilverPalaceVersion(string Current, string? PreDownload = null);
    private sealed record SilverPalaceManifestReference(string ManifestFileUrl, string ManifestFileMd5);
    private sealed record SilverPalaceManifest(string Version, SilverPalaceFile[] Files);
    private sealed record SilverPalaceFile([property: JsonPropertyName("file_path")] string Path, long Size, [property: JsonPropertyName("full_md5")] string Md5, string Url);

    private sealed class SilverPalaceHoYoPlayClient : BasePlatformClient
    {
        private readonly SilverPalacePlatformProvider _provider;

        public SilverPalaceHoYoPlayClient(SilverPalacePlatformProvider provider, LauncherConfig config, string language) : base(config, language)
        {
            _provider = provider;
        }

        public override Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<List<GameInfo>>(
            [
                new GameInfo
                {
                    Id = PlatformIds.SilverPalaceCN.Id,
                    GameBiz = PlatformIds.SilverPalaceCN.GameBiz,
                    DisplayStatus = GameInfoDisplayStatus.LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE,
                    GameServerConfigs = [],
                    Display = new GameInfoDisplay
                    {
                        Language = Language,
                        Name = "白银之城",
                        Title = "白银之城",
                        Subtitle = "白银之城",
                        Introduction = "白银之城",
                        Icon = CreateImage("ms-appx:///Assets/Image/icon_silver_palace.png"),
                        Background = CreateImage("ms-appx:///Assets/Image/bg_silver_palace.jpg"),
                        Logo = CreateImage("ms-appx:///Assets/Image/logo_silver_palace.png"),
                        TopLeftLogo = CreateImage("ms-appx:///Assets/Image/logo_silver_palace.png"),
                        Thumbnail = CreateImage("ms-appx:///Assets/Image/card_silver_palace.jpg"),
                        Shortcut = CreateImage("ms-appx:///Assets/Image/icon_silver_palace.png"),
                        WpfIcon = CreateImage("ms-appx:///Assets/Image/icon_silver_palace.png"),
                    },
                }
            ]);
        }

        public override async Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
        {
            string bgUrl = "ms-appx:///Assets/Image/bg_silver_palace.jpg";
            var manifest = await _provider.GetTemplateManifestCachedAsync(cancellationToken).ConfigureAwait(false);
            if (manifest is not null
                && manifest.RootElement.TryGetProperty("modules", out var modules)
                && modules.TryGetProperty("mainThumbnail", out var thumbs)
                && thumbs.ValueKind == JsonValueKind.Array)
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var item in thumbs.EnumerateArray().Where(x => IsActive(x, nowMs)).OrderBy(GetSort))
                {
                    if (TryGetZhCn(item, out var zh) && zh.TryGetProperty("cdn", out var cdnEl))
                    {
                        string? cdn = NormalizeUrl(cdnEl.GetString());
                        if (!string.IsNullOrWhiteSpace(cdn))
                        {
                            bgUrl = cdn;
                            break;
                        }
                    }
                }
            }
            return
            [
                new GameBackgroundInfo
                {
                    GameId = PlatformIds.SilverPalaceCN,
                    Backgrounds =
                    [
                        new GameBackground
                        {
                            Id = "silverpalacebgcn",
                            Type = GameBackground.BACKGROUND_TYPE_UNSPECIFIED,
                            Background = CreateImage(bgUrl),
                            Video = CreateImage(""),
                            Icon = CreateImage("ms-appx:///Assets/Image/icon_silver_palace.png"),
                            Theme = CreateImage(""),
                        }
                    ],
                }
            ];
        }

        public override async Task<GameContent> GetGameContentAsync(GameId gameId, CancellationToken cancellationToken = default)
        {
            var banners = new List<GameBanner>();
            var posts = new List<GamePost>();
            var manifest = await _provider.GetTemplateManifestCachedAsync(cancellationToken).ConfigureAwait(false);
            if (manifest is not null && manifest.RootElement.TryGetProperty("modules", out var modules))
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (modules.TryGetProperty("carousel", out var carousel) && carousel.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in carousel.EnumerateArray().Where(x => IsActive(x, nowMs)).OrderBy(GetSort))
                    {
                        if (TryGetZhCn(item, out var zh) && zh.TryGetProperty("image", out var img))
                        {
                            string? cdn = img.TryGetProperty("cdn", out var c) ? NormalizeUrl(c.GetString()) : null;
                            string link = (img.TryGetProperty("link", out var l) ? l.GetString() : null) ?? OfficialWebsiteUrl;
                            if (!string.IsNullOrWhiteSpace(cdn))
                            {
                                string slotId = item.TryGetProperty("slotId", out var s) ? s.ToString() : Guid.NewGuid().ToString("N");
                                banners.Add(new GameBanner
                                {
                                    Id = $"sp_banner_{slotId}",
                                    Image = CreateImage(cdn, link),
                                });
                            }
                        }
                    }
                }

                AddPosts(modules, "active", GamePostType.POST_TYPE_ACTIVITY, nowMs, posts);
                AddPosts(modules, "announcements", GamePostType.POST_TYPE_ANNOUNCE, nowMs, posts);
                AddPosts(modules, "info", GamePostType.POST_TYPE_INFO, nowMs, posts);
            }

            if (banners.Count == 0)
            {
                banners.Add(new GameBanner
                {
                    Id = "sp_banner_fallback",
                    Image = CreateImage("ms-appx:///Assets/Image/bg_silver_palace.jpg", OfficialWebsiteUrl),
                });
            }
            if (posts.Count == 0)
            {
                posts.Add(new GamePost
                {
                    Id = "officialsite_silverpalace",
                    Type = GamePostType.POST_TYPE_INFO,
                    Title = "白银之城官方网站与最新公告",
                    Link = OfficialWebsiteUrl,
                    Date = "",
                });
            }

            return new GameContent
            {
                GameId = gameId,
                Language = Language,
                Banners = banners,
                Posts = posts,
                SocialMediaList = [],
            };
        }

        private static void AddPosts(JsonElement modules, string key, string postType, long nowMs, List<GamePost> target)
        {
            if (!modules.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            foreach (var item in arr.EnumerateArray().Where(x => IsActive(x, nowMs)).OrderBy(GetSort))
            {
                if (!TryGetZhCn(item, out var zh))
                {
                    continue;
                }
                string? title = zh.TryGetProperty("content", out var c) ? c.GetString() : null;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }
                string link = (zh.TryGetProperty("link", out var l) ? l.GetString() : null) ?? OfficialWebsiteUrl;
                string date = "";
                if (item.TryGetProperty("startTime", out var st) && st.TryGetInt64(out long startMs) && startMs > 0)
                {
                    date = DateTimeOffset.FromUnixTimeMilliseconds(startMs).ToLocalTime().ToString("MM/dd", CultureInfo.InvariantCulture);
                }
                string slotId = item.TryGetProperty("slotId", out var s) ? s.ToString() : Guid.NewGuid().ToString("N");
                target.Add(new GamePost
                {
                    Id = $"sp_{key}_{slotId}",
                    Type = postType,
                    Title = title.Trim(),
                    Link = link,
                    Date = date,
                });
            }
        }

        private static bool IsActive(JsonElement item, long nowMs)
        {
            if (item.TryGetProperty("startTime", out var st) && st.TryGetInt64(out long startMs) && startMs > 0 && nowMs < startMs)
            {
                return false;
            }
            if (item.TryGetProperty("endTime", out var et) && et.TryGetInt64(out long endMs) && endMs > 0 && nowMs > endMs)
            {
                return false;
            }
            return true;
        }

        private static int GetSort(JsonElement item)
        {
            return item.TryGetProperty("sort", out var s) && s.TryGetInt32(out int val) ? val : int.MaxValue;
        }

        private static bool TryGetZhCn(JsonElement item, out JsonElement zh)
        {
            if (item.TryGetProperty("langs", out var langs) && langs.ValueKind == JsonValueKind.Object)
            {
                if (langs.TryGetProperty("zh_CN", out zh))
                {
                    return true;
                }
                foreach (var prop in langs.EnumerateObject())
                {
                    zh = prop.Value;
                    return true;
                }
            }
            zh = default;
            return false;
        }

        private static string? NormalizeUrl(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }
            return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ? uri.AbsoluteUri : raw.Trim();
        }

        public override Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        {
            if (gameIds is not null && !gameIds.Contains(PlatformIds.SilverPalaceCN))
            {
                return Task.FromResult<List<GameConfig>>([]);
            }
            return Task.FromResult<List<GameConfig>>(
            [
                new GameConfig
                {
                    GameId = PlatformIds.SilverPalaceCN,
                    ExeFileName = ExeFileName,
                    InstallationDir = InstallDirName,
                    GameScreenshotDir = ScreenshotRelDir,
                    DefaultDownloadMode = DownloadMode.DOWNLOAD_MODE_FILE,
                }
            ]);
        }
    }
}
