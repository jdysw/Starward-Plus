using Microsoft.Extensions.Logging;
using Nte.Login;
using Nte.LoginHost;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Starward.Platforms.Neverness;

/// <summary>
/// Interactive login session exposed to the UI layer when Neverness to Everness (CN)
/// requests authentication over the native ArcGame SDK bridge.
/// </summary>
public sealed class NevernessLoginSession
{
    private readonly ProbeAuthenticationClient _authentication;
    private readonly Func<ProbeIdentityEnvelope, ProbeIdentityEnvelope, CancellationToken, Task> _deliverAsync;
    private readonly Func<CancellationToken, Task> _resetAdmissionAsync;
    private readonly Func<string, Task>? _requestOfficialFallbackAsync;
    private readonly string _sessionPath;
    private readonly ILogger? _logger;
    private bool _initialized;

    internal NevernessLoginSession(
        ProbeAuthenticationClient authentication,
        Func<ProbeIdentityEnvelope, ProbeIdentityEnvelope, CancellationToken, Task> deliverAsync,
        Func<CancellationToken, Task> resetAdmissionAsync,
        Func<string, Task>? requestOfficialFallbackAsync,
        string sessionPath,
        ILogger? logger)
    {
        _authentication = authentication;
        _deliverAsync = deliverAsync;
        _resetAdmissionAsync = resetAdmissionAsync;
        _requestOfficialFallbackAsync = requestOfficialFallbackAsync;
        _sessionPath = sessionPath;
        _logger = logger;
    }

    public bool HasSavedSession => File.Exists(_sessionPath);

    public bool CanFallbackToOfficial => _requestOfficialFallbackAsync is not null;

    public Task RequestOfficialFallbackAsync(string reason)
        => _requestOfficialFallbackAsync?.Invoke(reason) ?? Task.CompletedTask;

    public void ClearSavedSession()
    {
        try
        {
            if (File.Exists(_sessionPath))
            {
                File.Delete(_sessionPath);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to delete saved Neverness DPAPI session.");
        }
    }

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }
        await _authentication.InitializeAsync(cancellationToken).ConfigureAwait(false);
        _initialized = true;
    }

    /// <summary>
    /// Attempts to reuse the DPAPI-encrypted saved channel session (validated online by the server)
    /// without prompting for SMS verification.
    /// </summary>
    public async Task<bool> TryAutoSignInAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_sessionPath))
        {
            return false;
        }

        try
        {
            var (restoredClient, channel) = ProbeAuthenticationClient.RestoreSession(_sessionPath, _ => { });
            using (restoredClient)
            using (channel)
            {
                await _authentication.InitializeRestoredContextAsync(
                    restoredClient.DeviceId,
                    restoredClient.Platform,
                    restoredClient.ChannelId,
                    cancellationToken).ConfigureAwait(false);
                _initialized = true;

                var validation = await _authentication.ValidateChannelIdentityAsync(channel, cancellationToken).ConfigureAwait(false);
                if (validation.Status != ProbeChannelValidationStatus.Validated)
                {
                    _logger?.LogInformation("Saved Neverness session is no longer valid; falling back to interactive SMS login.");
                    ClearSavedSession();
                    return false;
                }

                using ProbeIdentityEnvelope game = await _authentication.ExchangeGameIdentityAsync(channel, cancellationToken).ConfigureAwait(false);
                await _deliverAsync(game, channel, cancellationToken).ConfigureAwait(false);
                _logger?.LogInformation("Signed in to Neverness CN automatically using saved DPAPI session.");
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogInformation(ex, "Saved Neverness session could not be reused; falling back to interactive SMS login.");
            ClearSavedSession();
            return false;
        }
    }

    public async Task SendSmsAsync(string phone, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _authentication.SendSmsAsync(phone.Trim(), cancellationToken).ConfigureAwait(false);
    }

    public async Task SignInWithSmsAsync(string phone, string smsCode, bool rememberSession, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _resetAdmissionAsync(cancellationToken).ConfigureAwait(false);

        using ProbeIdentityEnvelope channel = await _authentication.LoginChannelAsync(phone.Trim(), smsCode.Trim(), cancellationToken).ConfigureAwait(false);
        if (rememberSession)
        {
            try
            {
                _authentication.PersistSession(channel);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to persist Neverness DPAPI session.");
            }
        }
        else
        {
            ClearSavedSession();
        }

        using ProbeIdentityEnvelope game = await _authentication.ExchangeGameIdentityAsync(channel, cancellationToken).ConfigureAwait(false);
        await _deliverAsync(game, channel, cancellationToken).ConfigureAwait(false);
    }

    public static string FormatErrorMessage(Exception ex)
    {
        if (ex is ProbeAuthenticationException authEx && !string.IsNullOrWhiteSpace(authEx.LocalExplanation))
        {
            return authEx.LocalExplanation;
        }
        return ex.Message;
    }
}

