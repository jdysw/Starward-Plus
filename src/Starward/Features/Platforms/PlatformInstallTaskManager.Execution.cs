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

internal sealed partial class PlatformInstallTaskManager
{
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
