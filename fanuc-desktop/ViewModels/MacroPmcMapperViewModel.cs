using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Validation;
using FanucStudio.Desktop.Services;
using Newtonsoft.Json.Linq;

namespace FanucStudio.Desktop.ViewModels;

public sealed partial class MacroRowViewModel : ObservableObject
{
    private readonly Action _onChanged;

    [ObservableProperty] private string _id = string.Empty;
    [ObservableProperty] private string _pathsCsv = "1";
    [ObservableProperty] private int _address = 500;
    [ObservableProperty] private string _liveValue = "—";
    [ObservableProperty] private string _validationMessage = string.Empty;

    public MacroRowViewModel(string id, string pathsCsv, int address, Action onChanged)
    {
        _id = id;
        _pathsCsv = pathsCsv;
        _address = address;
        _onChanged = onChanged;
    }

    partial void OnIdChanged(string value) => _onChanged();
    partial void OnPathsCsvChanged(string value) => _onChanged();
    partial void OnAddressChanged(int value) => _onChanged();

    public MacroMapEntry ToModel() => new()
    {
        Id = Id.Trim(),
        Paths = PathsCsv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        Address = Address
    };
}

public sealed partial class PmcRowViewModel : ObservableObject
{
    private readonly Action _onChanged;

    [ObservableProperty] private string _id = string.Empty;
    [ObservableProperty] private string _address = "R0050";
    [ObservableProperty] private string _type = "word";
    [ObservableProperty] private string _liveValue = "—";
    [ObservableProperty] private string _validationMessage = string.Empty;

    public PmcRowViewModel(string id, string address, string type, Action onChanged)
    {
        _id = id;
        _address = address;
        _type = type;
        _onChanged = onChanged;
    }

    partial void OnIdChanged(string value) => _onChanged();
    partial void OnAddressChanged(string value) => _onChanged();
    partial void OnTypeChanged(string value) => _onChanged();

    public PmcMapEntry ToModel() => new()
    {
        Id = Id.Trim(),
        Address = Address.Trim(),
        Type = Type.Trim()
    };
}

public sealed partial class MacroPmcMapperViewModel : ObservableObject
{
    public static IReadOnlyList<string> PmcTypes { get; } = ["bit", "byte", "word", "long", "float32", "float64"];

    private readonly TelemetryStore _store;
    private readonly Action _onChanged;
    private MachineConfig? _machine;
    private bool _loading;

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private MacroRowViewModel? _selectedMacroRow;
    [ObservableProperty] private PmcRowViewModel? _selectedPmcRow;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string _machineIdText = "No machine selected";

    public ObservableCollection<MacroRowViewModel> MacroRows { get; } = [];
    public ObservableCollection<PmcRowViewModel> PmcRows { get; } = [];

