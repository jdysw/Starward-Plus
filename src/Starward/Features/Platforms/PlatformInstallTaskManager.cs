using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Starward.Core.HoYoPlay;
using Starward.Features.GameInstall;
using Starward.Features.GameLauncher;
using Starward.Features.GameSelector;
using Starward.GameInstall;
using Starward.Platforms;
using Starward.Platforms.Install;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.Platforms;

/// <summary>
/// Manages non-blocking background install/update/repair/pre-download tasks for third-party platforms,
/// exposing native <see cref="GameInstallProgress"/> state so Starward's bottom-right StartGameButton
/// and PreDownloadButton render progress, speed, ETA, and pause/resume identically to upstream miHoYo games.
/// </summary>
internal sealed partial class PlatformInstallTaskManager : IPlatformInstallTasks
{
    private readonly PlatformRegistry _registry;
    private readonly PlatformInstallRunner _runner;
    private readonly ILogger<PlatformInstallTaskManager> _logger;
    private readonly ConcurrentDictionary<GameId, ManagedTask> _tasks = new();

    private sealed class ManagedTask
    {
        public required GameInstallProgress Progress { get; init; }
        public CancellationTokenSource? Cts { get; set; }
        public bool StopRequested { get; set; }
    }

    public PlatformInstallTaskManager(
        PlatformRegistry registry,
        PlatformInstallRunner runner,
        ILogger<PlatformInstallTaskManager> logger)
    {
        _registry = registry;
        _runner = runner;
        _logger = logger;
    }

    public bool IsThirdPartyGame(GameId gameId) => _registry.IsThirdPartyGame(gameId);

    public GameInstallProgress? GetTask(GameId gameId)
    {
        return _tasks.TryGetValue(gameId, out var managed) ? managed.Progress : null;
    }

    public Task<GameInstallProgress?> StartOrContinueAsync(
        GameInstallOperation operation,
        GameId gameId,
        string installPath,
        LauncherConfig launcher)
    {
        if (_registry.ResolveByGameId(gameId) is not IPlatformInstallableProvider installable)
        {
            throw new NotSupportedException("该游戏暂未接入官方自动下载协议，请点击「定位游戏」选择本地目录。");
        }

        if (_tasks.TryGetValue(gameId, out var existing) && existing.Progress.State is RunnerState.Running)
        {
            return Task.FromResult<GameInstallProgress?>(existing.Progress);
        }

        var progress = new GameInstallProgress
        {
            LauncherConfig = launcher,
            GameId = gameId,
            InstallPath = installPath,
            Operation = operation,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            CurrentStep = 1,
            TotalStep = 1,
            Step = RunnerStep.Pending,
            State = RunnerState.Running,
            ProgressDisplay = ProgressDisplay.Progress,
            PercentProgress = 0,
        };

        var cts = new CancellationTokenSource();
        var managed = new ManagedTask
        {
            Progress = progress,
            Cts = cts,
        };
        _tasks[gameId] = managed;

        _ = Task.Run(() => RunTaskAsync(managed, installable, operation, gameId, installPath, cts.Token));
        return Task.FromResult<GameInstallProgress?>(progress);
    }

    public GameInstallProgress PauseTask(GameInstallProgress task)
    {
        if (_tasks.TryGetValue(task.GameId, out var managed))
        {
            managed.StopRequested = false;
            managed.Progress.State = RunnerState.Paused;
            managed.Progress.NetworkDownloadSpeed = 0;
            managed.Progress.RemainTimeSeconds = 0;
            try { managed.Cts?.Cancel(); } catch { }
            return managed.Progress;
        }
        task.State = RunnerState.Paused;
        task.NetworkDownloadSpeed = 0;
        task.RemainTimeSeconds = 0;
        return task;
    }

    public GameInstallProgress StopTask(GameInstallProgress task)
    {
        if (_tasks.TryGetValue(task.GameId, out var managed))
        {
            managed.StopRequested = true;
            managed.Progress.State = RunnerState.Stop;
            managed.Progress.NetworkDownloadSpeed = 0;
            managed.Progress.RemainTimeSeconds = 0;
            try { managed.Cts?.Cancel(); } catch { }
            _tasks.TryRemove(task.GameId, out _);
            return managed.Progress;
        }
        task.State = RunnerState.Stop;
        return task;
    }
}
