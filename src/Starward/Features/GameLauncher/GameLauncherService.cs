using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Features.GameSelector;
using Starward.Features.GameSetting;
using Starward.Features.Passport;
using Starward.Features.PlayTime;
using Starward.Features.ViewHost;
using Starward.GameInstall;
using Starward.GameInstall.HotUpdate;
using Starward.GameInstall.Model;
using Starward.Helpers;
using Starward.Platforms;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;

namespace Starward.Features.GameLauncher;

internal partial class GameLauncherService
{
    private readonly ILogger<GameLauncherService> _logger;

    private readonly HoYoPlayService _hoYoPlayService;

    private readonly GameConfigService _gameConfigService;

    private readonly PassportService _passportService;

    private readonly PlayTimeRecordService _playTimeRecorderService;

    private readonly GenshinHotUpdateService _genshinHotUpdateService;

    private readonly PlatformRegistry _platformRegistry;



    private readonly ConcurrentDictionary<GameId, CancellationTokenSource> _restartWatchers = new();


    public GameLauncherService(ILogger<GameLauncherService> logger,
                               HoYoPlayService hoYoPlayService,
                               PassportService passportService,
                               GameConfigService gameConfigService,
                               PlayTimeRecordService playTimeRecorderService,
                               GenshinHotUpdateService genshinHotUpdateService,
                               PlatformRegistry platformRegistry)
    {
        _logger = logger;
        _hoYoPlayService = hoYoPlayService;
        _gameConfigService = gameConfigService;
        _passportService = passportService;
        _playTimeRecorderService = playTimeRecorderService;
        _genshinHotUpdateService = genshinHotUpdateService;
        _platformRegistry = platformRegistry;
    }


    #region Install Path


    /// <summary>
    /// 游戏安装目录，为空时未找到
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public static string? GetGameInstallPath(GameId gameId)
    {
        GameEntry? entry = GameEntryService.GetFromId(gameId);
        if (string.IsNullOrWhiteSpace(entry?.InstallPath))
        {
            return null;
        }
        string path = GetFullPathIfRelativePath(entry.InstallPath);
        if (Directory.Exists(path))
        {
            return Path.GetFullPath(path);
        }
        else if (entry.Removable)
        {
            return path;
        }
        else
        {
            GameEntryService.SetInstallPathNull(gameId);
            return null;
        }
    }


    /// <summary>
    /// 游戏安装目录，为空时未找到
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="storageRemoved">可移动存储设备已移除</param>
    /// <returns></returns>
    public static string? GetGameInstallPath(GameId gameId, out bool storageRemoved)
    {
        storageRemoved = false;
        GameEntry? entry = GameEntryService.GetFromId(gameId);
        if (string.IsNullOrWhiteSpace(entry?.InstallPath))
        {
            return null;
        }
        string path = GetFullPathIfRelativePath(entry.InstallPath);
        if (Directory.Exists(path))
        {
            return path;
        }
        else if (entry.Removable)
        {
            storageRemoved = true;
            return path;
        }
        else
        {
            GameEntryService.SetInstallPathNull(gameId);
            return null;
        }
    }

    /// <summary>
    /// 修改游戏安装目录
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="path"></param>
    /// <returns></returns>
    public string? ChangeGameInstallPath(GameId gameId, string? path)
    {
        LauncherConfig? model = _hoYoPlayService.GetLauncherConfig(gameId);
        if (model is null)
        {
            throw new ArgumentNullException($"Cannot get LauncherConfig from GameId ({gameId}).");
        }
        if (Directory.Exists(path))
        {
            path = Path.GetFullPath(path);
            string relativePath = GetRelativePathIfInRemovableStorage(path, out bool removable);
            GameEntryService.SetInstallPath(gameId, model.Id, relativePath, removable);
            WeakReferenceMessenger.Default.Send(new PinGameIconMessage(gameId, model, true));
        }
        else
        {
            path = null;
            GameEntryService.SetInstallPath(gameId, model.Id, null, false);
        }
        return path;
    }


