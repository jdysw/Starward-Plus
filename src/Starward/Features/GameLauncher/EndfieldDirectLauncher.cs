using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Starward.Core.HoYoPlay;
using Starward.Platforms;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.GameLauncher;

/// <summary>
/// Native direct launcher for Arknights: Endfield (CN &amp; Global).
/// Endfield.exe checks that its direct parent process is named "Games.exe", carries a valid
/// Hypergryph / Gryphline Authenticode signature, and stays alive during SDK initialization
/// (otherwise it fails with errorCode 10100 / "请通过官方启动器打开游戏").
///
/// Implementation uses documented Win32 APIs (CREATE_SUSPENDED + PROC_THREAD_ATTRIBUTE_PARENT_PROCESS)
/// with zero game-file modification and zero DLL injection (MIT reference pattern: Kelcoin/EndfieldDirectLauncher).
/// </summary>
internal static class EndfieldDirectLauncher
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint INFINITE = 0xFFFFFFFF;
    private static readonly nint PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = 0x00020000;

    public static async Task<Process> StartAsync(
        GameId gameId,
        string endfieldExePath,
        string? extraArguments,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endfieldExePath) || !File.Exists(endfieldExePath))
        {
            throw new FileNotFoundException("未找到终末地客户端 Endfield.exe，请检查游戏安装目录。", endfieldExePath);
        }

        string fullGameExe = Path.GetFullPath(endfieldExePath);
        string fullArgs = BuildLaunchArguments(gameId, extraArguments);

        if (AppConfig.IsAdmin)
        {
            var session = LaunchCore(fullGameExe, fullArgs, logger);
            session.AttachBackgroundCleanup(logger);
            return Process.GetProcessById(session.GamePid);
        }

        // Non-elevated Starward: run headless elevated helper via "Starward.exe endfield-launch ..."
        // so CreateProcessW(PROC_THREAD_ATTRIBUTE_PARENT_PROCESS) succeeds with a single standard UAC prompt.
        string tempDir = Path.Combine(Path.GetTempPath(), "Starward", "EndfieldHost");
        Directory.CreateDirectory(tempDir);
        string pidFile = Path.Combine(tempDir, $"pid_{Guid.NewGuid():N}.txt");
        string argsB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(fullArgs));

        string helperArgs = $"endfield-launch --game \"{fullGameExe}\" --args-b64 \"{argsB64}\" --pid-file \"{pidFile}\"";
        var psi = new ProcessStartInfo
        {
            FileName = AppConfig.StarwardExecutePath,
            Arguments = helperArgs,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        using Process? helper = Process.Start(psi);
        if (helper is null)
        {
            throw new InvalidOperationException("无法启动终末地提权启动辅助进程。");
        }

        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(pidFile))
                {
                    string text = (await File.ReadAllTextAsync(pidFile, cancellationToken)).Trim();
                    if (text.StartsWith("PID:", StringComparison.Ordinal) && int.TryParse(text[4..], out int pid) && pid > 0)
                    {
                        logger.LogInformation("Started Arknights: Endfield via elevated host (PID: {Pid}).", pid);
                        return Process.GetProcessById(pid);
                    }
                    if (text.StartsWith("ERR:", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(text[4..].Trim());
                    }
                }
                if (helper.HasExited)
                {
                    break;
                }
                await Task.Delay(120, cancellationToken);
            }

            if (File.Exists(pidFile))
            {
                string text = (await File.ReadAllTextAsync(pidFile, cancellationToken)).Trim();
                if (text.StartsWith("PID:", StringComparison.Ordinal) && int.TryParse(text[4..], out int pid) && pid > 0)
                {
                    return Process.GetProcessById(pid);
                }
                if (text.StartsWith("ERR:", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(text[4..].Trim());
                }
            }

            throw new TimeoutException("等待终末地启动超时，请重试或以管理员身份运行 Starward。");
        }
        finally
        {
            try
            {
                if (File.Exists(pidFile))
                {
                    File.Delete(pidFile);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Entry point for elevated headless CLI mode: "Starward.exe endfield-launch --game ... --args-b64 ... --pid-file ..."
    /// Launches Endfield.exe under a suspended publisher-signed Games.exe parent, reports PID, and cleans up on game exit.
    /// </summary>
    public static int RunElevatedCli(string[] args)
    {
        string? gameExe = null;
        string? argsB64 = null;
        string? pidFile = null;

        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--game", StringComparison.OrdinalIgnoreCase))
            {
                gameExe = args[++i];
            }
            else if (args[i].Equals("--args-b64", StringComparison.OrdinalIgnoreCase))
            {
                argsB64 = args[++i];
            }
            else if (args[i].Equals("--pid-file", StringComparison.OrdinalIgnoreCase))
            {
                pidFile = args[++i];
            }
        }

        if (string.IsNullOrWhiteSpace(gameExe) || !File.Exists(gameExe))
        {
            WritePidFileSafe(pidFile, "ERR:未找到终末地客户端 Endfield.exe。");
            return 2;
        }

        string launchArgs = string.Empty;
        if (!string.IsNullOrWhiteSpace(argsB64))
        {
            try
            {
                launchArgs = Encoding.UTF8.GetString(Convert.FromBase64String(argsB64));
            }
            catch { }
        }

        try
        {
            using var session = LaunchCore(gameExe, launchArgs, logger: null);
            WritePidFileSafe(pidFile, $"PID:{session.GamePid}");
            session.WaitForGameExit();
            return 0;
        }
        catch (Exception ex)
        {
            WritePidFileSafe(pidFile, $"ERR:{ex.Message}");
            return 1;
        }
    }

    private static string BuildLaunchArguments(GameId gameId, string? extraArguments)
    {
        bool isGlobal = gameId == PlatformIds.EndfieldGlobal;
        string? configuredLang = AppConfig.GetEndfieldLaunchLang(gameId)?.Trim().ToLowerInvariant();
        string defaultLang = configuredLang is "zh-cn" or "en-us" or "ja-jp" or "ko-kr"
            ? configuredLang
            : (isGlobal ? "en-us" : "zh-cn");
        string defaultSubChannel = isGlobal ? "6" : "1";

        string? graphicsApi = AppConfig.GetEndfieldGraphicsApi(gameId)?.Trim().ToLowerInvariant();

        string userArgs = (extraArguments ?? string.Empty).Trim();
        var parts = new List<string>();
        if (!userArgs.Contains("-launcher_lang", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"-launcher_lang={defaultLang}");
        }
        if (!userArgs.Contains("-launcher_sub_channel", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"-launcher_sub_channel={defaultSubChannel}");
        }
        bool hasGraphicsArg = userArgs.Contains("-force-d3d11", StringComparison.OrdinalIgnoreCase)
            || userArgs.Contains("-force-d3d12", StringComparison.OrdinalIgnoreCase)
            || userArgs.Contains("-force-vulkan", StringComparison.OrdinalIgnoreCase);
        if (!hasGraphicsArg)
        {
            if (graphicsApi == "dx11") parts.Add("-force-d3d11");
            else if (graphicsApi == "dx12") parts.Add("-force-d3d12");
            else if (graphicsApi == "vulkan") parts.Add("-force-vulkan");
        }
        if (!string.IsNullOrEmpty(userArgs))
        {
            parts.Add(userArgs);
        }
        return string.Join(' ', parts);
    }

    private static EndfieldLaunchSession LaunchCore(string fullGameExe, string arguments, ILogger? logger)
    {
        string workingDirectory = Path.GetDirectoryName(fullGameExe)
            ?? throw new InvalidOperationException($"无法解析终末地工作目录：{fullGameExe}");

        var (parentExePath, tempDirToDelete) = ResolveOrCreateSignedParentHost(fullGameExe, logger);

        nint hParentProcess = 0;
        nint hGameProcess = 0;
        nint attrList = 0;
        nint parentHandleBuffer = 0;
        bool attrListInitialized = false;

        try
        {
            // 1. Spawn publisher-signed Games.exe in suspended state (never resumed, no UI, no code executed).
            var parentSi = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            string parentCmdLine = $"\"{parentExePath}\"";
            string? parentWorkDir = Path.GetDirectoryName(parentExePath);

            if (!CreateProcessW(
                parentExePath,
                parentCmdLine,
                0,
                0,
                false,
                CREATE_SUSPENDED | CREATE_NO_WINDOW,
                0,
                parentWorkDir,
                ref parentSi,
                out PROCESS_INFORMATION parentPi))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"创建挂起官方父进程失败 (Win32 {err})。");
            }

            hParentProcess = parentPi.hProcess;
            if (parentPi.hThread != 0)
            {
                CloseHandle(parentPi.hThread);
            }

            // 2. Build PROC_THREAD_ATTRIBUTE_LIST with PROC_THREAD_ATTRIBUTE_PARENT_PROCESS -> suspended Games.exe.
            nuint attrSize = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref attrSize);
            if (attrSize == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "初始化进程属性列表大小失败。");
            }

            attrList = Marshal.AllocHGlobal((nint)attrSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "初始化进程属性列表失败。");
            }
            attrListInitialized = true;

            parentHandleBuffer = Marshal.AllocHGlobal(nint.Size);
            Marshal.WriteIntPtr(parentHandleBuffer, hParentProcess);

            if (!UpdateProcThreadAttribute(
                attrList,
                0,
                PROC_THREAD_ATTRIBUTE_PARENT_PROCESS,
                parentHandleBuffer,
                (nuint)nint.Size,
                0,
                0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "绑定官方启动器父进程属性失败。");
            }

            // 3. Create Endfield.exe with EXTENDED_STARTUPINFO_PRESENT.
            var gameSi = new STARTUPINFOEXW
            {
                StartupInfo = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOEXW>() },
                lpAttributeList = attrList,
            };

            string gameCmdLine = string.IsNullOrWhiteSpace(arguments)
                ? $"\"{fullGameExe}\""
                : $"\"{fullGameExe}\" {arguments}";

            if (!CreateProcessWEx(
                fullGameExe,
                gameCmdLine,
                0,
                0,
                false,
                EXTENDED_STARTUPINFO_PRESENT,
                0,
                workingDirectory,
                ref gameSi,
                out PROCESS_INFORMATION gamePi))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"启动 Endfield.exe 失败 (Win32 {err})。");
            }

            hGameProcess = gamePi.hProcess;
            if (gamePi.hThread != 0)
            {
                CloseHandle(gamePi.hThread);
            }

            logger?.LogInformation("Started Endfield.exe (PID: {GamePid}) under suspended parent {ParentExe} (PID: {ParentPid}).",
                gamePi.dwProcessId, parentExePath, parentPi.dwProcessId);

            return new EndfieldLaunchSession(gamePi.dwProcessId, hGameProcess, hParentProcess, tempDirToDelete);
        }
        catch
        {
            if (hGameProcess != 0)
            {
                CloseHandle(hGameProcess);
            }
            if (hParentProcess != 0)
            {
                TerminateProcess(hParentProcess, 0);
                CloseHandle(hParentProcess);
            }
            TryDeleteDirectory(tempDirToDelete);
            throw;
        }
        finally
        {
            if (attrListInitialized)
            {
                DeleteProcThreadAttributeList(attrList);
            }
            if (attrList != 0)
            {
                Marshal.FreeHGlobal(attrList);
            }
            if (parentHandleBuffer != 0)
            {
                Marshal.FreeHGlobal(parentHandleBuffer);
            }
        }
    }

    private static (string ParentExePath, string? TempDirToDelete) ResolveOrCreateSignedParentHost(string fullGameExe, ILogger? logger)
    {
        foreach (string candidate in EnumerateOfficialLauncherCandidates(fullGameExe))
        {
            if (File.Exists(candidate)
                && string.Equals(Path.GetFileName(candidate), "Games.exe", StringComparison.OrdinalIgnoreCase)
                && HasOfficialPublisherSignature(candidate))
            {
                logger?.LogDebug("Found official signed Hypergryph/Gryphline launcher: {Path}", candidate);
                return (candidate, null);
            }
        }

        // Fallback when official launcher is not installed: copy publisher-signed Endfield.exe to a temporary
        // "Games.exe" (created suspended and never executed, then deleted when the game exits).
        string tempHostDir = Path.Combine(Path.GetTempPath(), "Starward", "EndfieldHost", $"host_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHostDir);
        string tempGamesExe = Path.Combine(tempHostDir, "Games.exe");
        File.Copy(fullGameExe, tempGamesExe, overwrite: true);
        logger?.LogInformation("Official Games.exe not found; using temporary signed Games.exe mirror at {Path}.", tempGamesExe);
        return (tempGamesExe, tempHostDir);
    }

    private static IEnumerable<string> EnumerateOfficialLauncherCandidates(string fullGameExe)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Walk up ancestor directories of Endfield.exe (e.g., ...\Hypergryph Launcher\games\Endfield Game\Endfield.exe)
        DirectoryInfo? dir = Directory.GetParent(fullGameExe);
        for (int depth = 0; depth < 4 && dir is not null; depth++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "Games.exe");
            if (seen.Add(candidate))
            {
                yield return candidate;
            }
        }

        // 2. Registry URL protocol handlers
        string[] protocolKeys =
        [
            @"hypergryphlauncher\shell\open\command",
            @"gryphlinelauncher\shell\open\command",
            @"gryphlink\shell\open\command",
        ];
        foreach (string subKey in protocolKeys)
        {
            string? exe = ReadExeFromRegistryCommand(Registry.ClassesRoot, subKey);
            if (!string.IsNullOrWhiteSpace(exe))
            {
                string candidate = Path.Combine(Path.GetDirectoryName(exe) ?? string.Empty, "Games.exe");
                if (seen.Add(candidate))
                {
                    yield return candidate;
                }
            }
        }

        // 3. Registry Uninstall entries
        (RegistryKey Root, string SubKey)[] uninstallRoots =
        [
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        ];
        foreach (var (root, subKey) in uninstallRoots)
        {
            foreach (string candidate in FindLauncherInUninstallKey(root, subKey))
            {
                if (seen.Add(candidate))
                {
                    yield return candidate;
                }
            }
        }

        // 4. Common install folders
        string[] standardDirs =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Hypergryph Launcher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Hypergryph Launcher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hypergryph Launcher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GRYPHLINK"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GRYPHLINK"),
        ];
        foreach (string folder in standardDirs)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }
            string candidate = Path.Combine(folder, "Games.exe");
            if (seen.Add(candidate))
            {
                yield return candidate;
            }
        }
    }

    private static string? ReadExeFromRegistryCommand(RegistryKey root, string subKey)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(subKey);
            string? cmd = key?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(cmd))
            {
                return null;
            }
            cmd = cmd.Trim();
            if (cmd.StartsWith('"'))
            {
                int endQuote = cmd.IndexOf('"', 1);
                if (endQuote > 1)
                {
                    return cmd[1..endQuote];
                }
            }
            int space = cmd.IndexOf(' ');
            return space > 0 ? cmd[..space] : cmd;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> FindLauncherInUninstallKey(RegistryKey root, string uninstallPath)
    {
        var results = new List<string>();
        try
        {
            using RegistryKey? uninstall = root.OpenSubKey(uninstallPath);
            if (uninstall is null)
            {
                return results;
            }
            foreach (string name in uninstall.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? appKey = uninstall.OpenSubKey(name);
                    string? displayName = appKey?.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        continue;
                    }
                    bool isMatch = displayName.Contains("鹰角", StringComparison.OrdinalIgnoreCase)
                        || displayName.Contains("Hypergryph", StringComparison.OrdinalIgnoreCase)
                        || displayName.Contains("GRYPH", StringComparison.OrdinalIgnoreCase);
                    if (!isMatch)
                    {
                        continue;
                    }
                    if (appKey?.GetValue("InstallLocation") is string installLoc && !string.IsNullOrWhiteSpace(installLoc))
                    {
                        results.Add(Path.Combine(installLoc.Trim('"'), "Games.exe"));
                    }
                    if (appKey?.GetValue("DisplayIcon") is string icon && !string.IsNullOrWhiteSpace(icon))
                    {
                        string cleaned = icon.Split(',')[0].Trim().Trim('"');
                        string? iconDir = Path.GetDirectoryName(cleaned);
                        if (!string.IsNullOrWhiteSpace(iconDir))
                        {
                            results.Add(Path.Combine(iconDir, "Games.exe"));
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
        return results;
    }

    private static bool HasOfficialPublisherSignature(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            string subject = cert.Subject ?? string.Empty;
            return subject.Contains("Hypergryph", StringComparison.OrdinalIgnoreCase)
                || subject.Contains("鹰角", StringComparison.OrdinalIgnoreCase)
                || subject.Contains("Gryph", StringComparison.OrdinalIgnoreCase)
                || subject.Contains("Mountain Contour", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void WritePidFileSafe(string? pidFile, string content)
    {
        if (string.IsNullOrWhiteSpace(pidFile))
        {
            return;
        }
        try
        {
            string? dir = Path.GetDirectoryName(pidFile);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(pidFile, content, Encoding.UTF8);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { }
    }

    private sealed class EndfieldLaunchSession : IDisposable
    {
        private nint _hGameProcess;
        private nint _hParentProcess;
        private readonly string? _tempDir;
        private int _disposed;

        public int GamePid { get; }

        public EndfieldLaunchSession(int gamePid, nint hGameProcess, nint hParentProcess, string? tempDir)
        {
            GamePid = gamePid;
            _hGameProcess = hGameProcess;
            _hParentProcess = hParentProcess;
            _tempDir = tempDir;
        }

        public void WaitForGameExit()
        {
            if (_hGameProcess != 0)
            {
                WaitForSingleObject(_hGameProcess, INFINITE);
            }
        }

        public void AttachBackgroundCleanup(ILogger logger)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    WaitForGameExit();
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Endfield parent host wait failed.");
                }
                finally
                {
                    Dispose();
                }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            if (_hParentProcess != 0)
            {
                TerminateProcess(_hParentProcess, 0);
                WaitForSingleObject(_hParentProcess, 3000);
                CloseHandle(_hParentProcess);
                _hParentProcess = 0;
            }
            if (_hGameProcess != 0)
            {
                CloseHandle(_hGameProcess);
                _hGameProcess = 0;
            }
            TryDeleteDirectory(_tempDir);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(
        nint lpAttributeList,
        int dwAttributeCount,
        int dwFlags,
        ref nuint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        nint lpAttributeList,
        uint dwFlags,
        nint attribute,
        nint lpValue,
        nuint cbSize,
        nint lpPreviousValue,
        nint lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(nint lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string? lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWEx(
        string? lpApplicationName,
        string? lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEXW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(nint hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
