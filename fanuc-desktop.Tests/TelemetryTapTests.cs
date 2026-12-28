using System.Dynamic;
using FanucStudio.Contracts.Models;
using l99.driver.@base;
using l99.driver.fanuc.handlers;
using l99.driver.fanuc.ipc;
using Xunit;

namespace FanucStudio.Tests;

[CollectionDefinition("TelemetryTap", DisableParallelization = true)]
public class TelemetryTapCollectionDefinition;

[Collection("TelemetryTap")]
public class TelemetryTapTests : IDisposable
{
    public TelemetryTapTests() => ResetTap();

    public void Dispose() => ResetTap();

    private static void ResetTap()
    {
        TelemetryTap.IsEnabled = false;
        while (TelemetryTap.Reader.TryRead(out _))
        {
        }
    }

    private sealed class TestMachine : Machine
    {
        public TestMachine(Machines machines, object configuration) : base(machines, configuration) { }
    }

    private sealed class TestStrategy : Strategy
    {
        public TestStrategy(Machine machine) : base(machine) { }

        public void SetState(bool lastSuccess, bool isHealthy)
        {
            LastSuccess = lastSuccess;
            IsHealthy = isHealthy;
        }
    }

    private sealed class RecordingTransport : Transport
    {
        public List<(string Type, Veneer? Veneer, dynamic? Payload)> Sent { get; } = new();

        public RecordingTransport(Machine machine) : base(machine) { }

        public override Task SendAsync(params dynamic?[] parameters)
        {
            Sent.Add(((string)parameters[0]!, (Veneer?)parameters[1], parameters[2]));
            return Task.CompletedTask;
        }
    }

    private sealed class TestVeneer : Veneer
    {
        public TestVeneer(Veneers veneers, string name, bool isCompound = false, bool isInternal = false)
            : base(veneers, name, isCompound, isInternal) { }

        public Task EmitArrivalAsync(object value) => OnDataArrivedAsync(Array.Empty<dynamic>(), Array.Empty<dynamic>(), value);
    }

    private static async Task<(TestMachine Machine, TestStrategy Strategy, RecordingTransport Transport, FanucOne Handler)> CreateHarnessAsync()
    {
        dynamic config = new ExpandoObject();
        config.machine = new ExpandoObject();
        config.machine.id = "Mill-01";
        config.machine.enabled = true;
        config.type = new Dictionary<string, object> { ["sweep_ms"] = 100 };
        config.handler = new Dictionary<string, object>
        {
            ["change_only"] = true,
            ["skip_internal"] = true,
            ["iso8601"] = false
        };

        var machine = new TestMachine(null!, config);
        await machine.AddStrategyAsync(typeof(TestStrategy));
        await machine.AddHandlerAsync(typeof(FanucOne));
        await machine.AddTransportAsync(typeof(RecordingTransport));
        return (machine, (TestStrategy)machine.Strategy, (RecordingTransport)machine.Transport, (FanucOne)machine.Handler);
    }

    [Fact]
    public void Disabled_tap_ignores_data_and_sweep_publishes()
    {
        TelemetryTap.IsEnabled = false;

        TelemetryTap.PublishData("Mill-01", "state", 1, null, 12.5, new { mode = "AUTO" });
        TelemetryTap.PublishSweep("Mill-01", true, true, 5000);

        Assert.False(TelemetryTap.Reader.TryRead(out _));
    }

    [Fact]
    public void Enabled_tap_enqueues_data_and_sweep_envelopes()
    {
        TelemetryTap.IsEnabled = true;
        var payload = new { value = 42 };

        TelemetryTap.PublishData("Mill-01", "axis_data", 1, "X", 15.25, payload);
        TelemetryTap.PublishSweep("Mill-01", true, false, 12345.9);

        Assert.True(TelemetryTap.Reader.TryRead(out var dataEnv));
        Assert.NotNull(dataEnv);
        Assert.Equal("data", dataEnv!.Kind);
        Assert.Equal("Mill-01", dataEnv.MachineId);
        Assert.Equal("axis_data", dataEnv.Veneer);
        Assert.Equal(1, dataEnv.Path);
        Assert.Equal("X", dataEnv.SliceKey);
        Assert.Equal(15.25, dataEnv.DeltaMs);
        Assert.Same(payload, dataEnv.Data);
        Assert.True(dataEnv.TimestampMs > 0);

        Assert.True(TelemetryTap.Reader.TryRead(out var sweepEnv));
        Assert.NotNull(sweepEnv);
        Assert.Equal("sweep", sweepEnv!.Kind);
        Assert.Equal("Mill-01", sweepEnv.MachineId);
        Assert.True(sweepEnv.Online);
        Assert.False(sweepEnv.Healthy);
        Assert.Equal(12345L, sweepEnv.UptimeMs);
        Assert.True(sweepEnv.TimestampMs > 0);
    }

