using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Starward.Platforms.SilverPalace;

/// <summary>
/// Native C# port of the core direct-launch handshake from WGecy/SilverPalaceQuickLaunch
/// (src/dlauncher.c, MIT License, see SilverPalaceQuickLaunch.LICENSE.txt).
///
/// Creates the encrypted shared-memory payload and passes <c>-Key=...</c> directly to
/// <c>SilverPalaceClient-Win64-Shipping.exe</c>, allowing Starward to launch Silver Palace
/// without the official launcher or an external QuickLaunch executable.
/// </summary>
public static class SilverPalaceQuickLauncher
{
    public const int SectionSize = 0x800;

    // 1535 bytes -> 1536 bytes after PKCS7 padding -> 2048 Base64 characters (SectionSize).
    public const int MaxJsonBytes = 1535;

    private const string KeyBase64 = "dnMwVTlKbzFJejNUcEVmblRPUkhtN0Vo";
    private const string IvBase64 = "MWFPUkZnNXRDMkFUNU1CTQ==";
    private const string TicketTail = KeyBase64;
    private const string ShippingExeRelPath = "SilverPalace\\Binaries\\Win64\\SilverPalaceClient-Win64-Shipping.exe";

    private static readonly byte[] AesKey = Convert.FromBase64String(KeyBase64);
    private static readonly byte[] AesIv = Convert.FromBase64String(IvBase64);

    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool IsValidDeviceUdid(string? value)
    {
        if (value is not { Length: 32 })
        {
            return false;
        }
        foreach (char c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }
        return true;
    }

    public static string GenerateDeviceUdid()
    {
        return Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>
    /// Derives the game root directory from <c>&lt;root&gt;\SilverPalace\Binaries\Win64\SilverPalaceClient-Win64-Shipping.exe</c>.
    /// </summary>
    public static string DeriveGameDirectory(string shippingExePath)
    {
        string fullExe = Path.GetFullPath(shippingExePath);
        string marker = Path.DirectorySeparatorChar + ShippingExeRelPath;
        int idx = fullExe.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            string root = fullExe[..idx];
            if (root.Length == 2 && root[1] == ':')
            {
                root += Path.DirectorySeparatorChar;
            }
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                return root;
            }
        }

