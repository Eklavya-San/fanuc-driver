using FanucStudio.Contracts.Models;
using FanucStudio.Desktop.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanucStudio.Tests;

public sealed class TelemetryStoreTests
{
    private sealed class ManualTimer : ITelemetryDispatchTimer
    {
        public bool Started { get; private set; }
        public event EventHandler? Tick;
        public void Start() => Started = true;
        public void Stop() => Started = false;
        public void RaiseTick() => Tick?.Invoke(this, EventArgs.Empty);
        public void Dispose() => Started = false;
    }

    [Fact]
    public void Slow_machine_sweeping_at_4s_stays_fresh_past_5s_via_ewma_observed_sweep_ms()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now, timer: new ManualTimer());
        store.ConfigureMachine("Slow-01", configuredSweepMs: 1000);

        // First sweep: falls back to configured 1000ms.
        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Slow-01", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });
        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Slow-01",
            Veneer = VeneerNames.State,
            Path = 1,
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"ACTIVE","override":{"feed":100,"rapid":100,"spindle":100}}""")
        });

        var s1 = store.GetMachineSnapshot("Slow-01")!;
        Assert.Equal(1000, s1.EffectiveSweepMs);

        // Second sweep 4s later: observedSweepMs initialized to 4000ms.
        now = now.AddSeconds(4);
        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Slow-01", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });
        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Slow-01",
            Veneer = VeneerNames.State,
            Path = 1,
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"ACTIVE","override":{"feed":90,"rapid":100,"spindle":100}}""")
        });

        var s2 = store.GetMachineSnapshot("Slow-01")!;
        Assert.Equal(4000, s2.ObservedSweepMs);

        // Third sweep 6s later: EWMA = 0.3 * 6000 + 0.7 * 4000 = 4600ms.
        now = now.AddSeconds(6);
        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Slow-01", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });
        var s3 = store.GetMachineSnapshot("Slow-01")!;
        Assert.Equal(4600, s3.ObservedSweepMs!.Value, precision: 2);

        // 8s after last sweep (> 5s default, < 3 * 4600 = 13800ms) -> still Fresh!
        now = now.AddSeconds(8);
        var sFresh = store.GetMachineSnapshot("Slow-01")!;
        Assert.False(sFresh.IsStale);

        // 14s after last sweep (> 13800ms) -> Stale!
        now = now.AddSeconds(6);
        var sStale = store.GetMachineSnapshot("Slow-01")!;
        Assert.True(sStale.IsStale);
    }

    [Fact]
    public void Online_false_marks_stale_immediately()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now, timer: new ManualTimer());

        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.Spindle,
            Path = 1,
            SliceKey = "S",
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"speed":2400,"load":30.5}""")
        });

        store.Ingest(new IpcEnvelope
        {
            Kind = "sweep",
            MachineId = "Mill-01",
            Online = false,
            Healthy = false,
            TimestampMs = now.ToUnixTimeMilliseconds()
        });

        var snap = store.GetMachineSnapshot("Mill-01")!;
        Assert.True(snap.IsStale);
        Assert.False(snap.MotionReadoutsCleared);
        Assert.Equal(2400, snap.SpindleRpm);
    }

    [Fact]
    public void Offline_past_clear_threshold_clears_motion_readouts_while_keeping_static_sysinfo()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now, timer: new ManualTimer());
        store.ConfigureMachine("Mill-01", configuredSweepMs: 4000);

        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.Machine,
            Path = 1,
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"model":"MODEL B","cnc_type":"Series 30i"}""")
        });
        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.State,
            Path = 1,
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"ACTIVE","override":{"feed":100,"rapid":50,"spindle":80}}""")
        });
        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.Axis,
            Path = 1,
            SliceKey = "X",
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"name":"X","feed":450,"load":22.0}""")
        });
        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.Spindle,
            Path = 1,
            SliceKey = "S",
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"name":"S","speed":3000,"load":45.0}""")
        });

        // Two sweeps 4s apart -> observedSweepMs = 4000ms -> clear threshold = max(10 * 4000, 30000) = 40000ms.
        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Mill-01", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });
        now = now.AddSeconds(4);
        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Mill-01", Online = false, Healthy = false, TimestampMs = now.ToUnixTimeMilliseconds() });

        // At 35s offline (< 40s threshold): stale, but readouts not cleared yet.
        now = now.AddSeconds(35);
        var beforeClear = store.GetMachineSnapshot("Mill-01")!;
        Assert.True(beforeClear.IsStale);
        Assert.False(beforeClear.MotionReadoutsCleared);
        Assert.Equal(3000, beforeClear.SpindleRpm);

        // At 41s offline (>= 40s threshold): motion readouts cleared, static SysInfo preserved.
        now = now.AddSeconds(6);
        var afterClear = store.GetMachineSnapshot("Mill-01")!;
        Assert.True(afterClear.IsStale);
        Assert.True(afterClear.MotionReadoutsCleared);
        Assert.Null(afterClear.SpindleRpm);
        Assert.Null(afterClear.SpindleLoad);
        Assert.Null(afterClear.Feed);
        Assert.Null(afterClear.FeedOverride);
        Assert.Null(afterClear.RapidOverride);
        Assert.Null(afterClear.SpindleOverride);
        Assert.NotNull(afterClear.SysInfo);
        Assert.Equal("MODEL B", afterClear.SysInfo!["model"]?.Value<string>());
    }

    [Fact]
    public void Status_sequence_deduplication_ignores_stale_sequences_and_records_failed_state()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now, timer: new ManualTimer());

        store.Ingest(new IpcEnvelope
        {
            Kind = "status",
            MachineId = "Bad-02",
            Sequence = 10,
            Status = "failed",
            Stage = "transport",
            Error = "Invalid transport",
            TimestampMs = now.ToUnixTimeMilliseconds()
        });

        // Lower and equal sequences must be ignored.
        store.Ingest(new IpcEnvelope { Kind = "status", MachineId = "Bad-02", Sequence = 9, Status = "ok", TimestampMs = now.ToUnixTimeMilliseconds() });
        store.Ingest(new IpcEnvelope { Kind = "status", MachineId = "Bad-02", Sequence = 10, Status = "initializing", TimestampMs = now.ToUnixTimeMilliseconds() });

        var snap = store.GetMachineSnapshot("Bad-02")!;
        Assert.Equal("failed", snap.Status);
        Assert.Equal("transport", snap.Stage);
        Assert.Equal("Invalid transport", snap.Error);
        Assert.Equal(10, snap.Sequence);
    }

    [Fact]
    public void FocasPerf_failed_methods_is_machine_level_only_and_never_taints_entries()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now, timer: new ManualTimer());

        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.Macro,
            Path = 1,
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"m100":{"address":100,"value":42.5}}""")
        });

        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.FocasPerf,
            TimestampMs = now.ToUnixTimeMilliseconds(),
            Data = JObject.Parse("""{"sweep_ms":12,"invocation":{"count":5,"max_method":"cnc_rdmacro","max_ms":8,"min_ms":1,"avg_ms":3,"sum_ms":12,"failed_methods":[{"method":"cnc_rdmacro","rc":-16}]}}""")
        });

        var snap = store.GetMachineSnapshot("Mill-01")!;
        Assert.NotNull(snap.FocasPerf);
        Assert.Equal([new FocasFailedMethod("cnc_rdmacro", -16)], snap.FocasPerf!.FailedMethods);

        Assert.True(store.TryGetEntry(new TelemetryKey("Mill-01", 1, VeneerNames.Macro, null), out var macroEntry));
        Assert.False(macroEntry!.IsStale);
    }

    [Fact]
    public void MarkSidecarOffline_resets_status_sequence_so_restarted_sidecar_updates_are_accepted()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now, timer: new ManualTimer());

        store.Ingest(new IpcEnvelope
        {
            Kind = "status",
            MachineId = "Mill-01",
            Sequence = 15,
            Status = "ok",
            TimestampMs = now.ToUnixTimeMilliseconds()
        });

        store.MarkSidecarOffline();

        store.Ingest(new IpcEnvelope
        {
            Kind = "status",
            MachineId = "Mill-01",
            Sequence = 1,
            Status = "failed",
            Stage = "transport",
            Error = "Restart failure",
            TimestampMs = now.AddSeconds(1).ToUnixTimeMilliseconds()
        });

        var snap = store.GetMachineSnapshot("Mill-01")!;
        Assert.Equal("failed", snap.Status);
        Assert.Equal("transport", snap.Stage);
        Assert.Equal("Restart failure", snap.Error);
        Assert.Equal(1, snap.Sequence);
    }

    [Fact]
    public void Timer_batches_multiple_ingests_into_single_snapshot_updated_event()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var timer = new ManualTimer();
        using var store = new TelemetryStore(clock: () => now, timer: timer);

        var notifications = 0;
        store.SnapshotUpdated += (_, _) => notifications++;

        Assert.True(timer.Started);

        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Tool, Path = 1, Data = JObject.Parse("""{"tool":1,"group":1}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Tool, Path = 1, Data = JObject.Parse("""{"tool":2,"group":1}""") });
        Assert.Equal(0, notifications);

        timer.RaiseTick();
        Assert.Equal(1, notifications);

        // No new data and staleness unchanged -> no spurious notification.
        timer.RaiseTick();
        Assert.Equal(1, notifications);
    }
}