    [Fact]
    public void Enabled_tap_drops_oldest_entries_beyond_2048()
    {
        TelemetryTap.IsEnabled = true;
        const int total = 2060;

        for (var i = 0; i < total; i++)
        {
            TelemetryTap.PublishData("Mill-01", "state", 1, null, 1.0, i);
        }

        var items = new List<IpcEnvelope>();
        while (TelemetryTap.Reader.TryRead(out var item))
        {
            items.Add(item);
        }

        Assert.Equal(2048, items.Count);
        Assert.Equal(12, items[0].Data);
        Assert.Equal(total - 1, items[^1].Data);
    }

    [Fact]
    public async Task FanucOne_taps_data_before_early_returns_and_extracts_markers_without_affecting_transport()
    {
        var (machine, strategy, transport, handler) = await CreateHarnessAsync();
        TelemetryTap.IsEnabled = true;

        var axisVeneer = new TestVeneer(machine.Veneers, "axis_data", isInternal: true)
        {
            OnArrivalAsync = v => handler.OnDataArrivalInternalAsync(machine.Veneers, v)
        };
        axisVeneer.Mark(new dynamic[]
        {
            new { type = "path", number = (short)1 },
            new { type = "axis", number = (short)2, name = "X" }
        });
        await axisVeneer.EmitArrivalAsync(new { pos = 10.5 });

        var pathVeneer = new TestVeneer(machine.Veneers, "state", isInternal: false)
        {
            OnArrivalAsync = v => handler.OnDataArrivalInternalAsync(machine.Veneers, v)
        };
        pathVeneer.Mark(new dynamic[]
        {
            new { type = "path", number = (short)2 }
        });
        await pathVeneer.EmitArrivalAsync(new { mode = "MDI" });

        var spindleVeneer = new TestVeneer(machine.Veneers, "spindle_data", isInternal: false)
        {
            OnArrivalAsync = v => handler.OnDataArrivalInternalAsync(machine.Veneers, v)
        };
        spindleVeneer.Mark(new dynamic[]
        {
            new { type = "path", number = (short)1 },
            new { type = "spindle", number = (short)1, name = "S1" }
        });
        await spindleVeneer.EmitArrivalAsync(new { rpm = 3000 });

        var nullVeneer = new TestVeneer(machine.Veneers, "empty", isInternal: false);
        await handler.OnDataArrivalInternalAsync(machine.Veneers, nullVeneer);

        // change_only = true prevents transport DATA_ARRIVE from OnDataArrivalAsync
        Assert.Empty(transport.Sent);

        strategy.SetState(true, false);
        await handler.OnStrategySweepCompleteInternalAsync();

        Assert.Single(transport.Sent);
        Assert.Equal("SWEEP_END", transport.Sent[0].Type);

        Assert.True(TelemetryTap.Reader.TryRead(out var axisEnv));
        Assert.Equal("data", axisEnv!.Kind);
        Assert.Equal("axis_data", axisEnv.Veneer);
        Assert.Equal(1, axisEnv.Path);
        Assert.Equal("X", axisEnv.SliceKey);

        Assert.True(TelemetryTap.Reader.TryRead(out var pathEnv));
        Assert.Equal("state", pathEnv!.Veneer);
        Assert.Equal(2, pathEnv.Path);
        Assert.Null(pathEnv.SliceKey);

        Assert.True(TelemetryTap.Reader.TryRead(out var spindleEnv));
        Assert.Equal("spindle_data", spindleEnv!.Veneer);
        Assert.Equal(1, spindleEnv.Path);
        Assert.Equal("S1", spindleEnv.SliceKey);

        Assert.True(TelemetryTap.Reader.TryRead(out var sweepEnv));
        Assert.Equal("sweep", sweepEnv!.Kind);
        Assert.Equal("Mill-01", sweepEnv.MachineId);
        Assert.True(sweepEnv.Online);
        Assert.False(sweepEnv.Healthy);

        Assert.False(TelemetryTap.Reader.TryRead(out _));
    }
}