        string? dir = fullExe;
        for (int i = 0; i < 4 && !string.IsNullOrWhiteSpace(dir); i++)
        {
            dir = Path.GetDirectoryName(dir);
        }
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            return dir;
        }

        throw new InvalidOperationException($"无法从游戏程序路径推导出白银之城根目录：{shippingExePath}");
    }

    public static byte[] BuildEncryptedPayload(string gameDirectory, string ticket, string clickId, string deviceUdid)
    {
        var payloadObj = new QuickLaunchPayload(
            InstallDir: gameDirectory,
            Ticket: ticket,
            Env: "official_cn_release",
            Account: "",
            SubPlatform: "windows_release",
            TrackId: "",
            DeviceUdid: deviceUdid,
            IpcPipeName: "",
            ClickId: clickId,
            HeEpicEnv: "");

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payloadObj, PayloadJsonOptions);
        if (jsonBytes.Length > MaxJsonBytes)
        {
            throw new InvalidOperationException($"白银之城共享内存载荷过大（{jsonBytes.Length} 字节，上限 {MaxJsonBytes} 字节），请缩短游戏安装路径。");
        }

        byte[] encoded = EncryptToBase64Ascii(jsonBytes);
        if (encoded.Length > SectionSize)
        {
            throw new InvalidOperationException($"白银之城加密载荷超出共享内存上限（{encoded.Length} / {SectionSize} 字节）。");
        }
        return encoded;
    }

    public static string EncryptKeyArgument(string sectionName)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(sectionName);
        return Convert.ToBase64String(EncryptAesCbc(nameBytes));
    }

    /// <summary>
    /// Creates the named shared-memory section and launch arguments for a single Silver Palace game launch.
    /// The returned session must remain alive until the game process exits.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SilverPalaceQuickLaunchSession CreateSession(
        string shippingExePath,
        string deviceUdid,
        string? extraArguments = null)
    {
        if (string.IsNullOrWhiteSpace(shippingExePath) || !File.Exists(shippingExePath))
        {
            throw new FileNotFoundException("未找到白银之城 Shipping 客户端。", shippingExePath);
        }

        string fullShippingExe = Path.GetFullPath(shippingExePath);
        string gameDirectory = DeriveGameDirectory(fullShippingExe);
        string workingDirectory = Path.GetDirectoryName(fullShippingExe)
            ?? throw new InvalidOperationException($"无法解析白银之城工作目录：{fullShippingExe}");

        string normalizedUdid = IsValidDeviceUdid(deviceUdid?.ToLowerInvariant())
            ? deviceUdid!.ToLowerInvariant()
            : GenerateDeviceUdid();

        string idB = GenerateDeviceUdid();
        string idC = GenerateDeviceUdid();
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        MemoryMappedFile? mmf = null;
        string? sectionName = null;
        string? idA = null;

        for (int attempt = 0; attempt < 16; attempt++)
        {
            string candidateId = GenerateDeviceUdid();
            string candidateName = "SilverPalace_" + candidateId;
            try
            {
                mmf = MemoryMappedFile.CreateNew(candidateName, SectionSize, MemoryMappedFileAccess.ReadWrite);
                idA = candidateId;
                sectionName = candidateName;
                break;
            }
            catch (IOException)
            {
                // Section name already exists; retry with a new random identifier.
            }
        }

        if (mmf is null || sectionName is null || idA is null)
        {
            throw new IOException("无法为白银之城创建唯一的共享内存段。");
        }

        MemoryMappedViewAccessor? view = null;
        try
        {
            // Ticket must be exactly 5 '|'-separated fields; the 5th field must equal KeyBase64.
            string ticket = $"{timestamp}|{idA}|{idB}|{idC}|{TicketTail}";
            byte[] payload = BuildEncryptedPayload(gameDirectory, ticket, idB, normalizedUdid);

            view = mmf.CreateViewAccessor(0, SectionSize, MemoryMappedFileAccess.ReadWrite);
            byte[] buffer = new byte[SectionSize];
            payload.CopyTo(buffer, 0);
            view.WriteArray(0, buffer, 0, SectionSize);
            view.Flush();

            string keyArg = EncryptKeyArgument(sectionName);
            string arguments = string.IsNullOrWhiteSpace(extraArguments)
                ? $"SilverPalace -Key={keyArg}"
                : $"SilverPalace -Key={keyArg} {extraArguments.Trim()}";

            return new SilverPalaceQuickLaunchSession(
                fullShippingExe,
                gameDirectory,
                workingDirectory,
                sectionName,
                keyArg,
                arguments,
                mmf,
                view);
        }
        catch
        {
            view?.Dispose();
            mmf.Dispose();
            throw;
        }
    }

    private static byte[] EncryptAesCbc(byte[] plaintext)
    {
        using var aes = Aes.Create();
        aes.Key = AesKey;
        return aes.EncryptCbc(plaintext, AesIv, PaddingMode.PKCS7);
    }

    private static byte[] EncryptToBase64Ascii(byte[] plaintext)
    {
        return Encoding.ASCII.GetBytes(Convert.ToBase64String(EncryptAesCbc(plaintext)));
    }

    private sealed record QuickLaunchPayload(
        [property: JsonPropertyName("InstallDir")] string InstallDir,
        [property: JsonPropertyName("Ticket")] string Ticket,
        [property: JsonPropertyName("env")] string Env,
        [property: JsonPropertyName("account")] string Account,
        [property: JsonPropertyName("SubPlatform")] string SubPlatform,
        [property: JsonPropertyName("TrackId")] string TrackId,
        [property: JsonPropertyName("DeviceUDID")] string DeviceUdid,
        [property: JsonPropertyName("IpcPipeName")] string IpcPipeName,
        [property: JsonPropertyName("ClickId")] string ClickId,
        [property: JsonPropertyName("heEpicEnv")] string HeEpicEnv);
}

/// <summary>
/// Holds the active Windows shared-memory mapping required by Silver Palace during startup and runtime.
/// </summary>
public sealed class SilverPalaceQuickLaunchSession : IDisposable
{
    private readonly MemoryMappedFile _memoryMappedFile;
    private readonly MemoryMappedViewAccessor _viewAccessor;
    private int _disposed;

