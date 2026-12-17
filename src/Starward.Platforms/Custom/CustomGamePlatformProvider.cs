using Starward.Core;
using Starward.Core.HoYoPlay;

namespace Starward.Platforms.Custom;

/// <summary>
/// Generic local PC game platform provider: lets users add any .exe / Steam / third-party game
/// into Starward with native icon, background, launch arguments, playtime tracking, and screenshots.
/// </summary>
public sealed class CustomGamePlatformProvider : IGamePlatformProvider
{
    private readonly ICustomGameStore _store;

    public string ProviderId => "custom_local";

    public PlatformCapabilities Capabilities =>
        PlatformCapabilities.Launch
        | PlatformCapabilities.PlayTime
        | PlatformCapabilities.Screenshot
        | PlatformCapabilities.CustomLocal;

    public IReadOnlyList<PlatformLauncherDescriptor> Launchers { get; } =
    [
        new PlatformLauncherDescriptor(
            PlatformIds.LauncherCustomLocal,
            "自定义本地游戏",
            ServerRegion.miHoYo,
            "ms-appx:///Assets/Image/IconChallengeStarStarward.png",
            "ms-appx:///Assets/Image/Transparent.png",
            PlatformCapabilities.Launch | PlatformCapabilities.PlayTime | PlatformCapabilities.Screenshot | PlatformCapabilities.CustomLocal,
            EnabledByDefault: true),
    ];

    public CustomGamePlatformProvider(ICustomGameStore store)
    {
        _store = store;
    }

    public bool HandlesLauncher(string? launcherId) =>
        string.Equals(launcherId, PlatformIds.LauncherCustomLocal, StringComparison.OrdinalIgnoreCase);

    public bool HandlesGame(GameId gameId) => PlatformIds.IsCustomGameId(gameId);

    public IHoYoPlayClient CreateClient(LauncherConfig config, string language)
        => new CustomGameHoYoPlayClient(_store, config, language);

    public Task<Version?> GetLocalVersionAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        var record = _store.GetById(gameId.Id);
        string? exePath = record?.ExePath;
        if (string.IsNullOrWhiteSpace(exePath) && !string.IsNullOrWhiteSpace(installPath) && !string.IsNullOrWhiteSpace(record?.ExeFileName))
        {
            exePath = Path.Combine(installPath, record.ExeFileName);
        }
        return Task.FromResult(BasePlatformClient.ReadExeFileVersionOrFallback(exePath));
    }

    public Task<(Version? Latest, Version? Predownload)> GetLatestVersionAsync(GameId gameId, CancellationToken cancellationToken = default)
        => Task.FromResult<(Version?, Version?)>((null, null));

    public Task<string?> ResolveLaunchExePathAsync(GameId gameId, string installPath, CancellationToken cancellationToken = default)
    {
        var record = _store.GetById(gameId.Id);
        if (record is not null && File.Exists(record.ExePath))
        {
            return Task.FromResult<string?>(record.ExePath);
        }
        return Task.FromResult<string?>(null);
    }

    public Task<string?> ResolveLaunchArgumentsAsync(GameId gameId, CancellationToken cancellationToken = default)
    {
        var record = _store.GetById(gameId.Id);
        return Task.FromResult(record?.LaunchArguments);
    }

    private sealed class CustomGameHoYoPlayClient : BasePlatformClient
    {
        private readonly ICustomGameStore _store;

        public CustomGameHoYoPlayClient(ICustomGameStore store, LauncherConfig config, string language)
            : base(config, language)
        {
            _store = store;
        }

        public override Task<List<GameInfo>> GetGameInfoAsync(CancellationToken cancellationToken = default)
        {
            var records = _store.GetAll();
            var list = new List<GameInfo>(records.Count);
            foreach (var r in records)
            {
                string iconUrl = !string.IsNullOrWhiteSpace(r.IconPath) && File.Exists(r.IconPath)
                    ? r.IconPath
                    : "ms-appx:///Assets/Image/IconChallengeStarStarward.png";
                string bgUrl = !string.IsNullOrWhiteSpace(r.BackgroundPath) && File.Exists(r.BackgroundPath)
                    ? r.BackgroundPath
                    : "";

                list.Add(new GameInfo
                {
                    Id = r.Id,
                    GameBiz = PlatformIds.BizCustomLocal,
                    DisplayStatus = GameInfoDisplayStatus.LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE,
                    GameServerConfigs = [],
                    Display = new GameInfoDisplay
                    {
                        Language = Language,
                        Name = r.Name,
                        Title = r.Name,
                        Subtitle = r.ExeFileName,
                        Introduction = r.ExePath,
                        Icon = CreateImage(iconUrl),
                        Background = CreateImage(bgUrl),
                        Logo = CreateImage(""),
                        Thumbnail = CreateImage(bgUrl),
                        Shortcut = CreateImage(iconUrl),
                        WpfIcon = CreateImage(iconUrl),
                    },
                });
            }
            return Task.FromResult(list);
        }

        public override Task<List<GameBackgroundInfo>> GetGameBackgroundAsync(CancellationToken cancellationToken = default)
        {
            var records = _store.GetAll();
            var list = new List<GameBackgroundInfo>(records.Count);
            foreach (var r in records)
            {
                if (string.IsNullOrWhiteSpace(r.BackgroundPath) || !File.Exists(r.BackgroundPath))
                {
                    continue;
                }
                list.Add(new GameBackgroundInfo
                {
                    GameId = new GameId(r.Id, PlatformIds.BizCustomLocal),
                    Backgrounds =
                    [
                        new GameBackground
                        {
                            Id = $"custombg{r.Id.Replace("_", "")}",
                            Type = GameBackground.BACKGROUND_TYPE_UNSPECIFIED,
                            Background = CreateImage(r.BackgroundPath),
                            Icon = CreateImage(r.IconPath),
                        }
                    ],
                });
            }
            return Task.FromResult(list);
        }

        public override Task<List<GameConfig>> GetGameConfigAsync(IEnumerable<GameId>? gameIds = null, CancellationToken cancellationToken = default)
        {
            var filter = gameIds?.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var records = _store.GetAll();
            var list = new List<GameConfig>(records.Count);
            foreach (var r in records)
            {
                if (filter is not null && !filter.Contains(r.Id))
                {
                    continue;
                }
                list.Add(new GameConfig
                {
                    GameId = new GameId(r.Id, PlatformIds.BizCustomLocal),
                    ExeFileName = r.ExeFileName,
                    InstallationDir = r.InstallDirectory,
                    GameScreenshotDir = r.ScreenshotDirectory ?? "",
                    DefaultDownloadMode = DownloadMode.DOWNLOAD_MODE_FILE,
                });
            }
            return Task.FromResult(list);
        }
    }
}
