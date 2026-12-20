﻿using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Starward.Core.HoYoPlay;
using Starward.Features.ViewHost;
using Starward.Helpers;
using Starward.Platforms;
using Starward.Platforms.Neverness;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;

namespace Starward.Features.GameLauncher;

internal partial class GameLauncherService
{
    private NevernessNativeGameHost? _nevernessNativeHost;

    private static bool RequiresLoginHost(GameId gameId) => gameId == PlatformIds.NevernessCN;

    private async Task<Process> StartWithLoginHostAsync(GameId gameId, string? installPath, CancellationToken cancellation)
    {
        string? targetInstallPath = string.IsNullOrWhiteSpace(installPath) ? GetGameInstallPath(gameId) : installPath;
        if (AppConfig.NevernessUseNativeLaunch)
        {
            try
            {
                Interlocked.Exchange(ref _nevernessNativeHost, null)?.Dispose();
                var (nativeHost, gameProcess) = await NevernessNativeGameHost.StartAsync(
                    targetInstallPath,
                    AppConfig.GetStartArgument(gameId),
                    ShowNevernessLoginDialogAsync,
                    reason => FallbackNevernessToOfficialHostAsync(gameId, targetInstallPath, reason),
                    _logger,
                    cancellation);
                Interlocked.Exchange(ref _nevernessNativeHost, nativeHost)?.Dispose();
                _logger.LogInformation("Started Neverness CN directly via native SDK host (PID: {Pid}).", gameProcess.Id);
                await _playTimeRecorderService.StartProcessToLogAsync(gameId, gameProcess.Id);
                return gameProcess;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (FileNotFoundException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Neverness native CN launch failed; falling back to official NTEGame.exe login host.");
            }
        }
        return await StartNevernessViaOfficialHostAsync(gameId, targetInstallPath, cancellation);
    }

    private async Task ShowNevernessLoginDialogAsync(NevernessLoginSession session, CancellationToken cancellationToken)
    {
        var window = MainWindow.Current;
        if (window is null)
        {
            _logger.LogWarning("Cannot show Neverness login dialog because MainWindow.Current is unavailable.");
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = window.DispatcherQueue.TryEnqueue(async () =>
        {
            OverlappedPresenter? presenter = window.AppWindow?.Presenter as OverlappedPresenter;
            bool previousTopMost = presenter?.IsAlwaysOnTop ?? false;
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }
                if (presenter is not null)
                {
                    presenter.IsAlwaysOnTop = true;
                }
                window.Show();
                window.Activate();
                User32.ShowWindow(window.WindowHandle, ShowWindowCommand.SW_RESTORE);
                User32.BringWindowToTop(window.WindowHandle);
                User32.SetForegroundWindow(window.WindowHandle);
                var xamlRoot = window.Content?.XamlRoot;
                if (xamlRoot is null)
                {
                    _logger.LogWarning("Cannot show Neverness login dialog because MainWindow XamlRoot is unavailable.");
                    tcs.TrySetResult();
                    return;
                }
                var dialog = new NevernessLoginDialog(session, cancellationToken)
                {
                    XamlRoot = xamlRoot,
                };
                await dialog.ShowAsync();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to show Neverness login dialog.");
                tcs.TrySetException(ex);
            }
            finally
            {
                if (presenter is not null)
                {
                    presenter.IsAlwaysOnTop = previousTopMost;
                }
                if (AppConfig.StartGameAction is StartGameAction.Hide)
                {
                    window.Hide();
                }
                else if (AppConfig.StartGameAction is StartGameAction.Minimize)
                {
                    window.Minimize();
                }
                try
                {
                    if (await GetGameProcessAsync(PlatformIds.NevernessCN, CancellationToken.None) is Process game && game.MainWindowHandle != nint.Zero)
                    {
                        User32.SetForegroundWindow(game.MainWindowHandle);
                    }
                }
                catch { }
            }
        });

        if (!enqueued)
        {
            _logger.LogWarning("Failed to enqueue Neverness login dialog on UI thread.");
            return;
        }

        await tcs.Task.ConfigureAwait(false);
    }


    private async Task<Process> StartNevernessViaOfficialHostAsync(GameId gameId, string? targetInstallPath, CancellationToken cancellation)
    {
        var preflight = NevernessLaunchHelper.InspectAndBuildHostStartInfo(targetInstallPath, _logger);
        cancellation.ThrowIfCancellationRequested();
        bool hostAlreadyRunning = NevernessLaunchHelper.IsLoginHostRunningInCurrentSession();
        // The host may forward /autoplay to an existing instance and exit.
        // Only the stabilized HTGame process should be returned to the UI and playtime recorder.
        using var host = Process.Start(preflight.StartInfo);
        var fallbackNames = _platformRegistry.GetFallbackProcessNames(gameId);
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(90))
        {
            await Task.Delay(500, cancellation);
            if (await GetGameProcessAsync(gameId, cancellation) is Process detected)
            {
                Process? stabilized = await NevernessLaunchHelper.StabilizeGameProcessAsync(
                    detected,
                    fallbackNames,
                    cancellation,
                    _logger);
                if (stabilized is not null)
                {
                    _logger.LogInformation("Neverness login host started stable game PID {Pid}.", stabilized.Id);
                    await _playTimeRecorderService.StartProcessToLogAsync(gameId, stabilized.Id);
                    return stabilized;
                }
                continue;
            }
            if (!hostAlreadyRunning && host is not null)
            {
                try
                {
                    if (host.HasExited && host.ExitCode != 0 && !NevernessLaunchHelper.IsLoginHostRunningInCurrentSession())
                    {
                        throw new InvalidOperationException($"异环国服登录组件异常退出（退出码：{host.ExitCode}），请检查官方启动器状态或修复游戏。");
                    }
                }
                catch (Win32Exception) { }
            }
        }
        throw new TimeoutException("异环登录组件启动后未检测到游戏，请检查官方启动器中的更新或提示。");
    }


    private async Task FallbackNevernessToOfficialHostAsync(GameId gameId, string? targetInstallPath, string reason)
    {
        try
        {
            _logger.LogWarning("Falling back to Neverness official login host. Reason: {Reason}", reason);
            Interlocked.Exchange(ref _nevernessNativeHost, null)?.Dispose();
            await StartNevernessViaOfficialHostAsync(gameId, targetInstallPath, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Automatic fallback to Neverness official login host failed.");
        }
    }
}
