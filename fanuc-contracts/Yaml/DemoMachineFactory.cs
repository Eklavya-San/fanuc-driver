using FanucStudio.Contracts.Models;

namespace FanucStudio.Contracts.Yaml;

public static class DemoMachineFactory
{
    private static readonly string[] FullCollectors =
    [
        "l99.driver.fanuc.collectors.MachineInfo, fanuc",
        "l99.driver.fanuc.collectors.Alarms, fanuc",
        "l99.driver.fanuc.collectors.Messages, fanuc",
        "l99.driver.fanuc.collectors.StateData, fanuc",
        "l99.driver.fanuc.collectors.ToolData, fanuc",
        "l99.driver.fanuc.collectors.ProductionData, fanuc",
        "l99.driver.fanuc.collectors.GCodeData, fanuc",
        "l99.driver.fanuc.collectors.AxisData, fanuc",
        "l99.driver.fanuc.collectors.SpindleData, fanuc",
        "l99.driver.fanuc.collectors.Macro, fanuc",
        "l99.driver.fanuc.collectors.Pmc, fanuc"
    ];

    public static List<MachineConfig> CreateFourDemoMachines() =>
    [
        BuildDemoMachine(
            id: "Mill-01",
            port: 8193,
            sweepMs: 1000,
            macroMap:
            [
                new MacroMapEntry { Id = "spindle_warmup_flag", Paths = ["1"], Address = 500 },
                new MacroMapEntry { Id = "fixture_offset_z", Paths = ["1"], Address = 520 }
            ],
            pmcMap:
            [
                new PmcMapEntry { Id = "cycle_running", Address = "D0000.0", Type = "bit" },
                new PmcMapEntry { Id = "last_cycle_time", Address = "R0050", Type = "word" },
                new PmcMapEntry { Id = "parts_good_count", Address = "D4068", Type = "long" }
            ]),
        BuildDemoMachine(
            id: "Lathe-02",
            port: 8194,
            sweepMs: 1000,
            macroMap:
            [
                new MacroMapEntry { Id = "remaining_bar_length", Paths = ["1"], Address = 730 },
                new MacroMapEntry { Id = "new_bar_length", Paths = ["1"], Address = 731 }
            ],
            pmcMap:
            [
                new PmcMapEntry { Id = "bar_feeder_ready", Address = "X0010.2", Type = "bit" },
                new PmcMapEntry { Id = "parts_loaded_count", Address = "D4072", Type = "long" },
                new PmcMapEntry { Id = "parts_bad_count", Address = "D4991", Type = "long" }
            ]),
        BuildDemoMachine(
            id: "VMC-03",
            port: 8195,
            sweepMs: 500,
            macroMap:
            [
                new MacroMapEntry { Id = "probe_diameter", Paths = ["1"], Address = 601 },
                new MacroMapEntry { Id = "pallet_number", Paths = ["1"], Address = 610 }
            ],
            pmcMap:
            [
                new PmcMapEntry { Id = "pallet_clamped", Address = "Y0004.1", Type = "bit" },
                new PmcMapEntry { Id = "coolant_pressure", Address = "D0016", Type = "float32" },
                new PmcMapEntry { Id = "tool_changer_step", Address = "R0120", Type = "word" }
            ]),
        BuildDemoMachine(
            id: "Grinder-04",
            port: 8196,
            sweepMs: 1000,
            macroMap:
            [
                new MacroMapEntry { Id = "wheel_diameter", Paths = ["1"], Address = 800 },
                new MacroMapEntry { Id = "dress_interval_count", Paths = ["1"], Address = 804 }
            ],
            pmcMap:
            [
                new PmcMapEntry { Id = "spark_out_active", Address = "F0022.0", Type = "bit" },
                new PmcMapEntry { Id = "dress_cycle_count", Address = "D4100", Type = "long" },
                new PmcMapEntry { Id = "wheel_load_word", Address = "R0088", Type = "word" }
            ])
    ];

    private static MachineConfig BuildDemoMachine(
        string id,
        int port,
        int sweepMs,
        List<MacroMapEntry> macroMap,
        List<PmcMapEntry> pmcMap) => new()
    {
        Id = id,
        Enabled = true,
        Endpoint = new FanucEndpointConfig
        {
            Ip = "127.0.0.1",
            Port = port,
            TimeoutSeconds = 3,
            SweepMs = sweepMs
        },
        Strategy = new StrategyConfig
        {
            StayConnected = true,
            Collectors = [.. FullCollectors]
        },
        Handler = new HandlerConfig
        {
            Iso8601 = false,
            ChangeOnly = true,
            SkipInternal = true
        },
        Transport = new NullTransportConfig(),
        Alarms = new AlarmsCollectorConfig { Stateful = true },
        Messages = new MessagesCollectorConfig { Stateful = true },
        ProductionData = new ProductionDataCollectorConfig { Unsupported = false },
        GCodeData = new GCodeDataCollectorConfig { BlockCounter = false, BufferLength = 512 },
        MacroMap = macroMap,
        PmcMap = pmcMap
    };
}
