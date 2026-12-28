using Avalonia.Threading;
using FanucStudio.Contracts.Models;
using Newtonsoft.Json.Linq;

namespace FanucStudio.Desktop.Services;

public interface ITelemetryDispatchTimer : IDisposable
{
    event EventHandler? Tick;
    void Start();
    void Stop();
}

public sealed class AvaloniaDispatchTimer : ITelemetryDispatchTimer
{
    private readonly DispatcherTimer _timer;

    public event EventHandler? Tick;

    public AvaloniaDispatchTimer(TimeSpan? interval = null)
    {
        _timer = new DispatcherTimer
        {
            Interval = interval ?? TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += (_, e) => Tick?.Invoke(this, e);
    }

    public void Start() => _timer.Start();
    public void Stop() => _timer.Stop();
    public void Dispose() => _timer.Stop();
}

public readonly record struct TelemetryKey(string MachineId, int? Path, string Veneer, string? SliceKey);

public sealed record FocasFailedMethod(string Method, int? Rc);

public sealed record FocasPerfSnapshot(
    double SweepMs,
    int InvocationCount,
    string MaxMethod,
    double MaxMs,
    double MinMs,
    double AvgMs,
    double SumMs,
    IReadOnlyList<FocasFailedMethod> FailedMethods);

public sealed record TelemetryEntrySnapshot(
    TelemetryKey Key,
    JToken? Data,
    double? DeltaMs,
    long TimestampMs,
    DateTimeOffset LastArrivedAtUtc,
    bool IsStale);

public sealed record MachineTelemetrySnapshot(
    string MachineId,
    string Status,
    string? Stage,
    string? Error,
    long Sequence,
    long StatusTimestampMs,
    bool? Online,
    bool? Healthy,
    long? UptimeMs,
    int ConfiguredSweepMs,
    double? ObservedSweepMs,
    double EffectiveSweepMs,
    int SweepCount,
    DateTimeOffset? LastSweepAtUtc,
    DateTimeOffset? OfflineSinceUtc,
    bool IsStale,
    bool MotionReadoutsCleared,
    JObject? SysInfo,
    DateTimeOffset? SysInfoLastArrivedAtUtc,
    string? Mode,
    string? Execution,
    int? Emergency,
    int? Alarm,
    string? ActiveProgram,
    int? PartsProduced,
    int? PartsRemaining,
    long? CycleTimeMs,
    double? SpindleRpm,
    double? SpindleLoad,
    double? Feed,
    int? FeedOverride,
    int? RapidOverride,
    int? SpindleOverride,
    FocasPerfSnapshot? FocasPerf);

public sealed class TelemetryStore : IDisposable
{
    private const double EwmaAlpha = 0.3;
    private const double MinStaleMs = 5000.0;
    private const double MinClearMs = 30000.0;
    private const int DefaultSweepMs = 1000;

    private readonly object _gate = new();
    private readonly Dictionary<string, MachineState> _machines = new(StringComparer.Ordinal);
    private readonly Dictionary<TelemetryKey, StoredEntry> _entries = new();
    private readonly Dictionary<string, (bool IsStale, bool Cleared)> _lastNotifiedFlags = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly ITelemetryDispatchTimer? _timer;

    private int _dirty;
    private bool _disposed;

    public event EventHandler? SnapshotUpdated;

    public TelemetryStore(Func<DateTimeOffset>? clock = null, ITelemetryDispatchTimer? timer = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _timer = timer;

        if (_timer is not null)
        {
            _timer.Tick += OnTimerTick;
            _timer.Start();
        }
    }

    public static TelemetryStore CreateWithDispatcherTimer(Func<DateTimeOffset>? clock = null) =>
        new(clock, new AvaloniaDispatchTimer(TimeSpan.FromMilliseconds(100)));

    public void ConfigureMachine(string machineId, int configuredSweepMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);

