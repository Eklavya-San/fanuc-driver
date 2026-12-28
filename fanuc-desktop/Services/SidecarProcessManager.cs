using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;
using FanucStudio.Contracts.Yaml;

namespace FanucStudio.Desktop.Services;

public enum SidecarState
{
    Stopped,
    Starting,
    Running,
    Unresponsive,
    Crashed,
    Faulted
}

public sealed record SidecarExecutable(string ExecutablePath, string Arch, bool UseDotnetHost);

public sealed record SidecarLogEntry(DateTimeOffset TimestampUtc, string Stream, string Line);

public sealed class SidecarProcessManager : IAsyncDisposable
{
    public const int LogCapacity = 5000;
    public const int WatchdogMissThreshold = 3;

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShutdownGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WatchdogRequestTimeout = TimeSpan.FromSeconds(3);

    private readonly object _logGate = new();
    private readonly object _stateGate = new();
    private readonly Queue<SidecarLogEntry> _logRing = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly CrashBackoffPolicy _backoff;
    private readonly TimeSpan _watchdogInterval;
    private readonly TimeSpan _watchdogTimeout;
    private readonly Func<DriverArchitecture, SidecarExecutable> _executableResolver;

    private SidecarState _state = SidecarState.Stopped;
    private long _runEpoch;
    private Process? _process;
    private WindowsJobObject? _jobObject;
    private HttpClient? _httpClient;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private CancellationTokenSource? _restartCts;
    private Stopwatch? _uptime;
    private string? _lastConfigDir;
    private DriverArchitecture _lastArch = DriverArchitecture.Auto;
    private bool _lastSimulate;
    private volatile bool _stopping;
    private volatile bool _disposed;
    private int _consecutiveHealthMisses;
    private string? _currentToken;

    public SidecarState State
    {
        get
        {
            lock (_stateGate)
                return _state;
        }
    }
    public int? Port { get; private set; }
    public int? ProcessId => _process is { HasExited: false } p ? p.Id : null;
    public string? ActiveArch { get; private set; }
    public string? CurrentToken => _currentToken;
    public string? LastError { get; private set; }
    public HealthResponse? LastHealth { get; private set; }
    public TimeSpan Uptime => _uptime?.Elapsed ?? TimeSpan.Zero;
    public bool IsCrashLoopPaused => _backoff.IsPaused;

    public event EventHandler<SidecarState>? StateChanged;
    public event EventHandler<SidecarLogEntry>? LogLineReceived;
    public event EventHandler<HealthResponse>? HealthUpdated;
    public event EventHandler<int>? Exited;

    public SidecarProcessManager(
        CrashBackoffPolicy? backoff = null,
        TimeSpan? watchdogInterval = null,
        TimeSpan? watchdogTimeout = null,
        Func<DriverArchitecture, SidecarExecutable>? executableResolver = null)
    {
        _backoff = backoff ?? new CrashBackoffPolicy();
        _watchdogInterval = watchdogInterval ?? WatchdogInterval;
        _watchdogTimeout = watchdogTimeout ?? WatchdogRequestTimeout;
        _executableResolver = executableResolver ?? (arch => ResolveExecutable(arch));
    }