    /// <summary>
    /// 如果安装在可移动存储设备中，获取相对路径
    /// </summary>
    /// <param name="path"></param>
    /// <param name="removableStorage"></param>
    /// <returns></returns>
    public static string GetRelativePathIfInRemovableStorage(string path, out bool removableStorage)
    {
        removableStorage = DriveHelper.IsDeviceRemovableOrOnUSB(path);
        if (removableStorage && Path.GetPathRoot(AppConfig.StarwardExecutePath) == Path.GetPathRoot(path))
        {
            path = Path.GetRelativePath(Path.GetDirectoryName(AppConfig.ConfigPath)!, path);
        }
        return path;
    }


    /// <summary>
    /// 如果安装在可移动存储设备中，获取完整路径
    /// </summary>
    /// <param name="path"></param>
    /// <returns></returns>
    public static string GetFullPathIfRelativePath(string path)
    {
        if (Path.IsPathFullyQualified(path))
        {
            return Path.GetFullPath(path);
        }
        else
        {
            return Path.GetFullPath(path, Path.GetDirectoryName(AppConfig.ConfigPath)!);
        }
    }


    #endregion



    #region Game Version


    /// <summary>
    /// 本地游戏版本
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <returns></returns>
    public async Task<Version?> GetLocalGameVersionAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return null;
        }
        var (handled, platformVersion) = await _platformRegistry.TryGetLocalVersionAsync(gameId, installPath, cancellation);
        if (handled)
        {
            return platformVersion;
        }
        return (await GameConfigService.GetGameConfigIniAsync(installPath, cancellation))?.GameVersion;
    }


    /// <summary>
    /// 最新游戏版本
    /// </summary>
    /// <param name="gameBiz"></param>
    /// <returns></returns>
    public async Task<(Version? Latest, Version? Predownload)> GetLatestGameVersionAsync(GameId gameId, CancellationToken cancellation)
    {
        var (handled, platformLatest, platformPre) = await _platformRegistry.TryGetLatestVersionAsync(gameId, cancellation);
        if (handled)
        {
            return (platformLatest, platformPre);
        }
        LauncherConfig? launcher = _hoYoPlayService.GetLauncherConfig(gameId);
        GameConfig? config = await _hoYoPlayService.GetGameConfigAsync(gameId, cancellation);
        if (config is null)
        {
            throw new ArgumentOutOfRangeException($"Game config is null ({gameId.Id}, {gameId.GameBiz}).");
        }
        if (config.DefaultDownloadMode is DownloadMode.DOWNLOAD_MODE_FILE)
        {
            GamePackage? package = await _hoYoPlayService.GetGamePackageAsync(gameId, cancellation);
            _ = Version.TryParse(package?.Main.Major?.Version, out Version? latestVersion);
            _ = Version.TryParse(package?.PreDownload.Major?.Version, out Version? predownloadVersion);
            return (latestVersion, predownloadVersion);
        }
        else
        {
            GameBranch? gameBranch = await _hoYoPlayService.GetGameBranchAsync(gameId, cancellation);
            if (gameBranch is null)
            {
                throw new ArgumentOutOfRangeException($"Game branch is null ({gameId.Id}, {gameId.GameBiz}).");
            }
            if (launcher?.IsBeta is true)
            {
                await _hoYoPlayService.GetGameSophonChunkBuildAsync(gameId, gameBranch.Main, null, cancellation);
            }
            _ = Version.TryParse(gameBranch.Main.Tag, out Version? latestVersion);
            _ = Version.TryParse(gameBranch.PreDownload?.Tag, out Version? predownloadVersion);
            return (latestVersion, predownloadVersion);
        }
    }


    /// <summary>
    /// 检查预下载是否完成
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <returns></returns>
    public async Task<bool> CheckPreDownloadFinishedAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return false;
        }
        if (_platformRegistry.IsThirdPartyGame(gameId))
        {
            return await IsPlatformPredownloadCompleteAsync(gameId, installPath, cancellation);
        }
        var config = await GameConfigService.GetGameConfigIniAsync(installPath, cancellation);
        if (config is null)
        {
            return false;
        }
        (_, Version? pre) = await GetLatestGameVersionAsync(gameId, cancellation);
        AudioLanguage language = await _gameConfigService.GetAudioLanguageAsync(gameId, installPath, cancellation);
        return config.Settings.GetValueOrDefault("predownload") == $"{config.GameVersion},{pre},{language}";
    }


    /// <summary>
    /// 检查插件更新
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="installPath"></param>
    /// <param name="cancellation"></param>
    /// <returns></returns>
    public async Task<bool> CheckPluginUpdateAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return false;
        }
        GamePluginRelease? pluginRelease = await _hoYoPlayService.GetGamePluginAsync(gameId, cancellation);
        if (pluginRelease is null)
        {
            return false;
        }
        GameConfigIni? configIni = await GameConfigService.GetGameConfigIniAsync(installPath, cancellation);
        foreach (var item in pluginRelease.Plugins)
        {
            if (item.PluginPackage.Url.Contains("DXSETUP", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string key = $"plugin_{item.PluginId}_version";
            if (configIni?.Settings.GetValueOrDefault(key) == item.Version)
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(item.PluginPackage.Validation))
            {
                return true;
            }
            else if (!await GameResourceService.VerifyPluginAsync(installPath, item.PluginPackage, cancellation))
            {
                return true;
            }
        }
        return false;
    }



    public async Task<bool> CheckGenshinHotUpdateAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        if (gameId.GameBiz.Game is not GameBiz.hk4e || !AppConfig.GetEnableCutsceneManage(gameId))
        {
            return false;
        }
        var launcher = _hoYoPlayService.GetLauncherConfig(gameId);
        if (launcher is null || launcher.IsBeta)
        {
            return false;
        }
        installPath ??= GetGameInstallPath(gameId);
        if (string.IsNullOrWhiteSpace(installPath))
        {
            return false;
        }
        return await _genshinHotUpdateService.CheckUpdateAsync(gameId, installPath, cancellation);
    }



    #endregion



    #region Start Game


    /// <summary>
    /// 游戏进程名，带 .exe 扩展名
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public async Task<string> GetGameExeNameAsync(GameId gameId, CancellationToken cancellation)
    {
        string? name = GetGameExeName(gameId);
        if (string.IsNullOrWhiteSpace(name))
        {
            var config = await _hoYoPlayService.GetGameConfigAsync(gameId, cancellation);
            name = config?.ExeFileName;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            name = await _platformRegistry.TryGetGameExeNameAsync(gameId, cancellation);
        }
        return name ?? throw new ArgumentOutOfRangeException($"Unknown game ({gameId.Id}, {gameId.GameBiz}).");
    }


    /// <summary>
    /// 游戏进程名，带 .exe 扩展名
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public static string? GetGameExeName(GameId gameId)
    {
        if (GetPlatformExeName(gameId) is string platformExe) return platformExe;
        string? name = gameId.Id switch
        {
            GameId.bh3_cn or GameId.bh3_glb or GameId.bh3_os or GameId.bh3_kr or GameId.bh3_asia or GameId.bh3_jp => "BH3.exe",
            GameId.hk4e_cn or GameId.hk4e_bili => "YuanShen.exe",
            GameId.hk4e_global => "GenshinImpact.exe",
            GameId.hkrpg_cn or GameId.hkrpg_global or GameId.hkrpg_bili => "StarRail.exe",
            GameId.nap_cn or GameId.nap_global or GameId.nap_bili => "ZenlessZoneZero.exe",
            GameId.hyg_cn or GameId.hyg_global => "PetitPlanet.exe",
            _ => null,
        };
        return name;
    }


    /// <summary>
    /// 游戏进程文件是否存在
    /// </summary>
    /// <param name="biz"></param>
    /// <param name="installPath"></param>
    /// <returns></returns>
    public async Task<bool> IsGameExeExistsAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        installPath ??= GetGameInstallPath(gameId);
        if (!string.IsNullOrWhiteSpace(installPath))
        {
            var (handled, resolvedExe) = await _platformRegistry.TryResolveLaunchExePathAsync(gameId, installPath, cancellation);
            if (handled)
            {
                return !string.IsNullOrWhiteSpace(resolvedExe) && File.Exists(resolvedExe);
            }
            var exe = Path.Join(installPath, await GetGameExeNameAsync(gameId, cancellation));
            return File.Exists(exe);
        }
        return false;
    }


    /// <summary>
    /// 获取游戏进程
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public async Task<Process?> GetGameProcessAsync(GameId gameId, CancellationToken cancellation)
    {
        int currentSessionId = Process.GetCurrentProcess().SessionId;
        var name = (await GetGameExeNameAsync(gameId, cancellation)).Replace(".exe", "");
        var proc = Process.GetProcessesByName(name).Where(x => x.SessionId == currentSessionId && !IsProcessPending(x)).FirstOrDefault();
        if (proc is not null)
        {
            return proc;
        }
        if (_platformRegistry.IsThirdPartyGame(gameId))
        {
            return await FindPlatformProcessAsync(gameId, name, currentSessionId, cancellation);
        }
        return null;
    }


    /// <summary>
    /// 检测进程挂起
    /// </summary>
    /// <param name="process"></param>
    /// <returns></returns>
    public static bool IsProcessPending(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return false;
            }
            foreach (ProcessThread thread in process.Threads)
            {
                if (thread.ThreadState is not System.Diagnostics.ThreadState.Wait)
                {
                    return false;
                }
                else if (thread.WaitReason is not ThreadWaitReason.Suspended)
                {
                    return false;
                }
            }
            return true;
        }
        catch { }
        return true;
    }


    /// <summary>
    /// 启动游戏
    /// </summary>
    /// <returns></returns>
    public Task<Process?> StartGameAsync(GameId gameId, string? installPath = null, CancellationToken cancellation = default)
    {
        return StartGameInternalAsync(gameId, installPath, relaunchAttempt: 0, cancellation);
    }


    private async Task<Process?> StartGameInternalAsync(GameId gameId, string? installPath, int relaunchAttempt, CancellationToken cancellation)
    {
        const int ERROR_CANCELLED = 0x000004C7;
        string? launchInstallPath = installPath;
        string? patchScanInstallPath = !string.IsNullOrWhiteSpace(installPath) ? installPath : GetGameInstallPath(gameId);
        DateTime sessionStartUtc = DateTime.UtcNow;
        GameHotUpdateSnapshot hotUpdateSnapshot = GameHotUpdateSnapshot.Capture(gameId, patchScanInstallPath);
        try
        {
            if (await GetGameProcessAsync(gameId, cancellation) is Process existingProcess)
            {
                throw new Exception($"Game is running: {existingProcess.ProcessName}.exe ({existingProcess.Id}).");
            }
            void WatchPlatformProcess(int pid, string? mapping) =>
                AttachHotUpdateRestartWatcher(gameId, launchInstallPath, patchScanInstallPath, pid, sessionStartUtc, hotUpdateSnapshot, relaunchAttempt, mapping);

            if (await TryStartPlatformGameAsync(gameId, patchScanInstallPath, WatchPlatformProcess, cancellation) is Process launched)
            {
                return launched;
            }
            string? exe = null, verb = null;
            if (!RequiresLoginHost(gameId) && Directory.Exists(installPath))
            {
                var e = Path.Join(installPath, await GetGameExeNameAsync(gameId, cancellation));
                if (File.Exists(e))
                {
                    exe = e;
                    if (_platformRegistry.RequiresAdministrator(gameId))
                    {
                        verb = "runas";
                    }
                }
            }
            bool thirdPartyTool = false;
            if (string.IsNullOrWhiteSpace(exe) && AppConfig.GetEnableThirdPartyTool(gameId))
            {
                exe = GetThirdPartyToolPath(gameId);
                if (File.Exists(exe))
                {
                    thirdPartyTool = true;
                    verb = Path.GetExtension(exe) is ".exe" or ".bat" ? "runas" : "";
                }
                else
                {
                    exe = null;
                    SetThirdPartyToolPath(gameId, null);
                    _logger.LogWarning("Third party tool not found: {path}", exe);
                }
            }
            if (RequiresLoginHost(gameId) && !thirdPartyTool)
            {
                Process hosted = await StartWithLoginHostAsync(gameId, patchScanInstallPath, cancellation);
                WatchPlatformProcess(hosted.Id, null);
                return hosted;
            }
            if (string.IsNullOrWhiteSpace(exe))
            {
                (exe, verb) = await ResolvePlatformExecutableAsync(gameId, installPath, cancellation);
            }
            if (string.IsNullOrWhiteSpace(exe))
            {
                var folder = GetGameInstallPath(gameId);
                var name = await GetGameExeNameAsync(gameId, cancellation);
                exe = Path.Join(folder, name);
                verb = "runas";
                if (!File.Exists(exe))
                {
                    _logger.LogWarning("Game exe not found: {path}", exe);
                    throw new FileNotFoundException("Game exe not found", name);
                }
            }

            CancellationToken token = CancellationTokenSource.CreateLinkedTokenSource(cancellation, new CancellationTokenSource(3000).Token).Token;
            var sb = await BuildPlatformArgumentsAsync(gameId, installPath, token);
            if (!_platformRegistry.IsThirdPartyGame(gameId))
            {
                await AppendDX12Async(sb, gameId, token);
                await AppendLoginAuthTicketAsync(sb, gameId, token);
                SetGenshinEnableHDR(gameId);
            }
            string arg = sb.ToString();

            if (!thirdPartyTool && AppConfig.StartGameWithCMD)
            {
                arg = $"""/c start "" /d "{Path.GetDirectoryName(exe)}" "{exe}" {arg}""";
                exe = "cmd.exe";
            }
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arg,
                UseShellExecute = true,
                Verb = verb,
                WorkingDirectory = Path.GetDirectoryName(exe),
            };
            Process? process = Process.Start(info);
            if (process != null)
            {
                if (thirdPartyTool || AppConfig.StartGameWithCMD)
                {
                    Process? tracked = await _playTimeRecorderService.StartProcessToLogAsync(gameId);
                    if (tracked is not null)
                    {
                        AttachHotUpdateRestartWatcher(gameId, launchInstallPath, patchScanInstallPath, tracked.Id, sessionStartUtc, hotUpdateSnapshot, relaunchAttempt);
                    }
                    return tracked;
                }
                else
                {
                    await _playTimeRecorderService.StartProcessToLogAsync(gameId, process.Id);
                    AttachHotUpdateRestartWatcher(gameId, launchInstallPath, patchScanInstallPath, process.Id, sessionStartUtc, hotUpdateSnapshot, relaunchAttempt);
                    return process;
                }
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
        {
            // Operation canceled
            _logger.LogInformation("Start game operation canceled.");
        }
        return null;
    }


    private void AttachHotUpdateRestartWatcher(
        GameId gameId,
        string? launchInstallPath,
        string? patchScanInstallPath,
        int initialPid,
        DateTime sessionStartUtc,
        GameHotUpdateSnapshot snapshot,
        int relaunchAttempt,
        string? lifetimeMapping = null)
    {
        var cts = new CancellationTokenSource();
        if (_restartWatchers.TryGetValue(gameId, out var existing))
        {
            try { existing.Cancel(); } catch { }
            try { existing.Dispose(); } catch { }
        }
        _restartWatchers[gameId] = cts;

        _ = Task.Run(() => WatchGameLifecycleForRestartAsync(gameId, launchInstallPath, patchScanInstallPath, initialPid, sessionStartUtc, snapshot, relaunchAttempt, lifetimeMapping, cts.Token));
    }


    private async Task WatchGameLifecycleForRestartAsync(
        GameId gameId,
        string? launchInstallPath,
        string? patchScanInstallPath,
        int initialPid,
        DateTime sessionStartUtc,
        GameHotUpdateSnapshot snapshot,
        int relaunchAttempt,
        string? lifetimeMapping,
        CancellationToken ct)
    {
        const int maxAutoRelaunchAttempts = 2;
        TimeSpan selfRestartWindow = TimeSpan.FromSeconds(4);
        TimeSpan hotUpdateRecencyWindow = TimeSpan.FromSeconds(90);
        var seenPids = new HashSet<int> { initialPid };
        int currentPid = initialPid;
        DateTime currentStartUtc = sessionStartUtc;
        GameHotUpdateSnapshot currentSnapshot = snapshot;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int? exitCode = await WaitForProcessExitAsync(currentPid, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                DateTime exitUtc = DateTime.UtcNow;
                _logger.LogInformation("Game {Biz} (PID: {Pid}) exited (ExitCode: {ExitCode}).", gameId.GameBiz, currentPid, exitCode?.ToString() ?? "unavailable");

                // Phase 1: check if the game restarted itself (spawning a replacement process).
                Process? replacement = await WaitForReplacementGameProcessAsync(gameId, seenPids, selfRestartWindow, ct).ConfigureAwait(false);
                if (replacement is not null)
                {
                    seenPids.Add(replacement.Id);
                    _logger.LogInformation("Detected restarted game process for {Biz} (Old PID: {OldPid} -> New PID: {NewPid}).", gameId.GameBiz, currentPid, replacement.Id);
                    await _playTimeRecorderService.StartProcessToLogAsync(gameId, replacement.Id, lifetimeMapping).ConfigureAwait(false);
                    WeakReferenceMessenger.Default.Send(new GameProcessRestartedMessage(gameId, replacement));
                    currentPid = replacement.Id;
                    currentStartUtc = DateTime.UtcNow;
                    currentSnapshot = GameHotUpdateSnapshot.Capture(gameId, patchScanInstallPath);
                    continue;
                }

                // Phase 2: if no self-restarted process appeared after a clean exit immediately following
                // an in-game hot-update write, automatically relaunch through Starward's native launch path.
                if (relaunchAttempt < maxAutoRelaunchAttempts
                    && GameHotUpdateSnapshot.IsEligibleForHotUpdateRelaunch(exitCode)
                    && currentSnapshot.TryDetectHotUpdateBeforeExit(currentStartUtc, exitUtc, hotUpdateRecencyWindow, out string? changedFile))
                {
                    _logger.LogInformation(
                        "In-game hot-update detected for {Biz} (updated file: {ChangedFile}); relaunching game (attempt {Attempt}/{Max}).",
                        gameId.GameBiz,
                        changedFile,
                        relaunchAttempt + 1,
                        maxAutoRelaunchAttempts);

                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    // Re-check in case the game spawned its own replacement late.
                    if (await GetGameProcessAsync(gameId, ct).ConfigureAwait(false) is Process lateReplacement && !seenPids.Contains(lateReplacement.Id))
                    {
                        seenPids.Add(lateReplacement.Id);
                        await _playTimeRecorderService.StartProcessToLogAsync(gameId, lateReplacement.Id, lifetimeMapping).ConfigureAwait(false);
                        WeakReferenceMessenger.Default.Send(new GameProcessRestartedMessage(gameId, lateReplacement));
                        currentPid = lateReplacement.Id;
                        currentStartUtc = DateTime.UtcNow;
                        currentSnapshot = GameHotUpdateSnapshot.Capture(gameId, patchScanInstallPath);
                        continue;
                    }

                    Process? relaunched = await StartGameInternalAsync(gameId, launchInstallPath, relaunchAttempt + 1, CancellationToken.None).ConfigureAwait(false);
                    if (relaunched is not null)
                    {
                        WeakReferenceMessenger.Default.Send(new GameProcessRestartedMessage(gameId, relaunched));
                    }
                }

                return;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer launch for the same game.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Hot-update restart watcher failed for {Biz} (PID: {Pid}).", gameId.GameBiz, currentPid);
        }
    }


    private static async Task<int?> WaitForProcessExitAsync(int pid, CancellationToken ct)
    {
        try
        {
            using var watched = Process.GetProcessById(pid);
            await watched.WaitForExitAsync(ct).ConfigureAwait(false);
            try { return watched.ExitCode; } catch { return null; }
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            // Elevated game process when Starward is non-admin: poll until the PID disappears.
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var probe = Process.GetProcessById(pid);
                    if (probe.HasExited)
                    {
                        return null;
                    }
                }
                catch (ArgumentException)
                {
                    return null;
                }
                catch (Win32Exception)
                {
                    // Still running with higher privilege.
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            return null;
        }
    }


    private async Task<Process?> WaitForReplacementGameProcessAsync(GameId gameId, HashSet<int> seenPids, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && !ct.IsCancellationRequested)
        {
            try
            {
                if (await GetGameProcessAsync(gameId, ct).ConfigureAwait(false) is Process candidate && !seenPids.Contains(candidate.Id))
                {
                    return candidate;
                }
            }
            catch { }
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
        return null;
    }


    private async Task AppendDX12Async(StringBuilder sb, GameId gameId, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
        {
            return;
        }
        try
        {
            var gameConfig = await _hoYoPlayService.GetGameConfigAsync(gameId, cancellation, softTimeoutOverrite: TimeSpan.FromSeconds(2));
            if (gameConfig?.EnableDxSwitch is true)
            {
                var dxConfig = await _hoYoPlayService.GetDXConfigAsync(gameId, GPUInfoHelper.GetGPUInfos(), cancellation, softTimeoutOverrite: TimeSpan.FromSeconds(2));
                if (dxConfig?.EnableDXSwitch is true)
                {
                    sb.Append(' ');
                    bool? enable = AppConfig.GetEnableDX12(gameId);
                    if (dxConfig.AutoMode && enable.HasValue)
                    {
                        sb.Append(enable.Value ? dxConfig.CmdArgs : dxConfig.DX11CmdArgs);
                    }
                    else if (enable.HasValue)
                    {
                        sb.Append(enable.Value ? dxConfig.CmdArgs : dxConfig.DX11CmdArgs);
                    }
                    else
                    {
                        sb.Append(dxConfig.UseDX12ByDefault ? dxConfig.CmdArgs : dxConfig.DX11CmdArgs);
                    }
                }
            }
        }
        catch { }
    }


    private async Task AppendLoginAuthTicketAsync(StringBuilder sb, GameId gameId, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
        {
            return;
        }
        try
        {
            if (AppConfig.AuthLoginGameByPassportAccount)
            {
                string? ticket = await _passportService.CreateAuthTicketAsync(gameId, cancellation);
                if (!string.IsNullOrWhiteSpace(ticket))
                {
                    sb.Append($" login_auth_ticket={ticket}");
                    if (AppConfig.IsAppInRemovableStorage)
                    {
                        sb.Append(" login_storage_type=session");
                    }
                    else
                    {
                        sb.Append(" login_storage_type=local");
                    }
                    if (gameId.GameBiz.IsGlobalServer())
                    {
                        sb.Append(" login_third_party=email");
                    }
                }
            }
        }
        catch { }
    }


    private void SetGenshinEnableHDR(GameId gameId)
    {
        if (gameId.GameBiz.Game is GameBiz.hk4e)
        {
            GameSettingService.SetGenshinEnableHDR(gameId.GameBiz, AppConfig.EnableGenshinHDR);
        }
    }


    #endregion



    #region Third Party Tool


    /// <summary>
    /// 获取第三方工具路径
    /// </summary>
    /// <param name="gameId"></param>
    /// <returns></returns>
    public static string? GetThirdPartyToolPath(GameId gameId)
    {
        string? path = AppConfig.GetThirdPartyToolPath(gameId);
        if (!string.IsNullOrWhiteSpace(path))
        {
            path = GetFullPathIfRelativePath(path);
        }
        if (File.Exists(path))
        {
            return path;
        }
        else
        {
            AppConfig.SetThirdPartyToolPath(gameId, null);
            return null;
        }
    }


    /// <summary>
    /// 设置第三方工具路径
    /// </summary>
    /// <param name="gameId"></param>
    /// <param name="path"></param>
    /// <returns></returns>
    public static string? SetThirdPartyToolPath(GameId gameId, string? path)
    {
        if (File.Exists(path))
        {
            path = Path.GetFullPath(path);
            string relativePath = GetRelativePathIfInRemovableStorage(path, out bool removable);
            AppConfig.SetThirdPartyToolPath(gameId, relativePath);
        }
        else
        {
            path = null;
            AppConfig.SetThirdPartyToolPath(gameId, null);
        }
        return path;
    }


    #endregion



    #region Free Planet Clip Cursor


    private static SemaphoreSlim _planetClipCursorSemaphoreSlim = new(1, 1);


    public static bool AutoFreePlanetClipCursor { get; set; } = AppConfig.FreePlanetClipCursor;


    public static async void FreePlanetClipCursor()
    {
        if (!_planetClipCursorSemaphoreSlim.Wait(0))
        {
            return;
        }
        try
        {
            var ps = Process.GetProcessesByName("PetitPlanet");
            if (ps.Length is 0)
            {
                return;
            }
            var p = ps[0];
            while (AutoFreePlanetClipCursor && !p.HasExited)
            {
                if (User32.GetForegroundWindow() == p.MainWindowHandle && User32.GetClipCursor(out var rect))
                {
                    if (rect.Width > 0 && rect.Height > 0)
                    {
                        User32.ClipCursor(null);
                    }
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }
        finally
        {
            _planetClipCursorSemaphoreSlim.Release();
        }
    }



    #endregion



}
