using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Yaml;

namespace FanucStudio.Desktop.ViewModels;

public sealed partial class CollectorToggleItem : ObservableObject
{
    private readonly Action<CollectorToggleItem> _onChanged;

    public string TypeName { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public string Description { get; }

    [ObservableProperty] private bool _isEnabled;

    public CollectorToggleItem(string typeName, string displayName, string category, string description, bool isEnabled, Action<CollectorToggleItem> onChanged)
    {
        TypeName = typeName;
        DisplayName = displayName;
        Category = category;
        Description = description;
        _isEnabled = isEnabled;
        _onChanged = onChanged;
    }

    partial void OnIsEnabledChanged(bool value) => _onChanged(this);
}

public sealed partial class PathExclusionRow : ObservableObject
{
    private readonly Action _onChanged;

    [ObservableProperty] private int _path = 1;
    [ObservableProperty] private string _itemsCsv = string.Empty;

    public PathExclusionRow(int path, string itemsCsv, Action onChanged)
    {
        _path = path;
        _itemsCsv = itemsCsv;
        _onChanged = onChanged;
    }

    partial void OnPathChanged(int value) => _onChanged();
    partial void OnItemsCsvChanged(string value) => _onChanged();
}

public sealed partial class CollectorsSettingsViewModel : ObservableObject
{
    private static readonly (string TypeName, string DisplayName, string Category, string Description)[] AllCollectors =
    [
        ("l99.driver.fanuc.collectors.MachineInfo, fanuc", "Machine Info", "Standard", "Static CNC model, series, version, axes."),
        ("l99.driver.fanuc.collectors.StateData, fanuc", "State Data", "Standard", "Mode, execution, E-stop, overrides, timers."),
        ("l99.driver.fanuc.collectors.ProductionData, fanuc", "Production Data", "Standard", "Programs, part counts, cycle time."),
        ("l99.driver.fanuc.collectors.ToolData, fanuc", "Tool Data", "Standard", "Active tool and group."),
        ("l99.driver.fanuc.collectors.Alarms, fanuc", "Alarms", "Standard", "CNC active/stateful alarm list."),
        ("l99.driver.fanuc.collectors.Messages, fanuc", "Messages", "Standard", "Operator messages."),
        ("l99.driver.fanuc.collectors.GCodeData, fanuc", "G-Code Data", "Standard", "Executing G-code block buffer."),
        ("l99.driver.fanuc.collectors.AxisData, fanuc", "Axis Data", "Standard", "DRO positions, feed, load, temps, power."),
        ("l99.driver.fanuc.collectors.SpindleData, fanuc", "Spindle Data", "Standard", "RPM, load, max RPM, gear, temps, status."),
        ("l99.driver.fanuc.collectors.Macro, fanuc", "Macro Variables", "Standard", "Mapped # macro registers."),
        ("l99.driver.fanuc.collectors.Pmc, fanuc", "PMC Registers", "Standard", "Mapped PMC addresses (bit/byte/word/long/float)."),
        ("l99.driver.fanuc.collectors.ProductionDataExternalSubprogramDetails, fanuc", "External Subprograms", "Standard", "Extracts metadata from external subprograms."),
        ("l99.driver.fanuc.collectors.ParameterDump, fanuc", "Parameter Dump", "Dump", "Periodic full CNC parameter snapshot."),
        ("l99.driver.fanuc.collectors.PmcDump, fanuc", "PMC Dump", "Dump", "Periodic PMC register dump."),
        ("l99.driver.fanuc.collectors.DiagnosisDump, fanuc", "Diagnosis Dump", "Dump", "Periodic diagnostic data dump.")
    ];

    private readonly Func<SystemTemplates> _getTemplates;
    private readonly Action _onChanged;
    private MachineConfig? _machine;
    private bool _loading;

    [ObservableProperty] private int _selectedSectionIndex;
    [ObservableProperty] private string _ip = string.Empty;
    [ObservableProperty] private int _port = 8193;
    [ObservableProperty] private int _timeoutSeconds = 3;
    [ObservableProperty] private int _sweepMs = 1000;
    [ObservableProperty] private bool _stayConnected = true;