        lock (_gate)
        {
            var state = GetOrCreateMachine(machineId);
            state.ConfiguredSweepMs = Math.Max(50, configuredSweepMs);
            MarkDirty();
        }
    }

    public void Ingest(IpcEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (string.IsNullOrWhiteSpace(envelope.MachineId))
            return;

        var now = _clock();

        lock (_gate)
        {
            var machine = GetOrCreateMachine(envelope.MachineId);

            switch (envelope.Kind)
            {
                case "status":
                    IngestStatus(machine, envelope, now);
                    break;

                case "sweep":
                    IngestSweep(machine, envelope, now);
                    break;

                case "data":
                    IngestData(machine, envelope, now);
                    break;
            }
        }
    }

    public void MarkSidecarOffline()
    {
        var now = _clock();

        lock (_gate)
        {
            foreach (var machine in _machines.Values)
            {
                machine.Online = false;
                machine.Healthy = false;
                machine.OfflineSinceUtc ??= now;
                machine.ForceMotionCleared = true;
                machine.HasStatusSequence = false;
                machine.Sequence = 0;
            }

            MarkDirty();
        }
    }

    public void RemoveMachine(string machineId)
    {
        lock (_gate)
        {
            _machines.Remove(machineId);
            _lastNotifiedFlags.Remove(machineId);
            foreach (var key in _entries.Keys.Where(k => string.Equals(k.MachineId, machineId, StringComparison.Ordinal)).ToList())
            {
                _entries.Remove(key);
            }
            MarkDirty();
        }
    }

    public MachineTelemetrySnapshot? GetMachineSnapshot(string machineId)
    {
        var now = _clock();
        lock (_gate)
        {
            return _machines.TryGetValue(machineId, out var machine)
                ? BuildMachineSnapshot(machine, now)
                : null;
        }
    }

    public IReadOnlyList<MachineTelemetrySnapshot> GetAllMachineSnapshots()
    {
        var now = _clock();
        lock (_gate)
        {
            return _machines.Values
                .OrderBy(m => m.MachineId, StringComparer.Ordinal)
                .Select(m => BuildMachineSnapshot(m, now))
                .ToArray();
        }
    }