    public static SidecarExecutable ResolveExecutable(
        DriverArchitecture requested,
        string? baseDir = null,
        Func<string, bool>? fileExists = null,
        bool? isWindows = null)
    {
        var root = baseDir ?? AppContext.BaseDirectory;
        var exists = fileExists ?? File.Exists;
        var windows = isWindows ?? OperatingSystem.IsWindows();

        if (windows)
        {
            var x86 = Path.Combine(root, "drivers", "win-x86", "fanuc.exe");
            var x64 = Path.Combine(root, "drivers", "win-x64", "fanuc.exe");

            if (requested == DriverArchitecture.X64)
                return new SidecarExecutable(x64, "win-x64", UseDotnetHost: false);

            if (requested == DriverArchitecture.X86)
                return new SidecarExecutable(x86, "win-x86", UseDotnetHost: false);

            // Auto prefers win-x86 when bundled for broadest Fanuc FOCAS DLL compatibility.
            if (exists(x86))
                return new SidecarExecutable(x86, "win-x86", UseDotnetHost: false);

            if (exists(x64))
                return new SidecarExecutable(x64, "win-x64", UseDotnetHost: false);
        }
        else
        {
            var linux = Path.Combine(root, "drivers", "linux-x64", "fanuc");
            if (exists(linux))
                return new SidecarExecutable(linux, "linux-x64", UseDotnetHost: false);
        }

        // Dev fallback when running from source tree without bundled drivers/.
        var probe = new DirectoryInfo(root);
        while (probe is not null)
        {
            var debugDll = Path.Combine(probe.FullName, "fanuc", "bin", "Debug", "net9.0", "fanuc.dll");
            if (exists(debugDll))
                return new SidecarExecutable(debugDll, IntPtr.Size == 8 ? "x64" : "x86", UseDotnetHost: true);

            var releaseDll = Path.Combine(probe.FullName, "fanuc", "bin", "Release", "net9.0", "fanuc.dll");
            if (exists(releaseDll))
                return new SidecarExecutable(releaseDll, IntPtr.Size == 8 ? "x64" : "x86", UseDotnetHost: true);

            probe = probe.Parent;
        }

        var fallbackPath = windows
            ? Path.Combine(root, "drivers", requested == DriverArchitecture.X64 ? "win-x64" : "win-x86", "fanuc.exe")
            : Path.Combine(root, "drivers", "linux-x64", "fanuc");

        return new SidecarExecutable(fallbackPath, windows ? (requested == DriverArchitecture.X64 ? "win-x64" : "win-x86") : "linux-x64", UseDotnetHost: false);
    }