    public MacroPmcMapperViewModel(TelemetryStore store, Action onChanged)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
    }

    public void LoadMachine(MachineConfig machine)
    {
        _loading = true;
        try
        {
            _machine = machine ?? throw new ArgumentNullException(nameof(machine));
            MachineIdText = machine.Id;

            MacroRows.Clear();
            foreach (var entry in machine.MacroMap)
                MacroRows.Add(new MacroRowViewModel(entry.Id, string.Join(";", entry.Paths), entry.Address, CommitToMachine));

            PmcRows.Clear();
            foreach (var entry in machine.PmcMap)
                PmcRows.Add(new PmcRowViewModel(entry.Id, entry.Address, entry.Type, CommitToMachine));

            ValidateRows();
            RefreshLiveValues();
        }
        finally
        {
            _loading = false;
        }
    }

    public void RefreshLiveValues()
    {
        if (_machine is null)
            return;

        var entries = _store.GetEntriesForMachine(_machine.Id);

        var macroDict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(e => e.Key.Veneer == VeneerNames.Macro))
        {
            if (entry.Data is not JObject obj)
                continue;

            foreach (var prop in obj.Properties())
            {
                if (prop.Value is JObject item)
                    macroDict[prop.Name] = item["value"]?.ToString() ?? "—";
            }
        }

        var pmcDict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(e => e.Key.Veneer == VeneerNames.Pmc))
        {
            if (entry.Data is not JObject obj)
                continue;

            foreach (var prop in obj.Properties())
            {
                if (prop.Value is JObject item)
                    pmcDict[prop.Name] = item["value"]?.ToString() ?? "—";
            }
        }

        foreach (var row in MacroRows)
            row.LiveValue = macroDict.TryGetValue(row.Id, out var val) ? val : "—";

        foreach (var row in PmcRows)
            row.LiveValue = pmcDict.TryGetValue(row.Id, out var val) ? val : "—";
    }

    [RelayCommand]
    public void AddRow()
    {
        if (SelectedTabIndex == 0)
            PmcRows.Add(new PmcRowViewModel($"pmc_{PmcRows.Count + 1}", "R0050", "word", CommitToMachine));
        else
            MacroRows.Add(new MacroRowViewModel($"macro_{MacroRows.Count + 1}", "1", 500, CommitToMachine));

        CommitToMachine();
    }

    [RelayCommand]
    public void DeleteSelectedRow()
    {
        if (SelectedTabIndex == 0 && SelectedPmcRow is not null)
            PmcRows.Remove(SelectedPmcRow);
        else if (SelectedTabIndex != 0 && SelectedMacroRow is not null)
            MacroRows.Remove(SelectedMacroRow);

        CommitToMachine();
    }

    public string ExportMacroCsv() => CsvRegisterCodec.ExportMacroMap(MacroRows.Select(r => r.ToModel()));
    public string ExportPmcCsv() => CsvRegisterCodec.ExportPmcMap(PmcRows.Select(r => r.ToModel()));

    public void ImportMacroCsv(string csv)
    {
        var imported = CsvRegisterCodec.ImportMacroMap(csv);
        _loading = true;
        try
        {
            MacroRows.Clear();
            foreach (var entry in imported)
                MacroRows.Add(new MacroRowViewModel(entry.Id, string.Join(";", entry.Paths), entry.Address, CommitToMachine));
        }
        finally
        {
            _loading = false;
        }

        CommitToMachine();
        StatusMessage = $"Imported {imported.Count} Macro row(s).";
    }

    public void ImportPmcCsv(string csv)
    {
        var imported = CsvRegisterCodec.ImportPmcMap(csv);
        _loading = true;
        try
        {
            PmcRows.Clear();
            foreach (var entry in imported)
                PmcRows.Add(new PmcRowViewModel(entry.Id, entry.Address, entry.Type, CommitToMachine));
        }
        finally
        {
            _loading = false;
        }

        CommitToMachine();
        StatusMessage = $"Imported {imported.Count} PMC row(s).";
    }

    private void CommitToMachine()
    {
        if (_loading || _machine is null)
            return;

        _machine.MacroMap = MacroRows.Select(r => r.ToModel()).ToList();
        _machine.PmcMap = PmcRows.Select(r => r.ToModel()).ToList();
        ValidateRows();
        RefreshLiveValues();
        _onChanged();
    }

    private void ValidateRows()
    {
        if (_machine is null)
            return;

        foreach (var r in MacroRows) r.ValidationMessage = string.Empty;
        foreach (var r in PmcRows) r.ValidationMessage = string.Empty;

        var issues = ConfigValidator.Validate(new AppConfig { Machines = [_machine] });
        foreach (var issue in issues)
        {
            if (issue.FieldPath.StartsWith("macro.map[", StringComparison.Ordinal))
            {
                var idx = ParseBracketIndex(issue.FieldPath);
                if (idx >= 0 && idx < MacroRows.Count)
                    MacroRows[idx].ValidationMessage = string.IsNullOrEmpty(MacroRows[idx].ValidationMessage)
                        ? issue.Message
                        : $"{MacroRows[idx].ValidationMessage}; {issue.Message}";
            }
            else if (issue.FieldPath.StartsWith("pmc.map[", StringComparison.Ordinal))
            {
                var idx = ParseBracketIndex(issue.FieldPath);
                if (idx >= 0 && idx < PmcRows.Count)
                    PmcRows[idx].ValidationMessage = string.IsNullOrEmpty(PmcRows[idx].ValidationMessage)
                        ? issue.Message
                        : $"{PmcRows[idx].ValidationMessage}; {issue.Message}";
            }
        }
    }

    private static int ParseBracketIndex(string path)
    {
        var start = path.IndexOf('[');
        var end = path.IndexOf(']');
        return start >= 0 && end > start && int.TryParse(path[(start + 1)..end], out var idx) ? idx : -1;
    }
}
