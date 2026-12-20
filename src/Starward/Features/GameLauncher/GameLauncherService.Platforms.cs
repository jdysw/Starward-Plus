using Microsoft.Extensions.Logging;
using Starward.Core.HoYoPlay;
using Starward.Platforms;
using Starward.Platforms.Neverness;
using Starward.Platforms.SilverPalace;
using Starward.Platforms.Kuro;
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

    private async Task<Process?> TryStartPlatformGameAsync(GameId gameId, string? installPath, Action<int, string?> watchProcess, CancellationToken cancellation)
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
                string shipping = SilverPalacePlatformProvider.FindShippingExecutable(installPath)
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
                    watchProcess(game.Id, session.SectionName);
                    return game;
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }
        }
        // Native Arknights: Endfield direct launch (MIT pattern: Kelcoin/EndfieldDirectLauncher).
        // Launches Endfield.exe under a suspended publisher-signed Games.exe parent process to satisfy SDK errorCode 10100 check.
        if (gameId == PlatformIds.EndfieldCN || gameId == PlatformIds.EndfieldGlobal)
        {
            bool useCustomThirdPartyTool = AppConfig.GetEnableThirdPartyTool(gameId)
                && AppConfig.GetThirdPartyToolPath(gameId) is string configuredTool
                && !string.IsNullOrWhiteSpace(configuredTool)
                && File.Exists(configuredTool);
            if (!useCustomThirdPartyTool)
            {
                string? folder = !string.IsNullOrWhiteSpace(installPath) ? installPath : GetGameInstallPath(gameId);
                string? endfieldExe = null;
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    var (_, resolved) = await _platformRegistry.TryResolveLaunchExePathAsync(gameId, folder, cancellation);
                    endfieldExe = !string.IsNullOrWhiteSpace(resolved) ? resolved : Path.Join(folder, "Endfield.exe");
                }
                if (string.IsNullOrWhiteSpace(endfieldExe) || !File.Exists(endfieldExe))
                {
                    throw new FileNotFoundException("未找到终末地客户端 Endfield.exe，请检查游戏安装目录。", "Endfield.exe");
                }
                cancellation.ThrowIfCancellationRequested();
                Process game = await EndfieldDirectLauncher.StartAsync(
                    gameId,
                    endfieldExe,
                    AppConfig.GetStartArgument(gameId),
                    _logger,
                    cancellation);
                await _playTimeRecorderService.StartProcessToLogAsync(gameId, game.Id);
                watchProcess(game.Id, null);
                return game;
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
        if (_platformRegistry.ResolveByGameId(gameId) is KuroPlatformProvider kuroProvider)
        {
            string? savedTier = AppConfig.GetKuroQualityLevel(gameId);
            if (!string.IsNullOrWhiteSpace(savedTier))
            {
                kuroProvider.SetPreferredQualityTier(gameId, savedTier);
            }
            string? kuroDir = !string.IsNullOrWhiteSpace(installPath) ? installPath : GetGameInstallPath(gameId);
            string effectiveTier = kuroProvider.ResolveEffectiveLaunchTier(gameId, kuroDir);
            kuroProvider.SetPreferredQualityTier(gameId, effectiveTier);
            kuroProvider.SetUseDx11(gameId, AppConfig.GetKuroUseDx11(gameId));
        }
        var sb = new StringBuilder();
        string userStartArgs = AppConfig.GetStartArgument(gameId)?.Trim() ?? string.Empty;
        string? platformArgs = await _platformRegistry.TryResolveLaunchArgumentsAsync(gameId, token);
        if (!string.IsNullOrWhiteSpace(platformArgs))
        {
            foreach (string argToken in platformArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                bool isDuplicateKrqlv = argToken.StartsWith("-krqlv=", StringComparison.OrdinalIgnoreCase)
                    && userStartArgs.Contains("-krqlv=", StringComparison.OrdinalIgnoreCase);
                bool isDuplicateDx11 = argToken.Equals("-dx11", StringComparison.OrdinalIgnoreCase)
                    && (userStartArgs.Contains("-dx11", StringComparison.OrdinalIgnoreCase) || userStartArgs.Contains("-dx12", StringComparison.OrdinalIgnoreCase));
                if (!isDuplicateKrqlv && !isDuplicateDx11)
                {
                    sb.Append(argToken);
                    sb.Append(' ');
                }
            }
        }
        sb.Append(userStartArgs);
        return sb;
    }
}
