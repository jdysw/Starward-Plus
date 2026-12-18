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
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.Platforms;

/// <summary>
/// Manages non-blocking background install/update/repair/pre-download tasks for third-party platforms,
/// exposing native <see cref="GameInstallProgress"/> state so Starward's bottom-right StartGameButton
/// and PreDownloadButton render progress, speed, ETA, and pause/resume identically to upstream miHoYo games.
/// </summary>
internal sealed class PlatformInstallTaskManager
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

    private async Task RunTaskAsync(
        ManagedTask managed,
        IPlatformInstallableProvider installable,
        GameInstallOperation operation,
        GameId gameId,
        string installPath,
        CancellationToken ct)
    {
        var p = managed.Progress;
        try
        {
            string? localVer = null;
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                var (_, v) = await _registry.TryGetLocalVersionAsync(gameId, installPath, ct).ConfigureAwait(false);
                localVer = v?.ToString();
            }

            bool isPredownload = operation is GameInstallOperation.Predownload;
            var plan = isPredownload
                ? await installable.BuildPredownloadPlanAsync(gameId, localVer, ct).ConfigureAwait(false)
                : await installable.BuildInstallPlanAsync(gameId, localVer, ct).ConfigureAwait(false);

            if (plan is null || plan.Items.Count == 0)
            {
                throw new InvalidOperationException(isPredownload
                    ? "当前暂无可用的官方预下载资源清单。"
                    : "官方接口未返回可下载的资源清单，请稍后重试。");
            }

            bool forceFullVerify = operation is GameInstallOperation.Repair;
            var baseline = forceFullVerify ? null : installable.TryReadLocalManifest(gameId, installPath);

            var reporter = new Progress<PlatformInstallProgress>(update =>
            {
                p.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                p.PercentProgress = Math.Clamp(update.Percent / 100.0, 0, 1);

                switch (update.Phase)
                {
                    case PlatformInstallPhase.Preparing:
                        p.Step = RunnerStep.Pending;
                        p.ProgressDisplay = ProgressDisplay.None;
                        break;

                    case PlatformInstallPhase.Verifying:
                        p.Step = RunnerStep.Verifying;
                        p.ProgressDisplay = ProgressDisplay.StorageBytes | ProgressDisplay.Progress;
                        p.StorageTotalBytes = update.TotalBytes;
                        p.StorageFinishedBytes = update.CompletedBytes;
                        p.NetworkDownloadSpeed = 0;
                        p.RemainTimeSeconds = 0;
                        break;

                    case PlatformInstallPhase.Downloading:
                        p.Step = RunnerStep.Downloading;
                        p.ProgressDisplay = ProgressDisplay.NetworkBytes | ProgressDisplay.NetworkSpeed | ProgressDisplay.Progress;
                        p.NetworkTotalBytes = update.TotalBytes;
                        p.NetworkFinishedBytes = update.CompletedBytes;
                        long speed = (long)Math.Max(0, update.BytesPerSecond);
                        p.NetworkDownloadSpeed = speed;
                        long remaining = Math.Max(0, update.TotalBytes - update.CompletedBytes);
                        p.RemainTimeSeconds = speed > 0 ? remaining / speed : 0;
                        break;

                    case PlatformInstallPhase.Extracting:
                        p.Step = RunnerStep.Decompressing;
                        p.ProgressDisplay = ProgressDisplay.StorageBytes | ProgressDisplay.Progress;
                        p.StorageTotalBytes = update.TotalBytes;
                        p.StorageFinishedBytes = update.CompletedBytes;
                        p.NetworkDownloadSpeed = 0;
                        p.RemainTimeSeconds = 0;
                        break;
                }
            });

            await _runner.ExecuteAsync(
                plan,
                installPath,
                reporter,
                maxConcurrency: 4,
                cancellationToken: ct,
                forceFullMd5Verify: forceFullVerify,
                baselineManifest: baseline).ConfigureAwait(false);

            // Persist install path and notify launcher UI
            if (!isPredownload)
            {
                string relativePath = GameLauncherService.GetRelativePathIfInRemovableStorage(installPath, out bool removable);
                GameEntryService.SetInstallPath(gameId, PlatformIds.LauncherMultiPlatform, relativePath, removable);
                if (LauncherConfigModel.FromId(PlatformIds.LauncherMultiPlatform) is LauncherConfigModel lm)
                {
                    WeakReferenceMessenger.Default.Send(new PinGameIconMessage(gameId, lm, true));
                }
                WeakReferenceMessenger.Default.Send(new GameInstallPathChangedMessage());
            }

            p.PercentProgress = 1;
            p.NetworkDownloadSpeed = 0;
            p.RemainTimeSeconds = 0;
            p.State = RunnerState.Finish;
            _tasks.TryRemove(gameId, out _);
        }
        catch (OperationCanceledException)
        {
            p.NetworkDownloadSpeed = 0;
            p.RemainTimeSeconds = 0;
            p.State = managed.StopRequested ? RunnerState.Stop : RunnerState.Paused;
            if (managed.StopRequested)
            {
                _tasks.TryRemove(gameId, out _);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Third-party platform install task failed ({GameId}, {Operation})", gameId, operation);
            p.NetworkDownloadSpeed = 0;
            p.RemainTimeSeconds = 0;
            p.ErrorMessage = ex.Message;
            p.State = RunnerState.Error;
        }
        finally
        {
            managed.Cts?.Dispose();
            managed.Cts = null;
        }
    }
}
