using System.Dynamic;
using l99.driver.@base;
using Xunit;

namespace FanucStudio.Tests;

[Collection("MachineStatusRegistry")]
public class MachinesFailureHandlingTests : IDisposable
{
    public MachinesFailureHandlingTests() => MachineStatusRegistry.Clear();

    public void Dispose() => MachineStatusRegistry.Clear();

    private sealed class TestMachine : Machine
    {
        public TestMachine(Machines machines, object configuration) : base(machines, configuration) { }
    }

    private sealed class TrackingStrategy : Strategy
    {
        public static int InitCount;
        public static int SweepCount;
        public static bool WaitForCancellation;
        public static bool CanceledInInit;

        public TrackingStrategy(Machine machine) : base(machine) { }

        public override async Task<dynamic?> InitializeAsync(CancellationToken stoppingToken)
        {
            Interlocked.Increment(ref InitCount);
            if (WaitForCancellation)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    CanceledInInit = true;
                    throw;
                }
            }
            return null;
        }

        public override Task SweepAsync(int delayMs = -1)
        {
            Interlocked.Increment(ref SweepCount);
            return Task.CompletedTask;
        }
    }

    private sealed class TestHandler : Handler
    {
        public TestHandler(Machine machine) : base(machine) { }
    }

    private sealed class TestTransport : Transport
    {
        public TestTransport(Machine machine) : base(machine) { }
    }

    private sealed class ThrowingTransport : Transport
    {
        public ThrowingTransport(Machine machine) : base(machine)
            => throw new InvalidOperationException("transport init boom");
    }

    private sealed class CountingThrowingStrategy : Strategy
    {
        public static int CtorCount;

        public CountingThrowingStrategy(Machine machine) : base(machine)
        {
            Interlocked.Increment(ref CtorCount);
            throw new InvalidOperationException("strategy should not run");
        }
    }

    private sealed class CountingThrowingHandler : Handler
    {
        public static int CtorCount;

        public CountingThrowingHandler(Machine machine) : base(machine)
        {
            Interlocked.Increment(ref CtorCount);
            throw new InvalidOperationException("handler should not run");
        }
    }

    [Fact]
    public async Task CreateMachines_with_nonexistent_transport_records_failed_status_naming_bad_type()
    {
        const string badTransport = "l99.driver.fanuc.transports.DoesNotExist, fanuc";
        var strategyType = typeof(TrackingStrategy).AssemblyQualifiedName!;
        var handlerType = typeof(TestHandler).AssemblyQualifiedName!;
        var machineType = typeof(TestMachine).AssemblyQualifiedName!;

        var config = new Dictionary<object, object>
        {
            ["machines"] = new List<object>
            {
                new Dictionary<object, object>
                {
                    ["id"] = "Broken-01",
                    ["enabled"] = true,
                    ["type"] = machineType,
                    ["strategy"] = strategyType,
                    ["handler"] = handlerType,
                    ["transport"] = badTransport,
                    [machineType] = new Dictionary<object, object> { ["sweep_ms"] = 100 },
                    [strategyType] = new Dictionary<object, object> { ["collectors"] = new List<object>() }
                }
            }
        };

        var machines = await Machines.CreateMachines(config);

        var snapshot = MachineStatusRegistry.Snapshot();
        var entry = Assert.Single(snapshot);
        Assert.Equal("Broken-01", entry.MachineId);
        Assert.Equal(MachineLifecycleState.Failed, entry.State);
        Assert.True(entry.Stage is "create" or "transport", $"Unexpected stage: {entry.Stage}");
        Assert.False(string.IsNullOrWhiteSpace(entry.Error));
        Assert.Contains("DoesNotExist", entry.Error);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        TrackingStrategy.InitCount = 0;
        TrackingStrategy.SweepCount = 0;
        await machines.RunAsync(cts.Token);
        Assert.Equal(0, TrackingStrategy.InitCount);
        Assert.Equal(0, TrackingStrategy.SweepCount);
    }

    [Fact]
    public async Task CreateMachines_with_nonexistent_machine_type_records_failed_status_naming_bad_type()
    {
        const string badMachine = "l99.driver.fanuc.NoSuchMachine, fanuc";
        var strategyType = typeof(TrackingStrategy).AssemblyQualifiedName!;

        var config = new Dictionary<object, object>
        {
            ["machines"] = new List<object>
            {
                new Dictionary<object, object>
                {
                    ["id"] = "Broken-Machine-01",
                    ["enabled"] = true,
                    ["type"] = badMachine,
                    ["strategy"] = strategyType,
                    [strategyType] = new Dictionary<object, object> { ["collectors"] = new List<object>() }
                }
            }
        };

        var machines = await Machines.CreateMachines(config);

        var entry = Assert.Single(MachineStatusRegistry.Snapshot());
        Assert.Equal("Broken-Machine-01", entry.MachineId);
        Assert.Equal(MachineLifecycleState.Failed, entry.State);
        Assert.Equal("machine", entry.Stage);
        Assert.Contains("NoSuchMachine", entry.Error);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await machines.RunAsync(cts.Token);
    }

    [Fact]
    public async Task CreateMachines_with_empty_list_succeeds_and_RunAsync_returns_immediately()
    {
        var config = new Dictionary<object, object>
        {
            ["machines"] = new List<object>()
        };

        var machines = await Machines.CreateMachines(config);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await machines.RunAsync(cts.Token);

        Assert.Empty(MachineStatusRegistry.Snapshot());
    }

    [Fact]
    public async Task CreateMachines_with_null_machines_returns_empty_without_throwing()
    {
        var config = new Dictionary<object, object>
        {
            ["machines"] = null!
        };

        var machines = await Machines.CreateMachines(config);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await machines.RunAsync(cts.Token);

        Assert.Empty(MachineStatusRegistry.Snapshot());
    }

    [Fact]
    public async Task Machine_AddComponentAsync_guards_null_type_and_records_failure()
    {
        var emptyMachines = await Machines.CreateMachines(new Dictionary<object, object> { ["machines"] = new List<object>() });
        dynamic cfg = new ExpandoObject();
        cfg.machine = new ExpandoObject();
        cfg.machine.id = "NullGuard-01";
        cfg.machine.enabled = true;
        var machine = new TestMachine(emptyMachines, cfg);

        await machine.AddTransportAsync(null);
        Assert.True(machine.HasInitFailure);
        Assert.Equal("transport", Assert.Single(MachineStatusRegistry.Snapshot()).Stage);
        Assert.Equal(MachineLifecycleState.Failed, Assert.Single(MachineStatusRegistry.Snapshot()).State);

        machine.HasInitFailure = false;
        await machine.AddStrategyAsync(null);
        Assert.True(machine.HasInitFailure);
        Assert.Equal("strategy", Assert.Single(MachineStatusRegistry.Snapshot()).Stage);

        machine.HasInitFailure = false;
        await machine.AddHandlerAsync(null);
        Assert.True(machine.HasInitFailure);
        Assert.Equal("handler", Assert.Single(MachineStatusRegistry.Snapshot()).Stage);
    }

    [Fact]
    public async Task CreateMachines_short_circuits_after_transport_failure_without_overwriting_stage()
    {
        var machineType = typeof(TestMachine).AssemblyQualifiedName!;
        var transportType = typeof(ThrowingTransport).AssemblyQualifiedName!;
        var strategyType = typeof(CountingThrowingStrategy).AssemblyQualifiedName!;
        var handlerType = typeof(CountingThrowingHandler).AssemblyQualifiedName!;

        CountingThrowingStrategy.CtorCount = 0;
        CountingThrowingHandler.CtorCount = 0;

        var config = new Dictionary<object, object>
        {
            ["machines"] = new List<object>
            {
                new Dictionary<object, object>
                {
                    ["id"] = "ShortCircuit-01",
                    ["enabled"] = true,
                    ["type"] = machineType,
                    ["strategy"] = strategyType,
                    ["handler"] = handlerType,
                    ["transport"] = transportType,
                    [machineType] = new Dictionary<object, object> { ["sweep_ms"] = 100 },
                    [strategyType] = new Dictionary<object, object> { ["collectors"] = new List<object>() }
                }
            }
        };

        var machines = await Machines.CreateMachines(config);

        var entry = Assert.Single(MachineStatusRegistry.Snapshot());
        Assert.Equal("ShortCircuit-01", entry.MachineId);
        Assert.Equal(MachineLifecycleState.Failed, entry.State);
        Assert.Equal("transport", entry.Stage);
        Assert.Equal(0, CountingThrowingStrategy.CtorCount);
        Assert.Equal(0, CountingThrowingHandler.CtorCount);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await machines.RunAsync(cts.Token);
    }

    [Fact]
    public async Task RunAsync_skips_sweeping_when_veneers_not_applied_and_honors_cancellation_in_init()
    {
        var strategyType = typeof(TrackingStrategy).AssemblyQualifiedName!;
        var handlerType = typeof(TestHandler).AssemblyQualifiedName!;
        var machineType = typeof(TestMachine).AssemblyQualifiedName!;
        var transportType = typeof(TestTransport).AssemblyQualifiedName!;

        var config = new Dictionary<object, object>
        {
            ["machines"] = new List<object>
            {
                new Dictionary<object, object>
                {
                    ["id"] = "Uninitialized-01",
                    ["enabled"] = true,
                    ["type"] = machineType,
                    ["strategy"] = strategyType,
                    ["handler"] = handlerType,
                    ["transport"] = transportType,
                    [machineType] = new Dictionary<object, object> { ["sweep_ms"] = 10 },
                    [strategyType] = new Dictionary<object, object> { ["collectors"] = new List<object>() }
                }
            }
        };

        TrackingStrategy.InitCount = 0;
        TrackingStrategy.SweepCount = 0;
        TrackingStrategy.WaitForCancellation = false;
        TrackingStrategy.CanceledInInit = false;

        var machines = await Machines.CreateMachines(config);
        Assert.Empty(MachineStatusRegistry.Snapshot());

        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            await machines.RunAsync(cts.Token);
        }

        Assert.Equal(1, TrackingStrategy.InitCount);
        Assert.Equal(0, TrackingStrategy.SweepCount);
        var entry = Assert.Single(MachineStatusRegistry.Snapshot());
        Assert.Equal(MachineLifecycleState.Initializing, entry.State);

        TrackingStrategy.InitCount = 0;
        TrackingStrategy.WaitForCancellation = true;
        try
        {
            var machines2 = await Machines.CreateMachines(config);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await machines2.RunAsync(cts.Token);

            Assert.Equal(1, TrackingStrategy.InitCount);
            Assert.True(TrackingStrategy.CanceledInInit);
            Assert.Equal(0, TrackingStrategy.SweepCount);
        }
        finally
        {
            TrackingStrategy.WaitForCancellation = false;
        }
    }
}
