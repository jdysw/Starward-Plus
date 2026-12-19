using Microsoft.Extensions.Logging;
using Starward.Core.HoYoPlay;
using Starward.Platforms;
using Starward.Platforms.Neverness;
using Starward.Platforms.SilverPalace;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.GameLauncher;

internal partial class GameLauncherService
{
    private static string? GetPlatformExeName(GameId gameId)
    {
        // CLI and protocol entry points do not initialize the GUI launcher selection.
        if (gameId == PlatformIds.SilverPalaceCN) return SilverPalacePlatformProvider.ExeFileName;
        if (gameId == PlatformIds.NevernessCN) return NevernessPlatformProvider.ExeFileName;
        return null;
    }

    private async Task<bool> IsPlatformPredownloadCompleteAsync(GameId gameId, string? installPath, CancellationToken cancellation)
    {
        (_, Version? preVer) = await GetLatestGameVersionAsync(gameId, cancellation);
        Version? finishedPre = Starward.Platforms.Install.PlatformInstallRunner.ReadPredownloadVersionMarker(installPath);
        return preVer is not null && finishedPre is not null && finishedPre >= preVer;
    }

    private async Task<Process?> FindPlatformProcessAsync(GameId gameId, string name, int currentSessionId, CancellationToken cancellation)
    {
        Process? proc;
        var folder = GetGameInstallPath(gameId);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var (handled, resolvedExe) = await _platformRegistry.TryResolveLaunchExePathAsync(gameId, folder, cancellation);
            if (handled && !string.IsNullOrWhiteSpace(resolvedExe))
            {
                string altName = Path.GetFileNameWithoutExtension(resolvedExe);
                if (!string.Equals(altName, name, StringComparison.OrdinalIgnoreCase))
                {
                    proc = Process.GetProcessesByName(altName).Where(x => x.SessionId == currentSessionId && !IsProcessPending(x)).FirstOrDefault();
                    if (proc is not null)
                    {
                        return proc;
                    }
                }
            }
        }
        foreach (string fallbackName in _platformRegistry.GetFallbackProcessNames(gameId))
        {
            proc = Process.GetProcessesByName(fallbackName).Where(x => x.SessionId == currentSessionId && !IsProcessPending(x)).FirstOrDefault();
            if (proc is not null)
            {
                return proc;
            }
        }
        return null;
    }

    private async Task<Process?> TryStartPlatformGameAsync(GameId gameId, string? installPath, CancellationToken cancellation)
    {
        // Native Silver Palace direct launch (ported from WGecy/SilverPalaceQuickLaunch).
        // Used by default for Silver Palace, and also seamlessly handles legacy configs pointing to SilverPalaceQuickLaunch.exe.
        if (gameId == PlatformIds.SilverPalaceCN)
        {
            bool useCustomThirdPartyTool = AppConfig.GetEnableThirdPartyTool(gameId)
                && AppConfig.GetThirdPartyToolPath(gameId) is string configuredTool
                && !string.IsNullOrWhiteSpace(configuredTool)
                && !string.Equals(Path.GetFileName(configuredTool), "SilverPalaceQuickLaunch.exe", StringComparison.OrdinalIgnoreCase);
            if (!useCustomThirdPartyTool)
            {
                string shipping = SilverPalacePlatformProvider.FindShippingExecutable(installPath ?? GetGameInstallPath(gameId))
                    ?? throw new InvalidOperationException("未找到白银之城 Shipping 客户端，请检查游戏安装目录。");
                cancellation.ThrowIfCancellationRequested();
                string? deviceUdid = AppConfig.SilverPalaceDeviceUdid;
                if (!SilverPalaceQuickLauncher.IsValidDeviceUdid(deviceUdid))
                {
                    deviceUdid = SilverPalaceQuickLauncher.GenerateDeviceUdid();
                    AppConfig.SilverPalaceDeviceUdid = deviceUdid;
                }
                var session = SilverPalaceQuickLauncher.CreateSession(shipping, deviceUdid!, AppConfig.GetStartArgument(gameId));
                try
                {
                    Process game = session.StartProcess();
                    session.AttachLifetime(game.Id, _logger);
                    _logger.LogInformation("Started Silver Palace (PID: {Pid}).", game.Id);
                    await _playTimeRecorderService.StartProcessToLogAsync(gameId, game.Id, session.SectionName);
                    return game;
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }
        }
        return null;
    }

    private async Task<(string? Exe, string? Verb)> ResolvePlatformExecutableAsync(GameId gameId, string? installPath, CancellationToken cancellation)
    {
        var folder = !string.IsNullOrWhiteSpace(installPath) ? installPath : GetGameInstallPath(gameId);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var (handled, resolvedExe) = await _platformRegistry.TryResolveLaunchExePathAsync(gameId, folder, cancellation);
            if (handled && !string.IsNullOrWhiteSpace(resolvedExe) && File.Exists(resolvedExe))
            {
                return (resolvedExe, _platformRegistry.RequiresAdministrator(gameId) ? "runas" : "");
            }
        }
        return (null, null);
    }

    private async Task<StringBuilder> BuildPlatformArgumentsAsync(GameId gameId, string? installPath, CancellationToken token)
    {
        var sb = new StringBuilder();
        string? platformArgs = await _platformRegistry.TryResolveLaunchArgumentsAsync(gameId, token);
        if (!string.IsNullOrWhiteSpace(platformArgs))
        {
            sb.Append(platformArgs.Trim());
            sb.Append(' ');
        }
        sb.Append(AppConfig.GetStartArgument(gameId)?.Trim());
        return sb;
    }
}