    public async Task StartAsync(
        string configDir,
        DriverArchitecture arch = DriverArchitecture.Auto,
        bool simulate = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(configDir);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CancelPendingRestart();
            await StopInternalAsync().ConfigureAwait(false);

            _lastConfigDir = Path.GetFullPath(configDir);
            _lastArch = arch;
            _lastSimulate = simulate;
            _stopping = false;
            _consecutiveHealthMisses = 0;
            LastError = null;
            LastHealth = null;
            long epoch;
            lock (_stateGate)
            {
                epoch = ++_runEpoch;
            }
            SetState(SidecarState.Starting);

            await StartInternalAsync(_lastConfigDir, arch, simulate, epoch, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            CancelPendingRestart();
            await StopInternalAsync().ConfigureAwait(false);
            SetState(SidecarState.Stopped);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task RestartAsync(
        string? configDir = null,
        DriverArchitecture? arch = null,
        bool? simulate = null,
        CancellationToken ct = default)
    {
        var dir = configDir ?? _lastConfigDir ?? throw new InvalidOperationException("No config directory has been configured yet.");
        await StartAsync(dir, arch ?? _lastArch, simulate ?? _lastSimulate, ct).ConfigureAwait(false);
    }

    public Task ForceRestartAsync(CancellationToken ct = default) => RestartAsync(ct: ct);

    public Task RetryAfterPauseAsync(CancellationToken ct = default)
    {
        _backoff.Reset();
        return RestartAsync(ct: ct);
    }

    public IReadOnlyList<SidecarLogEntry> GetLogSnapshot()
    {
        lock (_logGate)
            return [.. _logRing];
    }

    public IReadOnlyList<string> GetLastLogLines(int count)
    {
        if (count <= 0)
            return [];

        lock (_logGate)
        {
            var items = _logRing.ToArray();
            var start = Math.Max(0, items.Length - count);
            var result = new string[items.Length - start];
            for (var i = 0; i < result.Length; i++)
                result[i] = items[start + i].Line;
            return result;
        }
    }

    public void ClearLogs()
    {
        lock (_logGate)
            _logRing.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelPendingRestart();

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        _lifecycleGate.Dispose();
    }

    private async Task StartInternalAsync(
        string configDir,
        DriverArchitecture arch,
        bool simulate,
        long epoch,
        CancellationToken ct)
    {
        var exe = _executableResolver(arch);
        if (!File.Exists(exe.ExecutablePath))
        {
            LastError = $"Sidecar binary not found at '{exe.ExecutablePath}'.";
            ActiveArch = exe.Arch;
            SetState(SidecarState.Faulted);
            throw new FileNotFoundException(LastError, exe.ExecutablePath);
        }

        var token = GenerateBearerToken();
        _currentToken = token;
        ActiveArch = exe.Arch;

        var args = BuildArguments(exe, configDir, simulate);
        var psi = new ProcessStartInfo(exe.UseDotnetHost ? "dotnet" : exe.ExecutablePath)
        {
            Arguments = args,
            WorkingDirectory = configDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (exe.UseDotnetHost)
            psi.Environment["DOTNET_ROLL_FORWARD"] = "Major";

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        var readyTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startupCompleted = false;
        var exitedBeforeStartup = false;

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;

            AppendLog("stdout", e.Data, token);

            if (e.Data.StartsWith("IPC_READY ", StringComparison.Ordinal))
            {
                var json = e.Data["IPC_READY ".Length..];
                try
                {
                    var ready = IpcJson.Deserialize<IpcReadyMessage>(json);
                    if (ready is { Port: > 0 and <= 65535 })
                        readyTcs.TrySetResult(ready.Port);
                    else
                        readyTcs.TrySetException(new InvalidOperationException($"Invalid IPC_READY port payload: {SecretRedactor.RedactLogLine(json)}"));
                }
                catch (Exception ex)
                {
                    readyTcs.TrySetException(new InvalidOperationException($"Failed to parse IPC_READY: {ex.Message}", ex));
                }
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                AppendLog("stderr", e.Data, token);
        };

        process.Exited += (_, _) =>
        {
            bool handleCrash;
            lock (_stateGate)
            {
                if (!startupCompleted)
                {
                    exitedBeforeStartup = true;
                    handleCrash = false;
                }
                else
                {
                    handleCrash = true;
                }
            }

            if (!handleCrash)
            {
                var exitCode = SafeGetExitCode(process);
                readyTcs.TrySetException(new InvalidOperationException($"Sidecar exited before IPC_READY with code {exitCode}."));
                return;
            }

            HandleProcessExited(process, epoch);
        };

        if (!process.Start())
        {
            process.Dispose();
            LastError = "Failed to start sidecar process.";
            SetState(SidecarState.Faulted);
            throw new InvalidOperationException(LastError);
        }

        _process = process;
        _jobObject = new WindowsJobObject();
        _jobObject.AssignProcess(process);

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            // Deliver Bearer token strictly over redirected stdin and keep stdin open as parent-death signal.
            await process.StandardInput.WriteLineAsync(IpcJson.Serialize(new IpcTokenMessage(token))).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);

            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startupCts.CancelAfter(StartupTimeout);

            var port = await readyTcs.Task.WaitAsync(startupCts.Token).ConfigureAwait(false);
            Port = port;
            _uptime = Stopwatch.StartNew();

            var http = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = _watchdogTimeout
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            _httpClient = http;

            bool diedDuringHandshake;
            lock (_stateGate)
            {
                diedDuringHandshake = exitedBeforeStartup || process.HasExited || epoch != _runEpoch || _stopping || _disposed;
                if (!diedDuringHandshake)
                    startupCompleted = true;
            }

            if (diedDuringHandshake)
                throw new InvalidOperationException($"Sidecar exited during startup with code {SafeGetExitCode(process)}.");

            SetState(SidecarState.Running);
            StartWatchdog(http, epoch);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            await StopInternalAsync().ConfigureAwait(false);
            SetState(SidecarState.Faulted);
            throw;
        }
    }

    private async Task StopInternalAsync(long? expectedEpoch = null, bool sendShutdownHttp = true)
    {
        lock (_stateGate)
        {
            if (expectedEpoch.HasValue && expectedEpoch.Value != _runEpoch)
                return;

            _stopping = true;
            _runEpoch++;
        }

        var watchdogCts = _watchdogCts;
        var watchdogTask = _watchdogTask;
        _watchdogCts = null;
        _watchdogTask = null;

        if (watchdogCts is not null)
        {
            watchdogCts.Cancel();
            if (watchdogTask is not null)
            {
                try
                {
                    await watchdogTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
            watchdogCts.Dispose();
        }

        var process = _process;
        var http = _httpClient;
        var job = _jobObject;

        _process = null;
        _httpClient = null;
        _jobObject = null;
        _uptime = null;
        Port = null;
        _currentToken = null;

        if (process is not null)
        {
            try
            {
                if (sendShutdownHttp && !process.HasExited && http is not null)
                {
                    try
                    {
                        using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        using var _ = await http.PostAsync("/shutdown", null, shutdownCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                if (!process.HasExited)
                {
                    try
                    {
                        using var graceCts = new CancellationTokenSource(ShutdownGracePeriod);
                        await process.WaitForExitAsync(graceCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        TryKill(process);
                    }
                }
            }
            finally
            {
                try
                {
                    process.StandardInput.Dispose();
                }
                catch
                {
                }

                process.Dispose();
            }
        }

        http?.Dispose();
        job?.Dispose();
    }

    private void StartWatchdog(HttpClient http, long epoch)
    {
        var cts = new CancellationTokenSource();
        _watchdogCts = cts;
        _watchdogTask = Task.Run(() => RunWatchdogAsync(http, epoch, cts.Token), CancellationToken.None);
    }

    private async Task RunWatchdogAsync(HttpClient http, long epoch, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(_watchdogInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    using var resp = await http.GetAsync("/health", ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        var health = IpcJson.Deserialize<HealthResponse>(body);
                        _consecutiveHealthMisses = 0;

                        bool isCurrent;
                        lock (_stateGate)
                            isCurrent = epoch == _runEpoch && !_stopping && !_disposed;
                        if (!isCurrent)
                            break;

                        if (health is not null)
                        {
                            LastHealth = health;
                            HealthUpdated?.Invoke(this, health);
                        }

                        if (State == SidecarState.Unresponsive)
                            SetState(SidecarState.Running);

                        continue;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                }

                var misses = Interlocked.Increment(ref _consecutiveHealthMisses);
                bool markUnresponsive;
                lock (_stateGate)
                {
                    markUnresponsive = epoch == _runEpoch && !_stopping && !_disposed &&
                                       misses >= WatchdogMissThreshold && _state == SidecarState.Running;
                    if (markUnresponsive)
                        LastError = $"Sidecar /health did not respond for {misses} consecutive checks.";
                }

                if (markUnresponsive)
                    SetState(SidecarState.Unresponsive);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void HandleProcessExited(Process exitedProcess, long epoch)
    {
        int exitCode;
        TimeSpan? delay;
        CancellationTokenSource? restartCts = null;
        CancellationToken restartToken = default;

        lock (_stateGate)
        {
            if (epoch != _runEpoch || _stopping || _disposed || !ReferenceEquals(exitedProcess, _process))
                return;

            exitCode = SafeGetExitCode(exitedProcess);
            LastError = $"Sidecar exited unexpectedly with code {exitCode}.";
            delay = _backoff.RecordCrash();

            if (delay is not null)
            {
                _restartCts?.Cancel();
                restartCts = new CancellationTokenSource();
                _restartCts = restartCts;
                restartToken = restartCts.Token;
            }
        }

        SetState(SidecarState.Crashed);
        Exited?.Invoke(this, exitCode);

        if (delay is null)
        {
            _ = Task.Run(async () =>
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await StopInternalAsync(expectedEpoch: epoch, sendShutdownHttp: false).ConfigureAwait(false);
                    bool transitionToFaulted;
                    lock (_stateGate)
                        transitionToFaulted = _state == SidecarState.Crashed && !_disposed;
                    if (transitionToFaulted)
                        SetState(SidecarState.Faulted);
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }, CancellationToken.None);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                long scheduledEpoch;
                await _lifecycleGate.WaitAsync(restartToken).ConfigureAwait(false);
                try
                {
                    await StopInternalAsync(expectedEpoch: epoch, sendShutdownHttp: false).ConfigureAwait(false);
                    lock (_stateGate)
                        scheduledEpoch = _runEpoch;
                }
                finally
                {
                    _lifecycleGate.Release();
                }

                await Task.Delay(delay.Value, restartToken).ConfigureAwait(false);

                await _lifecycleGate.WaitAsync(restartToken).ConfigureAwait(false);
                try
                {
                    if (_disposed || restartToken.IsCancellationRequested)
                        return;

                    string? configDir;
                    DriverArchitecture arch;
                    bool simulate;
                    long newEpoch;
                    lock (_stateGate)
                    {
                        if (_runEpoch != scheduledEpoch || _disposed || restartToken.IsCancellationRequested)
                            return;

                        configDir = _lastConfigDir;
                        arch = _lastArch;
                        simulate = _lastSimulate;
                        if (configDir is null)
                            return;

                        _stopping = false;
                        _consecutiveHealthMisses = 0;
                        newEpoch = ++_runEpoch;
                    }

                    SetState(SidecarState.Starting);
                    await StartInternalAsync(configDir, arch, simulate, newEpoch, restartToken).ConfigureAwait(false);
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                bool reportFault;
                lock (_stateGate)
                {
                    reportFault = !_disposed && !restartToken.IsCancellationRequested;
                    if (reportFault)
                        LastError = ex.Message;
                }

                if (reportFault)
                    SetState(SidecarState.Faulted);
            }
            finally
            {
                lock (_stateGate)
                {
                    if (ReferenceEquals(_restartCts, restartCts))
                        _restartCts = null;
                }
                restartCts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void CancelPendingRestart()
    {
        CancellationTokenSource? existing;
        lock (_stateGate)
        {
            existing = _restartCts;
            _restartCts = null;
        }

        // Only cancel here; the owning restart task disposes the CTS in its finally block.
        existing?.Cancel();
    }

    private void AppendLog(string stream, string rawLine, string liveToken)
    {
        var sanitized = SecretRedactor.RedactLogLine(rawLine);
        if (!string.IsNullOrEmpty(liveToken) && sanitized.Contains(liveToken, StringComparison.OrdinalIgnoreCase))
            sanitized = sanitized.Replace(liveToken, SecretRedactor.Mask, StringComparison.OrdinalIgnoreCase);

        var entry = new SidecarLogEntry(DateTimeOffset.UtcNow, stream, sanitized);
        lock (_logGate)
        {
            if (_logRing.Count >= LogCapacity)
                _logRing.Dequeue();
            _logRing.Enqueue(entry);
        }

        LogLineReceived?.Invoke(this, entry);
    }

    private void SetState(SidecarState newState)
    {
        EventHandler<SidecarState>? handler;
        lock (_stateGate)
        {
            if (_state == newState)
                return;

            _state = newState;
            handler = StateChanged;
        }

        handler?.Invoke(this, newState);
    }

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static string GenerateBearerToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static string BuildArguments(SidecarExecutable exe, string configDir, bool simulate)
    {
        var simFlag = simulate ? " --simulate" : string.Empty;
        var baseArgs = $"--config-dir \"{configDir}\" --ipc-port 0{simFlag}";
        return exe.UseDotnetHost ? $"\"{exe.ExecutablePath}\" {baseArgs}" : baseArgs;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }
}