    internal SilverPalaceQuickLaunchSession(
        string shippingExePath,
        string gameDirectory,
        string workingDirectory,
        string sectionName,
        string keyArgument,
        string arguments,
        MemoryMappedFile memoryMappedFile,
        MemoryMappedViewAccessor viewAccessor)
    {
        ShippingExePath = shippingExePath;
        GameDirectory = gameDirectory;
        WorkingDirectory = workingDirectory;
        SectionName = sectionName;
        KeyArgument = keyArgument;
        Arguments = arguments;
        _memoryMappedFile = memoryMappedFile;
        _viewAccessor = viewAccessor;
    }

    public string ShippingExePath { get; }

    public string GameDirectory { get; }

    public string WorkingDirectory { get; }

    public string SectionName { get; }

    public string KeyArgument { get; }

    public string Arguments { get; }

    public Process StartProcess()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var info = new ProcessStartInfo
        {
            FileName = ShippingExePath,
            Arguments = Arguments,
            WorkingDirectory = WorkingDirectory,
            UseShellExecute = false,
        };
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动白银之城 Shipping 客户端进程。");
    }

    /// <summary>
    /// Keeps the shared-memory handle alive until the target game process (and any hot-update
    /// restarted replacement process spawned within the grace window) exits, then disposes this session.
    /// Uses an independent process handle so callers may safely dispose their own <see cref="Process"/> instance.
    /// </summary>
    public void AttachLifetime(int processId, ILogger? logger = null)
    {
        _ = Task.Run(async () =>
        {
            const int relaunchGraceMs = 12_000;
            const int pollIntervalMs = 250;
            int currentSessionId = Process.GetCurrentProcess().SessionId;
            var seenPids = new HashSet<int> { processId };
            int currentPid = processId;

            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    try
                    {
                        using var watched = Process.GetProcessById(currentPid);
                        await watched.WaitForExitAsync().ConfigureAwait(false);
                        int? exitCode = null;
                        try { exitCode = watched.ExitCode; } catch { }
                        logger?.LogInformation("Silver Palace process {Pid} exited (ExitCode: {ExitCode}).", currentPid, exitCode?.ToString() ?? "unavailable");
                    }
                    catch (ArgumentException)
                    {
                        // Process already exited.
                    }
                    catch (Exception ex)
                    {
                        logger?.LogDebug(ex, "Unable to watch Silver Palace process {Pid} exit; holding shared memory briefly before cleanup.", currentPid);
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                        }
                        catch { }
                        break;
                    }

                    // Hold the shared-memory section briefly after exit so an in-game hot-update
                    // self-restart reusing the inherited -Key=<section> argument can still open it.
                    int? replacementPid = await WaitForReplacementProcessAsync(seenPids, currentSessionId, relaunchGraceMs, pollIntervalMs).ConfigureAwait(false);
                    if (replacementPid is int nextPid)
                    {
                        seenPids.Add(nextPid);
                        logger?.LogInformation("Silver Palace restarted (Old PID: {OldPid} -> New PID: {NewPid}); keeping shared memory {Section} alive.", currentPid, nextPid, SectionName);
                        currentPid = nextPid;
                        continue;
                    }

                    break;
                }
            }
            finally
            {
                Dispose();
            }
        });
    }

    private static async Task<int?> WaitForReplacementProcessAsync(
        HashSet<int> seenPids,
        int currentSessionId,
        int graceMs,
        int pollIntervalMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < graceMs)
        {
            try
            {
                var candidates = Process.GetProcessesByName(SilverPalacePlatformProvider.ShippingProcessName);
                try
                {
                    foreach (var p in candidates)
                    {
                        try
                        {
                            if (!seenPids.Contains(p.Id) && p.SessionId == currentSessionId && !p.HasExited)
                            {
                                return p.Id;
                            }
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (var p in candidates)
                    {
                        p.Dispose();
                    }
                }
            }
            catch { }

            try
            {
                await Task.Delay(pollIntervalMs).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
        }
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try { _viewAccessor.Dispose(); } catch { }
        try { _memoryMappedFile.Dispose(); } catch { }
    }
}