    public bool TryGetEntry(TelemetryKey key, out TelemetryEntrySnapshot? entry)
    {
        var now = _clock();
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var stored))
            {
                entry = null;
                return false;
            }

            _machines.TryGetValue(key.MachineId, out var machine);
            var isStale = EvaluateEntryStale(stored, machine, now);
            entry = new TelemetryEntrySnapshot(
                key,
                stored.Data?.DeepClone(),
                stored.DeltaMs,
                stored.TimestampMs,
                stored.LastArrivedAtUtc,
                isStale);
            return true;
        }
    }

    public IReadOnlyList<TelemetryEntrySnapshot> GetEntriesForMachine(string machineId)
    {
        var now = _clock();
        lock (_gate)
        {
            _machines.TryGetValue(machineId, out var machine);
            return _entries.Values
                .Where(e => string.Equals(e.Key.MachineId, machineId, StringComparison.Ordinal))
                .Select(stored => new TelemetryEntrySnapshot(
                    stored.Key,
                    stored.Data?.DeepClone(),
                    stored.DeltaMs,
                    stored.TimestampMs,
                    stored.LastArrivedAtUtc,
                    EvaluateEntryStale(stored, machine, now)))
                .ToArray();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_timer is not null)
        {
            _timer.Tick -= OnTimerTick;
            _timer.Stop();
            _timer.Dispose();
        }
    }

    private void IngestStatus(MachineState machine, IpcEnvelope envelope, DateTimeOffset now)
    {
        if (envelope.Sequence.HasValue && machine.HasStatusSequence && envelope.Sequence.Value <= machine.Sequence)
            return;

        if (envelope.Sequence.HasValue)
        {
            machine.Sequence = envelope.Sequence.Value;
            machine.HasStatusSequence = true;
        }

        machine.Status = envelope.Status?.ToLowerInvariant() ?? machine.Status;
        machine.Stage = envelope.Stage;
        machine.Error = envelope.Error;
        machine.StatusTimestampMs = envelope.TimestampMs;

        if (machine.Status is "offline" or "failed")
        {
            machine.Online = false;
            machine.OfflineSinceUtc ??= now;
        }

        MarkDirty();
    }

    private void IngestSweep(MachineState machine, IpcEnvelope envelope, DateTimeOffset now)
    {
        machine.SweepCount++;
        if (machine.LastSweepAtUtc.HasValue)
        {
            var gapMs = Math.Max(0.0, (now - machine.LastSweepAtUtc.Value).TotalMilliseconds);
            machine.ObservedSweepMs = machine.ObservedSweepMs.HasValue
                ? EwmaAlpha * gapMs + (1.0 - EwmaAlpha) * machine.ObservedSweepMs.Value
                : gapMs;
        }

        machine.LastSweepAtUtc = now;
        machine.LastActivityUtc = now;
        machine.Online = envelope.Online;
        machine.Healthy = envelope.Healthy;
        machine.UptimeMs = envelope.UptimeMs;

        if (envelope.Online == false)
        {
            machine.OfflineSinceUtc ??= now;
        }
        else if (envelope.Online == true)
        {
            machine.OfflineSinceUtc = null;
            machine.ForceMotionCleared = false;
        }

        MarkDirty();
    }

    private void IngestData(MachineState machine, IpcEnvelope envelope, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(envelope.Veneer))
            return;

        var token = envelope.Data switch
        {
            JToken jt => jt,
            null => null,
            _ => JToken.FromObject(envelope.Data)
        };

        var key = new TelemetryKey(envelope.MachineId, envelope.Path, envelope.Veneer, envelope.SliceKey);
        _entries[key] = new StoredEntry(key, token, envelope.DeltaMs, envelope.TimestampMs, now);
        machine.LastActivityUtc = now;

        if (token is JObject obj)
        {
            switch (envelope.Veneer)
            {
                case VeneerNames.Machine:
                    machine.SysInfo = (JObject)obj.DeepClone();
                    machine.SysInfoLastArrivedAtUtc = now;
                    break;

                case VeneerNames.State:
                    machine.Mode = obj["mode"]?.Value<string>();
                    machine.Execution = obj["execution"]?.Value<string>();
                    machine.Emergency = obj["emergency"]?.Value<int?>();
                    machine.Alarm = obj["alarm"]?.Value<int?>();
                    if (obj["override"] is JObject ov)
                    {
                        machine.FeedOverride = ov["feed"]?.Value<int?>();
                        machine.RapidOverride = ov["rapid"]?.Value<int?>();
                        machine.SpindleOverride = ov["spindle"]?.Value<int?>();
                    }
                    break;

                case VeneerNames.Production:
                    machine.ActiveProgram =
                        obj["program"]?["executing"]?["name"]?.Value<string>() is { } execName &&
                        !string.Equals(execName, "UNAVAILABLE", StringComparison.OrdinalIgnoreCase)
                            ? execName
                            : obj["program"]?["current"]?["name"]?.Value<string>();
                    machine.PartsProduced = obj["pieces"]?["produced"]?.Value<int?>();
                    machine.PartsRemaining = obj["pieces"]?["remaining"]?.Value<int?>();
                    machine.CycleTimeMs = obj["timers"]?["cycle_time_ms"]?.Value<long?>();
                    break;

                case VeneerNames.Axis:
                    machine.Feed = obj["feed"]?.Value<double?>();
                    break;

                case VeneerNames.Spindle:
                    machine.SpindleRpm = obj["speed"]?.Value<double?>();
                    machine.SpindleLoad = obj["load"]?.Value<double?>();
                    break;

                case VeneerNames.FocasPerf:
                    machine.FocasPerf = ParseFocasPerf(obj);
                    break;
            }
        }

        MarkDirty();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var shouldNotify = Interlocked.Exchange(ref _dirty, 0) == 1;
        var now = _clock();

        lock (_gate)
        {
            foreach (var machine in _machines.Values)
            {
                var (isStale, cleared) = EvaluateMachineFreshness(machine, now);
                if (!_lastNotifiedFlags.TryGetValue(machine.MachineId, out var prev) ||
                    prev.IsStale != isStale ||
                    prev.Cleared != cleared)
                {
                    _lastNotifiedFlags[machine.MachineId] = (isStale, cleared);
                    shouldNotify = true;
                }
            }
        }

        if (shouldNotify)
            SnapshotUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    private MachineState GetOrCreateMachine(string machineId)
    {
        if (!_machines.TryGetValue(machineId, out var state))
        {
            state = new MachineState(machineId, DefaultSweepMs);
            _machines[machineId] = state;
        }

        return state;
    }

    private static (bool IsStale, bool MotionCleared) EvaluateMachineFreshness(MachineState machine, DateTimeOffset now)
    {
        var effectiveSweepMs = machine.EffectiveSweepMs;
        var staleThresholdMs = Math.Max(3.0 * effectiveSweepMs, MinStaleMs);
        var clearThresholdMs = Math.Max(10.0 * effectiveSweepMs, MinClearMs);

        var ageMs = machine.LastActivityUtc.HasValue
            ? (now - machine.LastActivityUtc.Value).TotalMilliseconds
            : double.PositiveInfinity;

        var offlineMs = machine.OfflineSinceUtc.HasValue
            ? (now - machine.OfflineSinceUtc.Value).TotalMilliseconds
            : 0.0;

        var isStale = machine.Online == false || ageMs > staleThresholdMs;
        var cleared = machine.ForceMotionCleared ||
                      (machine.OfflineSinceUtc.HasValue && offlineMs >= clearThresholdMs) ||
                      (machine.LastActivityUtc.HasValue && ageMs >= clearThresholdMs);

        return (isStale, cleared);
    }

    private static bool EvaluateEntryStale(StoredEntry entry, MachineState? machine, DateTimeOffset now)
    {
        if (machine?.Online == false)
            return true;

        var effectiveSweepMs = machine?.EffectiveSweepMs ?? DefaultSweepMs;
        var staleThresholdMs = Math.Max(3.0 * effectiveSweepMs, MinStaleMs);
        return (now - entry.LastArrivedAtUtc).TotalMilliseconds > staleThresholdMs;
    }

    private static MachineTelemetrySnapshot BuildMachineSnapshot(MachineState m, DateTimeOffset now)
    {
        var (isStale, cleared) = EvaluateMachineFreshness(m, now);

        return new MachineTelemetrySnapshot(
            MachineId: m.MachineId,
            Status: m.Status,
            Stage: m.Stage,
            Error: m.Error,
            Sequence: m.Sequence,
            StatusTimestampMs: m.StatusTimestampMs,
            Online: m.Online,
            Healthy: m.Healthy,
            UptimeMs: m.UptimeMs,
            ConfiguredSweepMs: m.ConfiguredSweepMs,
            ObservedSweepMs: m.ObservedSweepMs,
            EffectiveSweepMs: m.EffectiveSweepMs,
            SweepCount: m.SweepCount,
            LastSweepAtUtc: m.LastSweepAtUtc,
            OfflineSinceUtc: m.OfflineSinceUtc,
            IsStale: isStale,
            MotionReadoutsCleared: cleared,
            SysInfo: m.SysInfo is null ? null : (JObject)m.SysInfo.DeepClone(),
            SysInfoLastArrivedAtUtc: m.SysInfoLastArrivedAtUtc,
            Mode: m.Mode,
            Execution: m.Execution,
            Emergency: m.Emergency,
            Alarm: m.Alarm,
            ActiveProgram: m.ActiveProgram,
            PartsProduced: m.PartsProduced,
            PartsRemaining: m.PartsRemaining,
            CycleTimeMs: m.CycleTimeMs,
            SpindleRpm: cleared ? null : m.SpindleRpm,
            SpindleLoad: cleared ? null : m.SpindleLoad,
            Feed: cleared ? null : m.Feed,
            FeedOverride: cleared ? null : m.FeedOverride,
            RapidOverride: cleared ? null : m.RapidOverride,
            SpindleOverride: cleared ? null : m.SpindleOverride,
            FocasPerf: m.FocasPerf);
    }

    private static FocasPerfSnapshot ParseFocasPerf(JObject obj)
    {
        var inv = obj["invocation"] as JObject;
        var failedMethods = inv?["failed_methods"] is JArray arr
            ? arr.Select(ParseFailedMethod).Where(m => m is not null).Cast<FocasFailedMethod>().ToArray()
            : [];

        return new FocasPerfSnapshot(
            SweepMs: obj["sweep_ms"]?.Value<double?>() ?? 0.0,
            InvocationCount: inv?["count"]?.Value<int?>() ?? 0,
            MaxMethod: inv?["max_method"]?.Value<string>() ?? "none",
            MaxMs: inv?["max_ms"]?.Value<double?>() ?? 0.0,
            MinMs: inv?["min_ms"]?.Value<double?>() ?? 0.0,
            AvgMs: inv?["avg_ms"]?.Value<double?>() ?? 0.0,
            SumMs: inv?["sum_ms"]?.Value<double?>() ?? 0.0,
            FailedMethods: failedMethods);
    }

    private static FocasFailedMethod? ParseFailedMethod(JToken token)
    {
        if (token is JObject failedObj)
        {
            var method = failedObj["method"]?.Value<string>();
            if (string.IsNullOrEmpty(method))
                return null;

            return new FocasFailedMethod(method, failedObj["rc"]?.Value<int?>());
        }

        var text = token.ToString();
        return string.IsNullOrEmpty(text) ? null : new FocasFailedMethod(text, null);
    }

    private sealed record StoredEntry(
        TelemetryKey Key,
        JToken? Data,
        double? DeltaMs,
        long TimestampMs,
        DateTimeOffset LastArrivedAtUtc);

    private sealed class MachineState(string machineId, int configuredSweepMs)
    {
        public string MachineId { get; } = machineId;
        public int ConfiguredSweepMs { get; set; } = configuredSweepMs;
        public string Status { get; set; } = "unknown";
        public string? Stage { get; set; }
        public string? Error { get; set; }
        public long Sequence { get; set; }
        public bool HasStatusSequence { get; set; }
        public long StatusTimestampMs { get; set; }
        public bool? Online { get; set; }
        public bool? Healthy { get; set; }
        public long? UptimeMs { get; set; }
        public double? ObservedSweepMs { get; set; }
        public int SweepCount { get; set; }
        public DateTimeOffset? LastSweepAtUtc { get; set; }
        public DateTimeOffset? LastActivityUtc { get; set; }
        public DateTimeOffset? OfflineSinceUtc { get; set; }
        public bool ForceMotionCleared { get; set; }
        public JObject? SysInfo { get; set; }
        public DateTimeOffset? SysInfoLastArrivedAtUtc { get; set; }
        public string? Mode { get; set; }
        public string? Execution { get; set; }
        public int? Emergency { get; set; }
        public int? Alarm { get; set; }
        public string? ActiveProgram { get; set; }
        public int? PartsProduced { get; set; }
        public int? PartsRemaining { get; set; }
        public long? CycleTimeMs { get; set; }
        public double? SpindleRpm { get; set; }
        public double? SpindleLoad { get; set; }
        public double? Feed { get; set; }
        public int? FeedOverride { get; set; }
        public int? RapidOverride { get; set; }
        public int? SpindleOverride { get; set; }
        public FocasPerfSnapshot? FocasPerf { get; set; }

        public double EffectiveSweepMs => ObservedSweepMs ?? ConfiguredSweepMs;
    }
}