/// <summary>
/// Native direct-launch ArcGame SDK host for Neverness to Everness (CN).
/// Launches <c>HTGame.exe</c> directly without <c>NTEGame.exe</c>, serves the <c>ArcGameP</c> named pipe
/// and <c>WM_COPYDATA</c> callbacks, and bridges authentication requests to Starward's UI.
/// Protocol reference: maxinglo/Hi3Helper.Plugin.NTE (MIT License, see Hi3Helper.Plugin.NTE.LICENSE.txt).
/// </summary>
public sealed class NevernessNativeGameHost : IDisposable
{
    public const string RequiredGameArguments = "/Game/LoginAndCreate/Map/Updater/Updater_P -SAVEWINPOS=1";

    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sessionSync = new();
    private readonly ProbeEnvironment _context;
    private readonly NamedPipeServerStream _pipe;
    private readonly string _logRoot;
    private readonly string _sessionPath;
    private readonly Func<NevernessLoginSession, CancellationToken, Task> _onLoginRequested;
    private readonly Func<string, Task>? _onFallbackToOfficialRequested;
    private readonly ILogger? _logger;
    private NteCnSdkCompatibility _compatibility;
    private CancellationTokenSource? _sessionCts;
    private ProbeAuthenticationClient? _authentication;
    private ProbePreLoginClient? _preLogin;
    private ProbeLoginAdmission? _admission;
    private ProbeAntifatigueQueries? _queries;
    private ProbeCallbackTransport? _callback;
    private Task _pipeTask = Task.CompletedTask;
    private Task _loginTask = Task.CompletedTask;
    private Task _stdoutTask = Task.CompletedTask;
    private Task _stderrTask = Task.CompletedTask;
    private string? _gameInstallRoot;
    private int _gamePid;
    private int _fallbackTriggered;
    private int _disposed;

    private NevernessNativeGameHost(
        NteCnSdkCompatibility compatibility,
        ProbeEnvironment context,
        NamedPipeServerStream pipe,
        string logRoot,
        string sessionPath,
        Func<NevernessLoginSession, CancellationToken, Task> onLoginRequested,
        Func<string, Task>? onFallbackToOfficialRequested,
        ILogger? logger)
    {
        _compatibility = compatibility;
        _context = context;
        _pipe = pipe;
        _logRoot = logRoot;
        _sessionPath = sessionPath;
        _onLoginRequested = onLoginRequested;
        _onFallbackToOfficialRequested = onFallbackToOfficialRequested;
        _logger = logger;
    }

