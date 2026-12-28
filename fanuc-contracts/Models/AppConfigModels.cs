namespace FanucStudio.Contracts.Models;

public sealed class AppConfig
{
    public List<MachineConfig> Machines { get; set; } = [];
}

public sealed class MachineConfig
{
    public string Id { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string Type { get; set; } = "l99.driver.fanuc.FanucMachine, fanuc";
    public string StrategyType { get; set; } = "l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc";
    public string HandlerType { get; set; } = "l99.driver.fanuc.handlers.FanucOne, fanuc";
    public FanucEndpointConfig Endpoint { get; set; } = new();
    public StrategyConfig Strategy { get; set; } = new();
    public HandlerConfig Handler { get; set; } = new();
    public TransportConfig Transport { get; set; } = new NullTransportConfig();
    public AlarmsCollectorConfig Alarms { get; set; } = new();
    public MessagesCollectorConfig Messages { get; set; } = new();
    public ProductionDataCollectorConfig ProductionData { get; set; } = new();
    public GCodeDataCollectorConfig GCodeData { get; set; } = new();
    public ExternalSubprogramConfig ExternalSubprogram { get; set; } = new();
    public List<MacroMapEntry> MacroMap { get; set; } = [];
    public List<PmcMapEntry> PmcMap { get; set; } = [];
}

public sealed class FanucEndpointConfig
{
    public string Ip { get; set; } = string.Empty;
    public int Port { get; set; } = 8193;
    public int TimeoutSeconds { get; set; } = 3;
    public int SweepMs { get; set; } = 1000;
}

public sealed class StrategyConfig
{
    public bool StayConnected { get; set; } = true;
    public List<string> Collectors { get; set; } = [];
    public List<PathExclusion> Exclusions { get; set; } = [];
}

public sealed class PathExclusion
{
    public int Path { get; set; }
    public List<string> Items { get; set; } = [];
}

public sealed class HandlerConfig
{
    public bool Iso8601 { get; set; } = false;
    public bool ChangeOnly { get; set; } = true;
    public bool SkipInternal { get; set; } = true;
}

public sealed class AlarmsCollectorConfig
{
    public bool Stateful { get; set; } = true;
}

public sealed class MessagesCollectorConfig
{
    public bool Stateful { get; set; } = true;
}

public sealed class ProductionDataCollectorConfig
{
    public bool Unsupported { get; set; } = false;
}

public sealed class GCodeDataCollectorConfig
{
    public bool BlockCounter { get; set; } = false;
    public int BufferLength { get; set; } = 512;
}

public sealed class ExternalSubprogramConfig
{
    public Dictionary<int, string> Files { get; set; } = [];
    public int LineCount { get; set; } = 60;
    public bool ShowLines { get; set; } = false;
    public bool KeepLines { get; set; } = false;
    public bool KeepProperties { get; set; } = true;
    public Dictionary<string, string> PropertyMap { get; set; } = [];
}

public sealed class MacroMapEntry
{
    public string Id { get; set; } = string.Empty;
    public List<string> Paths { get; set; } = [];
    public int Address { get; set; }
}

public sealed class PmcMapEntry
{
    public string Id { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string Type { get; set; } = "word";
}
