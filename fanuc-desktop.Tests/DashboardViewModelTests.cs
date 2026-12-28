using FanucStudio.Contracts.Models;
using FanucStudio.Desktop.Services;
using FanucStudio.Desktop.ViewModels;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanucStudio.Tests;

public sealed class DashboardViewModelTests
{
    private static MachineConfig MakeMachine(string id, bool enabled = true, string ip = "127.0.0.1", int port = 8193) => new()
    {
        Id = id,
        Enabled = enabled,
        Endpoint = new FanucEndpointConfig { Ip = ip, Port = port, TimeoutSeconds = 3, SweepMs = 1000 },
        Strategy = new StrategyConfig { StayConnected = true, Collectors = ["l99.driver.fanuc.collectors.StateData, fanuc"] },
        Transport = new NullTransportConfig()
    };

    [Fact]
    public void Empty_state_is_active_until_seed_demo_machines_command_executes()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now);
        List<MachineConfig> seeded = [];

        var vm = new DashboardViewModel(
            store,
            () => seeded,
            onSeedDemoMachines: () => seeded = [.. FanucStudio.Contracts.Yaml.DemoMachineFactory.CreateFourDemoMachines()],
            onAddMachine: () => { },
            onOpenDetail: _ => { },
            onOpenMachinesManager: _ => { },
            onOpenLogs: () => { },
            clock: () => now);

        vm.Refresh();
        Assert.True(vm.IsEmpty);
        Assert.Empty(vm.FilteredCards);

        vm.SeedDemoMachinesCommand.Execute(null);
        vm.Refresh();

        Assert.False(vm.IsEmpty);
        Assert.Equal(4, vm.FilteredCards.Count);
        Assert.Equal(["Grinder-04", "Lathe-02", "Mill-01", "VMC-03"],
            vm.FilteredCards.Select(c => c.MachineId).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void Status_filters_and_search_filter_cards_and_update_summary_counts()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now);
        var machines = new[]
        {
            MakeMachine("Mill-01"),
            MakeMachine("Lathe-02"),
            MakeMachine("VMC-03"),
            MakeMachine("Bad-04")
        };

        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Mill-01", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.State, Path = 1, Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"ACTIVE","alarm":0}""") });

        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Lathe-02", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Lathe-02", Veneer = VeneerNames.State, Path = 1, Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"FEED_HOLD","alarm":0}""") });

        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "VMC-03", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "VMC-03", Veneer = VeneerNames.State, Path = 1, Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"ACTIVE","alarm":1}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "VMC-03", Veneer = VeneerNames.Alarms, Path = 1, Data = JObject.Parse("""{"alarms":{"PS0010":{"number":10,"message":"Improper G-code","type":"PS","state":"ACTIVE"}}}""") });

        store.Ingest(new IpcEnvelope { Kind = "status", MachineId = "Bad-04", Sequence = 1, Status = "failed", Stage = "transport", Error = "Invalid transport", TimestampMs = now.ToUnixTimeMilliseconds() });

        var vm = new DashboardViewModel(store, () => machines, () => { }, () => { }, _ => { }, _ => { }, () => { }, () => now);
        vm.Refresh();

        Assert.Equal(1, vm.RunningCount);
        Assert.Equal(1, vm.HoldCount);
        Assert.Equal(1, vm.AlarmCount);
        Assert.Equal(1, vm.FailedOrOfflineCount);

        vm.SelectedStatusFilter = "Alarm";
        Assert.Single(vm.FilteredCards);
        Assert.Equal("VMC-03", vm.FilteredCards[0].MachineId);
        Assert.True(vm.FilteredCards[0].HasActiveAlarm);

        vm.SelectedStatusFilter = "All";
        vm.SearchText = "lathe";
        Assert.Single(vm.FilteredCards);
        Assert.Equal("Lathe-02", vm.FilteredCards[0].MachineId);
    }

    [Fact]
    public void Failed_to_load_card_exposes_error_and_navigation_links()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now);
        var machines = new[] { MakeMachine("Bad-02") };
        string? openedManagerFor = null;
        var openedLogs = false;

        store.Ingest(new IpcEnvelope
        {
            Kind = "status",
            MachineId = "Bad-02",
            Sequence = 1,
            Status = "failed",
            Stage = "transport",
            Error = "DoesNotExist",
            TimestampMs = now.ToUnixTimeMilliseconds()
        });

        var vm = new DashboardViewModel(
            store,
            () => machines,
            () => { },
            () => { },
            _ => { },
            id => openedManagerFor = id,
            () => openedLogs = true,
            () => now);

        vm.Refresh();
        var card = Assert.Single(vm.FilteredCards);
        Assert.True(card.IsFailed);
        Assert.Equal("Failed to Load", card.StatusBadgeText);
        Assert.Contains("transport", card.ErrorDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DoesNotExist", card.ErrorDetail, StringComparison.Ordinal);

        card.OpenMachinesManagerCommand.Execute(null);
        card.OpenLogsCommand.Execute(null);
        Assert.Equal("Bad-02", openedManagerFor);
        Assert.True(openedLogs);
    }

    [Fact]
    public void Stale_card_shows_age_badge_and_clears_motion_readouts_while_preserving_sysinfo()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now);
        var machines = new[] { MakeMachine("Mill-01") };

        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Machine, Path = 1, Data = JObject.Parse("""{"model":"MODEL B","cnc_type":"Series 30i"}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.State, Path = 1, Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"ACTIVE","override":{"feed":100,"rapid":50,"spindle":90}}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Spindle, Path = 1, SliceKey = "S", Data = JObject.Parse("""{"speed":2400,"load":33.0}""") });
        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Mill-01", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });

        var vm = new DashboardViewModel(store, () => machines, () => { }, () => { }, _ => { }, _ => { }, () => { }, () => now);

        now = now.AddSeconds(14);
        vm.Refresh();
        var staleCard = Assert.Single(vm.FilteredCards);
        Assert.True(staleCard.IsStale);
        Assert.Contains("stale", staleCard.AgeBadgeText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("14s ago", staleCard.AgeBadgeText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("2400 RPM", staleCard.SpindleRpmText);

        now = now.AddSeconds(20);
        vm.Refresh();
        var clearedCard = Assert.Single(vm.FilteredCards);
        Assert.Equal("MODEL B", clearedCard.Model);
        Assert.Equal("—", clearedCard.SpindleRpmText);
        Assert.Equal("—", clearedCard.OverridesText);
    }

    [Fact]
    public void MachineDetailViewModel_tracks_veneers_focas_perf_failed_methods_and_sweep_chart()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        using var store = new TelemetryStore(clock: () => now);

        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Machine, Path = 1, Data = JObject.Parse("""{"model":"MODEL B","cnc_type":"Series 30i","series":"G401","version":"09.0"}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.State, Path = 1, Data = JObject.Parse("""{"mode":"AUTOMATIC","execution":"ACTIVE","emergency":0,"alarm":0,"timers":{"poweron_min":120,"operating_min":95,"cutting_min":60},"override":{"feed":100,"rapid":100,"spindle":100}}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Axis, Path = 1, SliceKey = "X", Data = JObject.Parse("""{"name":"X","feed":450,"load":18.5,"servo_temp":37,"coder_temp":32,"power":340,"motion":true,"position":{"absolute":12.345,"machine":132.345,"relative":6.172,"distance":1.5}}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Spindle, Path = 1, SliceKey = "S", Data = JObject.Parse("""{"name":"S","speed":2400,"load":29.5,"maxrpm":12000,"gearratio":1,"temperature":42,"power":1900}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.GCode, Path = 1, Data = JObject.Parse("""{"blocks":[{"blockNumber":1,"blockText":"N10 G90 G54"}]}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Macro, Path = 1, Data = JObject.Parse("""{"offset_z":{"address":520,"value":12.5}}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.Pmc, Data = JObject.Parse("""{"cycle_running":{"address":"D0000.0","type":"bit","value":1}}""") });
        store.Ingest(new IpcEnvelope { Kind = "data", MachineId = "Mill-01", Veneer = VeneerNames.FocasPerf, Data = JObject.Parse("""{"sweep_ms":18.5,"invocation":{"count":7,"max_method":"cnc_rdmacro","max_ms":9,"min_ms":1,"avg_ms":3,"sum_ms":18,"failed_methods":[{"method":"cnc_rdmacro","rc":-16}]}}""") });
        store.Ingest(new IpcEnvelope { Kind = "sweep", MachineId = "Mill-01", Online = true, Healthy = true, TimestampMs = now.ToUnixTimeMilliseconds() });

        var detail = new MachineDetailViewModel(store, () => { }, () => now);
        detail.SetMachine(MakeMachine("Mill-01"));

        Assert.Equal("Mill-01", detail.MachineId);
        Assert.Single(detail.Axes);
        Assert.Equal("X", detail.Axes[0].Name);
        Assert.Single(detail.Spindles);
        Assert.Single(detail.GCodeBlocks);
        Assert.Contains(detail.Registers, r => r.Kind == "Macro" && r.Id == "offset_z");
        Assert.Contains(detail.Registers, r => r.Kind == "PMC" && r.Id == "cycle_running");
        Assert.Single(detail.FailedMethods);
        Assert.Equal("cnc_rdmacro", detail.FailedMethods[0].Method);
        Assert.Equal(-16, detail.FailedMethods[0].Rc);
        Assert.NotEmpty(detail.SweepSamples);
    }
}