    [ObservableProperty] private bool _alarmsStateful = true;
    [ObservableProperty] private bool _messagesStateful = true;
    [ObservableProperty] private bool _productionUnsupported;
    [ObservableProperty] private bool _gCodeBlockCounter;
    [ObservableProperty] private int _gCodeBufferLength = 512;

    [ObservableProperty] private bool _handlerIso8601;
    [ObservableProperty] private bool _handlerChangeOnly = true;
    [ObservableProperty] private bool _handlerSkipInternal = true;

    [ObservableProperty] private string _extFilesText = string.Empty;
    [ObservableProperty] private int _extLineCount = 60;
    [ObservableProperty] private bool _extShowLines;
    [ObservableProperty] private bool _extKeepLines;
    [ObservableProperty] private bool _extKeepProperties = true;
    [ObservableProperty] private string _extPropertyMapText = string.Empty;

    [ObservableProperty] private string _yamlPreviewText = "machines: []";

    public ObservableCollection<CollectorToggleItem> Collectors { get; } = [];
    public ObservableCollection<PathExclusionRow> Exclusions { get; } = [];

    public CollectorsSettingsViewModel(Func<SystemTemplates> getTemplates, Action onChanged)
    {
        _getTemplates = getTemplates ?? throw new ArgumentNullException(nameof(getTemplates));
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
    }

    public void LoadMachine(MachineConfig machine)
    {
        _loading = true;
        try
        {
            _machine = machine ?? throw new ArgumentNullException(nameof(machine));
            Ip = machine.Endpoint.Ip;
            Port = machine.Endpoint.Port;
            TimeoutSeconds = machine.Endpoint.TimeoutSeconds;
            SweepMs = machine.Endpoint.SweepMs;
            StayConnected = machine.Strategy.StayConnected;

            AlarmsStateful = machine.Alarms.Stateful;
            MessagesStateful = machine.Messages.Stateful;
            ProductionUnsupported = machine.ProductionData.Unsupported;
            GCodeBlockCounter = machine.GCodeData.BlockCounter;
            GCodeBufferLength = machine.GCodeData.BufferLength;

            HandlerIso8601 = machine.Handler.Iso8601;
            HandlerChangeOnly = machine.Handler.ChangeOnly;
            HandlerSkipInternal = machine.Handler.SkipInternal;

            ExtFilesText = string.Join(Environment.NewLine, machine.ExternalSubprogram.Files.Select(kv => $"{kv.Key}={kv.Value}"));
            ExtLineCount = machine.ExternalSubprogram.LineCount;
            ExtShowLines = machine.ExternalSubprogram.ShowLines;
            ExtKeepLines = machine.ExternalSubprogram.KeepLines;
            ExtKeepProperties = machine.ExternalSubprogram.KeepProperties;
            ExtPropertyMapText = string.Join(Environment.NewLine, machine.ExternalSubprogram.PropertyMap.Select(kv => $"{kv.Key}={kv.Value}"));

            var enabledSet = machine.Strategy.Collectors.ToHashSet(StringComparer.Ordinal);
            Collectors.Clear();
            foreach (var (typeName, display, category, desc) in AllCollectors)
            {
                Collectors.Add(new CollectorToggleItem(typeName, display, category, desc, enabledSet.Contains(typeName), _ => CommitToMachine()));
            }

            Exclusions.Clear();
            foreach (var ex in machine.Strategy.Exclusions)
            {
                Exclusions.Add(new PathExclusionRow(ex.Path, string.Join(", ", ex.Items), CommitToMachine));
            }

            RefreshYamlPreview();
        }
        finally
        {
            _loading = false;
        }
    }

    [RelayCommand]
    public void AddExclusion()
    {
        Exclusions.Add(new PathExclusionRow(1, string.Empty, CommitToMachine));
        CommitToMachine();
    }

    [RelayCommand]
    public void RemoveExclusion(PathExclusionRow? row)
    {
        if (row is null)
            return;

        Exclusions.Remove(row);
        CommitToMachine();
    }

    public void RefreshYamlPreview()
    {
        if (_machine is null)
        {
            YamlPreviewText = "machines: []";
            return;
        }

        YamlPreviewText = ConfigYamlSerializer.SerializeMachines(new AppConfig { Machines = [_machine] }, _getTemplates()).TrimStart('\r', '\n');
    }