    public static string DefaultSessionPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Starward",
        "neverness_cn_session.dpapi");

    public static bool HasSavedSession => File.Exists(DefaultSessionPath);

    public static void ClearSavedSession()
    {
        try
        {
            if (File.Exists(DefaultSessionPath))
            {
                File.Delete(DefaultSessionPath);
            }
        }
        catch { }
    }

    /// <summary>
    /// Validates the CN SDK installation, starts <c>HTGame.exe</c> directly with the required ArcGame
    /// environment variables, and starts serving the local SDK pipe in the background until game exit.
    /// </summary>
    public static async Task<(NevernessNativeGameHost Host, Process GameProcess)> StartAsync(
        string? installPath,
        string? extraArguments,
        Func<NevernessLoginSession, CancellationToken, Task> onLoginRequested,
        Func<string, Task>? onFallbackToOfficialRequested = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Neverness native CN launch is only supported on Windows.");
        }

        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                throw new InvalidOperationException("异环国服原生直连启动需要管理员权限，当前为普通权限，将自动回退官方登录组件。");
            }
        }

        string root = NevernessLaunchHelper.ResolveInstallRoot(installPath);
        string executable = Path.Combine(root, NteRegionDefinition.GameExecutableRelativePath);
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException("未找到异环客户端（HTGame.exe），请先检查或修复游戏。", executable);
        }

        var (profile, bridgePath) = await NteCnSdkCompatibility.LoadAsync(root, NteHostRegion.CN).ConfigureAwait(false);
        string launcherDirectory = profile.InstalledLauncherDirectory
            ?? Path.Combine(root, NteRegionDefinition.CnLauncherDirectory);

        cancellationToken.ThrowIfCancellationRequested();

        string pipeName = "Starward.NTE.Login." + Guid.NewGuid().ToString("N");
        string logRoot = Path.Combine(Path.GetTempPath(), "Starward.NTE.LoginHost", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(logRoot);

        ProbeEnvironment? context = null;
        NamedPipeServerStream? pipe = null;
        try
        {
            context = new ProbeEnvironment(
                root,
                supplyHostContext: true,
                useOwnExecutable: true,
                hostExecutable: Environment.ProcessPath ?? executable,
                launcherDirectoryName: Path.GetFileName(launcherDirectory),
                region: NteHostRegion.CN);

            pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Message,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            string args = string.IsNullOrWhiteSpace(extraArguments)
                ? RequiredGameArguments
                : $"{RequiredGameArguments} {extraArguments.Trim()}";

            var start = new ProcessStartInfo(executable, args)
            {
                WorkingDirectory = Path.Combine(root, "Client"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            start.Environment["ArcGameP"] = pipeName;
            start.Environment["ArcGameSDKSharePath"] = bridgePath[..^"_64.dll".Length];
            foreach (string absent in new[] { "ArcGameAppId", "GameVersion", "_PATCHER_RES_VERSION_" })
            {
                start.Environment.Remove(absent);
            }
            start.Environment["_PATCHER_RES_PATH_"] = root;
            start.Environment["_PATCHER_SDK_PATH_"] = NteRegionDefinition.CN.InstalledSdkPath(root);
            PatcherLaunchEnvironment.TryApply(start.Environment, root, context.ApplicationId, Path.GetFileName(launcherDirectory));
            foreach (string flag in new[] { "wmgplaunch", "ArcGameMobileSdkType", "ArcGameMsgSkipFlag" })
            {
                start.Environment[flag] = "1";
            }
            start.Environment["GamePlatformPath"] = launcherDirectory;
            start.Environment["sdkLogPath"] = logRoot + Path.DirectorySeparatorChar;

            Process game = Process.Start(start) ?? throw new InvalidOperationException("无法启动异环游戏进程（HTGame.exe）。");

            var host = new NevernessNativeGameHost(
                profile,
                context,
                pipe,
                logRoot,
                DefaultSessionPath,
                onLoginRequested,
                onFallbackToOfficialRequested,
                logger);

            // Ownership transferred to host.
            context = null;
            pipe = null;

            host.BeginServing(game);
            return (host, game);
        }
        catch
        {
            pipe?.Dispose();
            context?.Dispose();
            try { ProbeSdkLog.CollectAndRemove(logRoot); } catch { }
            throw;
        }
    }

    private void BeginServing(Process game)
    {
        int gamePid = game.Id;
        Volatile.Write(ref _gamePid, gamePid);
        try
        {
            string? exePath = game.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                _gameInstallRoot = Path.GetDirectoryName(exePath);
            }
        }
        catch { }
        _stdoutTask = DiscardAsync(game.StandardOutput, _lifetime.Token);
        _stderrTask = DiscardAsync(game.StandardError, _lifetime.Token);
        _pipeTask = Task.Run(ServePipeAsync, _lifetime.Token);
        _ = WatchExitAsync(gamePid);
    }

    private async Task ServePipeAsync()
    {
        string? application = null;
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await _pipe.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            try
            {
                int clientId = Volatile.Read(ref _gamePid);
                if (!ProbeNative.GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out uint peer) || peer != clientId)
                {
                    _logger?.LogWarning("Rejected unexpected Neverness SDK pipe peer PID {PeerPid} (expected {ExpectedPid}).", peer, clientId);
                    continue;
                }

                while (_pipe.IsConnected && !_lifetime.IsCancellationRequested)
                {
                    int activePid = Volatile.Read(ref _gamePid);
                    if (activePid != clientId)
                    {
                        break;
                    }

                    byte[] buffer = new byte[65536];
                    try
                    {
                        int count = 0;
                        int read;
                        do
                        {
                            read = await _pipe.ReadAsync(buffer.AsMemory(count), _lifetime.Token).ConfigureAwait(false);
                            count += read;
                            if (count == buffer.Length && !_pipe.IsMessageComplete)
                            {
                                throw new InvalidDataException("SDK frame size bound exceeded.");
                            }
                        }
                        while (read != 0 && !_pipe.IsMessageComplete);

                        if (count == 0)
                        {
                            break;
                        }
                        if (count < 12
                            || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != 0x6B647331
                            || BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(8)) != count)
                        {
                            throw new InvalidDataException("SDK frame header mismatch.");
                        }

                        uint operation = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4));
                        if (operation == 1000 && count == 796 && BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(12)) == activePid)
                        {
                            application = Encoding.Unicode.GetString(buffer, 18, 64).Split('\0')[0];
                            byte[] response = _context.CreateAcknowledgement(buffer.AsSpan(0, count));
                            await _pipe.WriteAsync(response, _lifetime.Token).ConfigureAwait(false);
                            await _pipe.FlushAsync(_lifetime.Token).ConfigureAwait(false);
                            _logger?.LogInformation("Neverness native SDK environment handshake acknowledged for PID {Pid}.", activePid);
                        }
                        else if (operation == 0 && _authentication is null)
                        {
                            if (count != 1244)
                            {
                                throw new NteCnLaunchException("CnUnsupportedSdk");
                            }
                            using NteSdkRegistration registration = NteSdkProtocol.ReadRegistration(
                                buffer.AsSpan(0, count),
                                activePid,
                                _compatibility.ExpectedProtocol);
                            CancellationToken sessionToken;
                            lock (_sessionSync)
                            {
                                _compatibility = _compatibility with { ExpectedProtocol = registration.Protocol };
                                _callback = ProbeCallbackTransport.FromRegistration(registration, _context.WindowHandle);
                                _ = ProbeBootConfig.Inspect(
                                    _compatibility,
                                    registration,
                                    application,
                                    inspectWithApplicationKey: (configuration, key) =>
                                    {
                                        _authentication = new ProbeAuthenticationClient(
                                            configuration,
                                            _ => { },
                                            installedVersion: _context.InstalledVersion,
                                            applicationKeyTail: key.Span,
                                            sessionPath: _sessionPath);
                                        return new { captured = true };
                                    });
                                if (_authentication is null)
                                {
                                    throw new InvalidDataException("Neverness authentication context unavailable.");
                                }
                                _preLogin = _authentication.CreatePreLoginClient(registration);
                                _admission = new ProbeLoginAdmission(_preLogin, _ => { });
                                var callback = _callback;
                                _queries = new ProbeAntifatigueQueries(
                                    _admission,
                                    activePid,
                                    (response, request, token) => Task.Run(() => callback.Send(response, request, token), token),
                                    _ => { });
                                try { _sessionCts?.Cancel(); } catch { }
                                try { _sessionCts?.Dispose(); } catch { }
                                _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                                sessionToken = _sessionCts.Token;
                            }
                            _logger?.LogInformation("Neverness native SDK registration complete for PID {Pid} (protocol {Version}).", activePid, registration.Protocol.Version);
                            _loginTask = Task.Run(() => RunLoginLoopAsync(sessionToken), sessionToken);
                        }
                        else if (operation == 40 && _queries is { } queries)
                        {
                            try
                            {
                                await queries.HandleAsync(buffer.AsMemory(0, count), _lifetime.Token).ConfigureAwait(false);
                            }
                            catch (ProbeAuthenticationException ex)
                            {
                                _logger?.LogWarning(ex, "Neverness pre-login query rejected: {Reason}", ex.LocalExplanation);
                            }
                            catch (InvalidOperationException)
                            {
                                // Identity not established yet.
                            }
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(buffer);
                    }
                }
            }
            catch (IOException) when (!_lifetime.IsCancellationRequested)
            {
                // Client disconnected; another connection may follow.
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is NteCnLaunchException or InvalidDataException && _authentication is null)
            {
                _logger?.LogWarning(ex, "Neverness native SDK handshake incompatible; triggering automatic fallback to official launcher.");
                _ = TriggerOfficialFallbackAsync($"原生 SDK 握手失败：{ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Neverness native SDK pipe communication error.");
            }
            finally
            {
                try
                {
                    if (_pipe.IsConnected)
                    {
                        _pipe.Disconnect();
                    }
                }
                catch { }
            }
        }
    }

    private async Task RunLoginLoopAsync(CancellationToken sessionToken)
    {
        try
        {
            while (!sessionToken.IsCancellationRequested)
            {
                await _context.WaitForNextLoginRequestAsync(sessionToken).ConfigureAwait(false);
                ProbeAuthenticationClient? authentication;
                ProbeLoginAdmission? admission;
                ProbeCallbackTransport? callback;
                lock (_sessionSync)
                {
                    authentication = _authentication;
                    admission = _admission;
                    callback = _callback;
                }
                if (authentication is null || admission is null || callback is null)
                {
                    _context.CompleteLoginRequest();
                    break;
                }
                _logger?.LogInformation("Neverness game requested CN login.");
                await admission.ResetAsync(sessionToken).ConfigureAwait(false);
                bool consumed = false;
                try
                {
                    var session = new NevernessLoginSession(
                        authentication,
                        deliverAsync: async (game, channel, token) =>
                        {
                            await admission.AuthorizeAndDeliverAsync(game, async () =>
                            {
                                using ProbeLoginSequence sequence = ProbeLoginSequence.EncodeCurrentBridge(
                                    game,
                                    channel,
                                    authentication.Platform,
                                    authentication.ChannelId,
                                    Environment.ProcessId);
                                _context.CompleteLoginRequest();
                                consumed = true;
                                await Task.Run(() => callback.Send(sequence, token), token).ConfigureAwait(false);
                            }, token).ConfigureAwait(false);
                        },
                        resetAdmissionAsync: token => admission.ResetAsync(token),
                        requestOfficialFallbackAsync: _onFallbackToOfficialRequested is null ? null : TriggerOfficialFallbackAsync,
                        sessionPath: _sessionPath,
                        logger: _logger);

                    bool autoSignedIn = await session.TryAutoSignInAsync(sessionToken).ConfigureAwait(false);
                    if (!autoSignedIn)
                    {
                        await _onLoginRequested(session, sessionToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Neverness native login attempt failed.");
                }
                finally
                {
                    if (!consumed)
                    {
                        _context.CompleteLoginRequest();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
        {
        }
    }

    private void RebindForReplacementProcess(int nextPid)
    {
        lock (_sessionSync)
        {
            try { _sessionCts?.Cancel(); } catch { }
            try { _sessionCts?.Dispose(); } catch { }
            _sessionCts = null;
            try { _admission?.Dispose(); } catch { }
            try { _preLogin?.Dispose(); } catch { }
            try { _authentication?.Dispose(); } catch { }
            _admission = null;
            _preLogin = null;
            _authentication = null;
            _queries = null;
            _callback = null;
            Volatile.Write(ref _gamePid, nextPid);
        }
        try
        {
            if (_pipe.IsConnected)
            {
                _pipe.Disconnect();
            }
        }
        catch { }
    }

    private Task TriggerOfficialFallbackAsync(string reason)
    {
        if (Interlocked.Exchange(ref _fallbackTriggered, 1) != 0)
        {
            return Task.CompletedTask;
        }
        var callback = _onFallbackToOfficialRequested;
        if (callback is null)
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            _logger?.LogWarning("Triggering Neverness fallback to official launcher. Reason: {Reason}", reason);
            if (_gamePid > 0)
            {
                try
                {
                    using var proc = Process.GetProcessById(_gamePid);
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                }
                catch { }
            }
            Dispose();
            try
            {
                await callback(reason).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Neverness fallback to official launcher failed.");
            }
        });
    }

    private async Task WatchExitAsync(int processId)
    {
        const int relaunchGraceMs = 8_000;
        const int pollIntervalMs = 250;
        int currentSessionId = Process.GetCurrentProcess().SessionId;
        var seenPids = new HashSet<int> { processId };
        int currentPid = processId;

        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                try
                {
                    using var watched = Process.GetProcessById(currentPid);
                    await watched.WaitForExitAsync().ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    // Already exited.
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Failed to watch Neverness process {Pid} exit.", currentPid);
                    break;
                }

                int? replacementPid = await WaitForReplacementGameProcessAsync(seenPids, currentSessionId, _gameInstallRoot, relaunchGraceMs, pollIntervalMs).ConfigureAwait(false);
                if (replacementPid is int nextPid)
                {
                    seenPids.Add(nextPid);
                    RebindForReplacementProcess(nextPid);
                    _logger?.LogInformation("Neverness game process restarted (Old PID: {OldPid} -> New PID: {NewPid}); rebound native SDK session to new PID.", currentPid, nextPid);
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
    }

    private static async Task<int?> WaitForReplacementGameProcessAsync(
        HashSet<int> seenPids,
        int currentSessionId,
        string? expectedInstallRoot,
        int graceMs,
        int pollIntervalMs)
    {
        string[] processNames = ["HTGame", "HT-Win64-Shipping"];
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < graceMs)
        {
            foreach (string procName in processNames)
            {
                try
                {
                    var candidates = Process.GetProcessesByName(procName);
                    try
                    {
                        foreach (var p in candidates)
                        {
                            try
                            {
                                if (seenPids.Contains(p.Id) || p.SessionId != currentSessionId || p.HasExited)
                                {
                                    continue;
                                }
                                if (!string.IsNullOrWhiteSpace(expectedInstallRoot))
                                {
                                    string? candidateDir = Path.GetDirectoryName(p.MainModule?.FileName);
                                    if (string.IsNullOrWhiteSpace(candidateDir)
                                        || !candidateDir.StartsWith(expectedInstallRoot, StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }
                                }
                                return p.Id;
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
            }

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

    private static async Task DiscardAsync(StreamReader reader, CancellationToken token)
    {
        char[] buffer = new char[4096];
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0)
            {
                Array.Clear(buffer);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        finally
        {
            Array.Clear(buffer);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try { _lifetime.Cancel(); } catch { }
        try { _sessionCts?.Cancel(); } catch { }
        try { _sessionCts?.Dispose(); } catch { }
        try { _pipe.Dispose(); } catch { }
        try { _admission?.Dispose(); } catch { }
        try { _preLogin?.Dispose(); } catch { }
        try { _authentication?.Dispose(); } catch { }
        try { _context.Dispose(); } catch { }
        try { _lifetime.Dispose(); } catch { }
        try { ProbeSdkLog.CollectAndRemove(_logRoot); } catch { }
    }
}
