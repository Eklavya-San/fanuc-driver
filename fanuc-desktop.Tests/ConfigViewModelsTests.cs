using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Yaml;
using FanucStudio.Desktop.Services;
using FanucStudio.Desktop.ViewModels;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanucStudio.Tests;

public sealed class ConfigViewModelsTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _configDir;
    private readonly ConfigRepository _repo;

    public ConfigViewModelsTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "fanuc-cfg-vm-test-" + Guid.NewGuid().ToString("N"));
        _configDir = Path.Combine(_rootDir, "config");
        _repo = new ConfigRepository(_configDir, defaultsDir: Path.Combine(_rootDir, "missing-defaults"));
        _repo.EnsureInitialized();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void MachinesManager_supports_add_duplicate_delete_discard_and_can_apply_validation()
    {
        var config = new AppConfig();
        var liveCopy = new AppConfig();
        var changed = false;

        var vm = new MachinesManagerViewModel(
            () => config,
            () => liveCopy,
            onDraftChanged: () => changed = true,
            onSaveDraft: () => { },
            onDiscard: () =>
            {
                config.Machines.Clear();
                config.Machines.AddRange(liveCopy.Machines);
            },
            onApplyAndRestart: () => Task.CompletedTask);

        vm.NewMachineCommand.Execute(null);
        Assert.True(changed);
        Assert.Single(config.Machines);
        Assert.NotNull(vm.SelectedMachine);
        Assert.True(vm.CanApply);

        vm.DuplicateSelectedCommand.Execute(null);
        Assert.Equal(2, config.Machines.Count);
        Assert.NotEqual(config.Machines[0].Id, config.Machines[1].Id);

        // Invalid IP blocks CanApply.
        vm.SelectedMachine!.Endpoint.Ip = "bad host!";
        vm.NotifyMachineEdited();
        Assert.False(vm.CanApply);
        Assert.Contains(vm.ValidationIssues, i => i.FieldPath == "endpoint.ip");

        vm.DeleteSelectedCommand.Execute(null);
        Assert.Single(config.Machines);
        Assert.True(vm.CanApply);

        vm.DiscardCommand.Execute(null);
        Assert.Empty(config.Machines);
    }

    [Fact]
    public void MacroPmcMapper_round_trips_csv_and_shows_live_telemetry_readback()
    {
        var machine = new MachineConfig
        {
            Id = "Mill-01",
            Enabled = true,
            Endpoint = new FanucEndpointConfig { Ip = "127.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
            MacroMap = [new MacroMapEntry { Id = "offset_z", Paths = ["1"], Address = 520 }],
            PmcMap = [new PmcMapEntry { Id = "cycle_running", Address = "D0000.0", Type = "bit" }]
        };

        using var store = new TelemetryStore();
        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.Macro,
            Path = 1,
            Data = JObject.Parse("""{"offset_z":{"address":520,"value":14.25}}""")
        });
        store.Ingest(new IpcEnvelope
        {
            Kind = "data",
            MachineId = "Mill-01",
            Veneer = VeneerNames.Pmc,
            Data = JObject.Parse("""{"cycle_running":{"address":"D0000.0","type":"bit","value":1}}""")
        });

        var vm = new MacroPmcMapperViewModel(store, () => { });
        vm.LoadMachine(machine);

        Assert.Single(vm.MacroRows);
        Assert.Equal("14.25", vm.MacroRows[0].LiveValue);
        Assert.Single(vm.PmcRows);
        Assert.Equal("1", vm.PmcRows[0].LiveValue);

        // Export & re-import CSV for both Macro and PMC.
        var macroCsv = vm.ExportMacroCsv();
        var pmcCsv = vm.ExportPmcCsv();
        vm.MacroRows.Clear();
        vm.PmcRows.Clear();
        vm.ImportMacroCsv(macroCsv);
        vm.ImportPmcCsv(pmcCsv);

        Assert.Single(vm.MacroRows);
        Assert.Equal("offset_z", vm.MacroRows[0].Id);
        Assert.Equal(520, vm.MacroRows[0].Address);
        Assert.Single(vm.PmcRows);
        Assert.Equal("D0000.0", vm.PmcRows[0].Address);
        Assert.Equal("bit", vm.PmcRows[0].Type);
    }

    [Fact]
    public void Transports_switching_seeds_expanded_scriban_defaults_from_system_yaml()
    {
        const string systemYaml = """
            system:
              default-influx-transformers:
                transformers:
                  state: "state_tmpl"
              default-shdr-transformers:
                transformers:
                  execution: "exec_tmpl"
              default-shdr-model-genny:
                generator:
                  enabled: true
                  output: "./user/mtc.xml"
                  controller:
                    mode: "mode_xml"
            """;

        var templates = SystemTemplates.LoadFromSystemYaml(systemYaml);
        var machine = new MachineConfig
        {
            Id = "Mill-01",
            Enabled = true,
            Endpoint = new FanucEndpointConfig { Ip = "127.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
            Transport = new NullTransportConfig()
        };

        var vm = new TransportsViewModel(new ConnectionTester(), () => templates, () => { });
        vm.LoadMachine(machine);
        Assert.Equal(TransportKind.Null, vm.SelectedKind);

        vm.SelectKindCommand.Execute(TransportKind.InfluxLp);
        Assert.IsType<InfluxLpTransportConfig>(machine.Transport);
        Assert.Contains("state_tmpl", vm.AdvancedTemplatesText, StringComparison.Ordinal);

        vm.SelectKindCommand.Execute(TransportKind.Shdr);
        var shdr = Assert.IsType<ShdrTransportConfig>(machine.Transport);
        Assert.Equal("exec_tmpl", shdr.Transformers["execution"]);
        Assert.Equal("mode_xml", shdr.GeneratorTemplates["controller.mode"]);
        Assert.Contains("mode_xml", vm.AdvancedTemplatesText, StringComparison.Ordinal);
    }

    [Fact]
    public void LogsSettings_filters_console_by_level_and_search_text()
    {
        var vm = new LogsSettingsViewModel(
            _repo,
            new SidecarProcessManager(),
            new StudioSettings(),
            _ => { },
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            () => Task.CompletedTask);

        vm.AddConsoleLine(new SidecarLogEntry(DateTimeOffset.UtcNow, "stdout", "INFO collector started"));
        vm.AddConsoleLine(new SidecarLogEntry(DateTimeOffset.UtcNow, "stderr", "WARN slow sweep detected"));
        vm.AddConsoleLine(new SidecarLogEntry(DateTimeOffset.UtcNow, "stderr", "ERROR FOCAS rc=-16 on Mill-01"));

        Assert.Equal(3, vm.FilteredLogs.Count);

        vm.SelectedLevelFilter = "ERROR";
        Assert.Single(vm.FilteredLogs);
        Assert.Contains("FOCAS rc=-16", vm.FilteredLogs[0].Line);

        vm.SelectedLevelFilter = "ALL";
        vm.LogSearchText = "slow sweep";
        Assert.Single(vm.FilteredLogs);
        Assert.Contains("WARN", vm.FilteredLogs[0].Line);
    }

    [Fact]
    public void CollectorsSettings_exposes_all_12_standard_plus_3_dump_collectors_and_yaml_preview()
    {
        var machine = new MachineConfig
        {
            Id = "Mill-01",
            Enabled = true,
            Endpoint = new FanucEndpointConfig { Ip = "127.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
            Strategy = new StrategyConfig { StayConnected = true, Collectors = ["l99.driver.fanuc.collectors.StateData, fanuc"] }
        };

        var vm = new CollectorsSettingsViewModel(() => new SystemTemplates(), () => { });
        vm.LoadMachine(machine);

        Assert.Equal(15, vm.Collectors.Count);
        Assert.Single(vm.Collectors, c => c.IsEnabled);
        Assert.Contains("Mill-01", vm.YamlPreviewText, StringComparison.Ordinal);
        Assert.DoesNotContain("<<:", vm.YamlPreviewText, StringComparison.Ordinal);
    }
}