    partial void OnIpChanged(string value) => CommitToMachine();
    partial void OnPortChanged(int value) => CommitToMachine();
    partial void OnTimeoutSecondsChanged(int value) => CommitToMachine();
    partial void OnSweepMsChanged(int value) => CommitToMachine();
    partial void OnStayConnectedChanged(bool value) => CommitToMachine();
    partial void OnAlarmsStatefulChanged(bool value) => CommitToMachine();
    partial void OnMessagesStatefulChanged(bool value) => CommitToMachine();
    partial void OnProductionUnsupportedChanged(bool value) => CommitToMachine();
    partial void OnGCodeBlockCounterChanged(bool value) => CommitToMachine();
    partial void OnGCodeBufferLengthChanged(int value) => CommitToMachine();
    partial void OnHandlerIso8601Changed(bool value) => CommitToMachine();
    partial void OnHandlerChangeOnlyChanged(bool value) => CommitToMachine();
    partial void OnHandlerSkipInternalChanged(bool value) => CommitToMachine();
    partial void OnExtFilesTextChanged(string value) => CommitToMachine();
    partial void OnExtLineCountChanged(int value) => CommitToMachine();
    partial void OnExtShowLinesChanged(bool value) => CommitToMachine();
    partial void OnExtKeepLinesChanged(bool value) => CommitToMachine();
    partial void OnExtKeepPropertiesChanged(bool value) => CommitToMachine();
    partial void OnExtPropertyMapTextChanged(string value) => CommitToMachine();

    private void CommitToMachine()
    {
        if (_loading || _machine is null)
            return;

        _machine.Endpoint.Ip = Ip;
        _machine.Endpoint.Port = Port;
        _machine.Endpoint.TimeoutSeconds = TimeoutSeconds;
        _machine.Endpoint.SweepMs = SweepMs;
        _machine.Strategy.StayConnected = StayConnected;
        _machine.Strategy.Collectors = Collectors.Where(c => c.IsEnabled).Select(c => c.TypeName).ToList();
        _machine.Strategy.Exclusions = Exclusions
            .Select(r => new PathExclusion
            {
                Path = r.Path,
                Items = r.ItemsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            })
            .ToList();

        _machine.Alarms.Stateful = AlarmsStateful;
        _machine.Messages.Stateful = MessagesStateful;
        _machine.ProductionData.Unsupported = ProductionUnsupported;
        _machine.GCodeData.BlockCounter = GCodeBlockCounter;
        _machine.GCodeData.BufferLength = GCodeBufferLength;

        _machine.Handler.Iso8601 = HandlerIso8601;
        _machine.Handler.ChangeOnly = HandlerChangeOnly;
        _machine.Handler.SkipInternal = HandlerSkipInternal;

        _machine.ExternalSubprogram.Files = ParseIntMap(ExtFilesText);
        _machine.ExternalSubprogram.LineCount = ExtLineCount;
        _machine.ExternalSubprogram.ShowLines = ExtShowLines;
        _machine.ExternalSubprogram.KeepLines = ExtKeepLines;
        _machine.ExternalSubprogram.KeepProperties = ExtKeepProperties;
        _machine.ExternalSubprogram.PropertyMap = ParseStringMap(ExtPropertyMapText);

        RefreshYamlPreview();
        _onChanged();
    }

    private static Dictionary<int, string> ParseIntMap(string text)
    {
        var map = new Dictionary<int, string>();
        using var reader = new StringReader(text ?? string.Empty);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var idx = line.IndexOf('=');
            if (idx <= 0)
                continue;

            if (int.TryParse(line[..idx].Trim(), out var key))
                map[key] = line[(idx + 1)..].Trim();
        }
        return map;
    }

    private static Dictionary<string, string> ParseStringMap(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(text ?? string.Empty);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var idx = line.IndexOf('=');
            if (idx <= 0)
                continue;

            var key = line[..idx].Trim();
            if (key.Length > 0)
                map[key] = line[(idx + 1)..].Trim();
        }
        return map;
    }
}
