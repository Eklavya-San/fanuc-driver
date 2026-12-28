using System.Dynamic;
using l99.driver.@base;
using l99.driver.fanuc.strategies;
using Xunit;

namespace FanucStudio.Tests;

[Collection("MachineStatusRegistry")]
public class FanucExtendedStrategyInitTests : IDisposable
{
    public FanucExtendedStrategyInitTests() => MachineStatusRegistry.Clear();

    public void Dispose() => MachineStatusRegistry.Clear();

    private sealed class TestMachine : Machine
    {
        public TestMachine(Machines machines, object configuration) : base(machines, configuration) { }
    }

    private sealed class TestHandler : Handler
    {
        public TestHandler(Machine machine) : base(machine) { }
    }

    private sealed class TestTransport : Transport
    {
        public TestTransport(Machine machine) : base(machine) { }
    }

    private sealed class TestExtendedStrategy : FanucExtendedStrategy
    {
        public TestExtendedStrategy(Machine machine) : base(machine) { }
    }

    public sealed class ConnectResult
    {
        public bool success { get; init; }
        public short rc { get; init; }
    }

    public sealed class GetPathResponseBody
    {
        public short path_no { get; init; } = 1;
        public short maxpath_no { get; init; } = 1;
    }

    public sealed class GetPathResponse
    {
        public GetPathResponseBody cnc_getpath { get; init; } = new();
    }

    public sealed class RdAxisResponseBody
    {
        public short data_num { get; init; }
        public object axisname { get; init; } = new();
    }

    public sealed class RdAxisResponse
    {
        public RdAxisResponseBody cnc_rdaxisname { get; init; } = new();
    }

    public sealed class RdSpdlResponseBody
    {
        public short data_num { get; init; }
        public object spdlname { get; init; } = new();
    }

    public sealed class RdSpdlResponse
    {
        public RdSpdlResponseBody cnc_rdspdlname { get; init; } = new();
    }

    public sealed class NativeCallResult<T>
    {
        public bool success { get; init; } = true;
        public short rc { get; init; }
        public T? response { get; init; }
    }

    public sealed class FakePlatform
    {
        private readonly Func<Task<dynamic>> _connect;

        public FakePlatform(Func<Task<dynamic>> connect) => _connect = connect;

        public void StartupProcess(int level, string logFile) { }

        public void ExitProcess() { }

        public Task<dynamic> ConnectAsync() => _connect();

        public Task<dynamic> DisconnectAsync() => Task.FromResult<dynamic>(new ConnectResult { success = true, rc = 0 });

        public Task<dynamic> GetPathAsync() => Task.FromResult<dynamic>(new NativeCallResult<GetPathResponse>
        {
            response = new GetPathResponse()
        });

        public Task<dynamic> SetPathAsync(short path) => Task.FromResult<dynamic>(new ConnectResult { success = true, rc = 0 });

        public Task<dynamic> RdAxisNameAsync() => Task.FromResult<dynamic>(new NativeCallResult<RdAxisResponse>
        {
            response = new RdAxisResponse()
        });

        public Task<dynamic> RdSpdlNameAsync() => Task.FromResult<dynamic>(new NativeCallResult<RdSpdlResponse>
        {
            response = new RdSpdlResponse()
        });
    }

    private static async Task<(TestMachine Machine, TestExtendedStrategy Strategy)> CreateHarnessAsync(Func<Task<dynamic>> connect)
    {
        dynamic config = new ExpandoObject();
        config.machine = new ExpandoObject();
        config.machine.id = "Mill-Init";
        config.machine.enabled = true;
        config.type = new Dictionary<string, object> { ["sweep_ms"] = 5000 };

        var machine = new TestMachine(null!, config);
        machine["platform"] = new FakePlatform(connect);
        await machine.AddHandlerAsync(typeof(TestHandler));
        await machine.AddTransportAsync(typeof(TestTransport));
        await machine.AddStrategyAsync(typeof(TestExtendedStrategy));
        return (machine, (TestExtendedStrategy)machine.Strategy);
    }

    [Fact]
    public async Task InitializeAsync_reports_focas_rc_and_honors_cancellation_without_setting_failed()
    {
        using var cts = new CancellationTokenSource();
        var (machine, strategy) = await CreateHarnessAsync(() =>
        {
            cts.CancelAfter(50);
            return Task.FromResult<dynamic>(new ConnectResult { success = false, rc = -16 });
        });

        await strategy.InitializeAsync(cts.Token);

        Assert.False(machine.HasInitFailure);
        Assert.False(machine.VeneersApplied);
        var entry = Assert.Single(MachineStatusRegistry.Snapshot());
        Assert.Equal(MachineLifecycleState.Offline, entry.State);
        Assert.Equal("connect", entry.Stage);
        Assert.Equal("FOCAS rc=-16", entry.Error);
    }

    [Fact]
    public async Task InitializeAsync_sets_failed_and_HasInitFailure_on_unexpected_exception()
    {
        var (machine, strategy) = await CreateHarnessAsync(() =>
            throw new InvalidOperationException("native boom"));

        await strategy.InitializeAsync(CancellationToken.None);

        Assert.True(machine.HasInitFailure);
        var entry = Assert.Single(MachineStatusRegistry.Snapshot());
        Assert.Equal(MachineLifecycleState.Failed, entry.State);
        Assert.Equal("initialize", entry.Stage);
        Assert.Equal("native boom", entry.Error);
    }

    [Fact]
    public async Task InitializeAsync_sets_ok_when_connect_succeeds()
    {
        var (machine, strategy) = await CreateHarnessAsync(() =>
            Task.FromResult<dynamic>(new ConnectResult { success = true, rc = 0 }));

        await strategy.InitializeAsync(CancellationToken.None);

        Assert.False(machine.HasInitFailure);
        Assert.True(machine.VeneersApplied);
        var entry = Assert.Single(MachineStatusRegistry.Snapshot());
        Assert.Equal(MachineLifecycleState.Ok, entry.State);
        Assert.Null(entry.Stage);
        Assert.Null(entry.Error);
    }
}
