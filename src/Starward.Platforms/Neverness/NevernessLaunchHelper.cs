using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Starward.Platforms.Neverness;

/// <summary>
/// Read-only preflight result for launching Neverness to Everness (CN) through its official login host.
/// </summary>
public sealed record NevernessLaunchPreflight(
    string InstallRoot,
    string LauncherDirectory,
    string HostExecutable,
    string SdkBridgePath,
    string GameExecutable,
    string? BridgePointerPath,
    bool BridgePointerValid,
    ProcessStartInfo StartInfo);

/// <summary>
/// Clean-room preflight validation and bootstrap-to-successor process tracking for Neverness to Everness (CN).
/// </summary>
public static partial class NevernessLaunchHelper
{
    private const int ExpectedOneAppId = 1289;
    public const string LoginHostProcessName = "NTEGame";

    private static readonly string[] KnownSubDirs =
    [
        "Win64",
        "Binaries",
        "HT",
        "WindowsNoEditor",
        "Client",
        "NTELauncher",
    ];

    [GeneratedRegex(@"^OneAppId\s*=\s*([0-9]+)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex OneAppIdRegex();

    public static string ResolveInstallRoot(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
        {
            throw new InvalidOperationException("请先选择异环安装目录。");
        }

        var root = new DirectoryInfo(Path.GetFullPath(installPath.Trim().Trim('"')));
        foreach (string part in KnownSubDirs)
        {
            if (root.Name.Equals(part, StringComparison.OrdinalIgnoreCase)
                && root.Parent is not null
                && !Directory.Exists(Path.Combine(root.FullName, "NTELauncher")))
            {
                root = root.Parent;
            }
        }
        return root.FullName;
    }

    public static NevernessLaunchPreflight InspectAndBuildHostStartInfo(string? installPath, ILogger? logger = null)
    {
        string root = ResolveInstallRoot(installPath);
        string launcherDir = Path.Combine(root, "NTELauncher");
        string hostExe = Path.Combine(launcherDir, "NTEGame.exe");
        string sdkBridge = Path.Combine(launcherDir, "WPGameClientSDK_64.dll");

        if (!File.Exists(hostExe) || !File.Exists(sdkBridge))
        {
            throw new InvalidOperationException("缺少异环国服登录组件，请通过官方启动器补齐 NTELauncher 目录后重试。");
        }

        string? gameExe = NevernessPlatformProvider.ResolveExeSync(root);
        if (string.IsNullOrWhiteSpace(gameExe) || !File.Exists(gameExe))
        {
            throw new InvalidOperationException("未找到异环客户端（HTGame.exe），请先修复游戏。");
        }

        // Validate NTELauncher\Config\Config.ini OneAppId=1289 when present.
        string configIni = Path.Combine(launcherDir, "Config", "Config.ini");
        if (File.Exists(configIni))
        {
            try
            {
                string configText = NevernessPlatformProvider.ReadIniWithEncodingDetection(configIni);
                var match = OneAppIdRegex().Match(configText);
                if (match.Success
                    && int.TryParse(match.Groups[1].Value, out int appId)
                    && appId != ExpectedOneAppId)
                {
                    throw new InvalidOperationException($"异环启动器配置异常（OneAppId={appId}，预期 {ExpectedOneAppId}），请检查所选目录是否为国服官方客户端。");
                }
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Failed to inspect Neverness Config.ini at {Path}.", configIni);
            }
        }

        // Read-only check of GameLauncher.config next to HTGame.exe (points to WPGameClientSDK_64.dll).
        string? pointerPath = null;
        bool pointerValid = false;
        string? gameDir = Path.GetDirectoryName(gameExe);
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            string launcherCfg = Path.Combine(gameDir, "GameLauncher.config");
            if (File.Exists(launcherCfg))
            {
                try
                {
                    pointerPath = NevernessPlatformProvider.ReadIniWithEncodingDetection(launcherCfg).Trim().Trim('\0');
                    pointerValid = !string.IsNullOrWhiteSpace(pointerPath)
                        && Path.IsPathRooted(pointerPath)
                        && string.Equals(Path.GetFileName(pointerPath), "WPGameClientSDK_64.dll", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(pointerPath);
                    if (!pointerValid)
                    {
                        logger?.LogWarning("Neverness GameLauncher.config points to an invalid or missing SDK bridge: {Bridge}", pointerPath);
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "Failed to inspect Neverness GameLauncher.config at {Path}.", launcherCfg);
                }
            }
            else
            {
                logger?.LogWarning("Neverness GameLauncher.config not found next to {GameExe}; official host will regenerate it on launch.", gameExe);
            }
        }

        var startInfo = new ProcessStartInfo(hostExe, "/launcher /directly /autoplay")
        {
            WorkingDirectory = launcherDir,
            UseShellExecute = true,
        };

        return new NevernessLaunchPreflight(
            InstallRoot: root,
            LauncherDirectory: launcherDir,
            HostExecutable: hostExe,
            SdkBridgePath: sdkBridge,
            GameExecutable: gameExe,
            BridgePointerPath: pointerPath,
            BridgePointerValid: pointerValid,
            StartInfo: startInfo);
    }

    public static bool IsLoginHostRunningInCurrentSession()
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        foreach (var proc in Process.GetProcessesByName(LoginHostProcessName))
        {
            try
            {
                if (!proc.HasExited && proc.SessionId == sessionId)
                {
                    return true;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
        return false;
    }

    /// <summary>
    /// Retail HTGame.exe can start as a short-lived bootstrap process that immediately spawns
    /// the real HTGame.exe child and exits. This helper stabilizes on the surviving successor
    /// process so playtime tracking and UI state do not prematurely mark the game as exited.
    /// </summary>
    public static async Task<Process?> StabilizeGameProcessAsync(
        Process initialProcess,
        IReadOnlyList<string> candidateProcessNames,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        int currentSessionId = Process.GetCurrentProcess().SessionId;
        Process current = initialProcess;
        DateTime currentStartTime = TryGetStartTime(current) ?? DateTime.Now;
        var stableElapsed = Stopwatch.StartNew();
        var totalElapsed = Stopwatch.StartNew();

        // Observe up to 6 seconds total; once a process survives 2.5 seconds without a newer
        // same-name successor replacing it, treat it as the real game process.
        while (totalElapsed.Elapsed < TimeSpan.FromSeconds(6))
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);

            Process? successor = FindNewerSiblingProcess(current.Id, currentStartTime, currentSessionId, candidateProcessNames);
            if (successor is not null)
            {
                logger?.LogInformation(
                    "Neverness bootstrap PID {OldPid} handed off to successor PID {NewPid}.",
                    current.Id,
                    successor.Id);
                current.Dispose();
                current = successor;
                currentStartTime = TryGetStartTime(current) ?? DateTime.Now;
                stableElapsed.Restart();
                continue;
            }

            bool exited = TryHasExited(current);
            if (exited)
            {
                // Bootstrap exited; keep polling within the remaining window for its successor.
                continue;
            }

            if (stableElapsed.Elapsed >= TimeSpan.FromMilliseconds(2500))
            {
                return current;
            }
        }

        if (!TryHasExited(current))
        {
            return current;
        }

        current.Dispose();
        return null;
    }

    private static Process? FindNewerSiblingProcess(
        int excludedPid,
        DateTime baselineStartTime,
        int sessionId,
        IReadOnlyList<string> processNames)
    {
        foreach (string name in processNames)
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                bool keep = false;
                try
                {
                    if (proc.Id == excludedPid || proc.HasExited || proc.SessionId != sessionId)
                    {
                        continue;
                    }
                    DateTime? started = TryGetStartTime(proc);
                    if (started is not null && started.Value < baselineStartTime.AddSeconds(-1))
                    {
                        continue;
                    }
                    keep = true;
                    return proc;
                }
                catch { }
                finally
                {
                    if (!keep) proc.Dispose();
                }
            }
        }
        return null;
    }

    private static bool TryHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Win32Exception)
        {
            // Elevated process where exit status cannot be queried via this handle: assume still running.
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static DateTime? TryGetStartTime(Process process)
    {
        try
        {
            return process.StartTime;
        }
        catch
        {
            return null;
        }
    }
}
