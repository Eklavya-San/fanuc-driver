using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Validation;

namespace FanucStudio.Desktop.ViewModels;

public sealed partial class MachineListItemViewModel : ObservableObject
{
    public MachineConfig Model { get; }

    [ObservableProperty] private string _id;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _endpoint;
    [ObservableProperty] private string _healthColor = "#64748B";
    [ObservableProperty] private bool _hasUnsavedChanges;

    private readonly Action<MachineListItemViewModel> _onToggleEnabled;

    public MachineListItemViewModel(
        MachineConfig model,
        Action<MachineListItemViewModel> onToggleEnabled)
    {
        Model = model;
        _id = model.Id;
        _enabled = model.Enabled;
        _endpoint = $"{model.Endpoint.Ip}:{model.Endpoint.Port}";
        _onToggleEnabled = onToggleEnabled;
    }

    partial void OnEnabledChanged(bool value)
    {
        Model.Enabled = value;
        _onToggleEnabled(this);
    }

    public void SyncFromModel(string healthColor, bool dirty)
    {
        Id = Model.Id;
        Endpoint = $"{Model.Endpoint.Ip}:{Model.Endpoint.Port}";
        HealthColor = healthColor;
        HasUnsavedChanges = dirty;
    }
}

public sealed partial class MachinesManagerViewModel : ObservableObject
{
    private readonly Func<AppConfig> _getDraftConfig;
    private readonly Func<AppConfig> _getLiveConfig;
    private readonly Action _onDraftChanged;
    private readonly Action _onSaveDraft;
    private readonly Action _onDiscard;
    private readonly Func<Task> _onApplyAndRestart;
    private readonly Func<string, string>? _getHealthColor;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private MachineListItemViewModel? _selectedItem;
    [ObservableProperty] private MachineConfig? _selectedMachine;
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _canApply = true;
    [ObservableProperty] private string _validationSummaryText = "No validation errors.";
    [ObservableProperty] private string _selectedId = string.Empty;
    [ObservableProperty] private bool _selectedEnabled = true;

    public ObservableCollection<MachineListItemViewModel> FilteredMachines { get; } = [];
    public ObservableCollection<ValidationIssue> ValidationIssues { get; } = [];

    public CollectorsSettingsViewModel? CollectorsEditor { get; set; }
    public MacroPmcMapperViewModel? MacroPmcEditor { get; set; }
    public TransportsViewModel? TransportsEditor { get; set; }

    public MachinesManagerViewModel(
        Func<AppConfig> getDraftConfig,
        Func<AppConfig> getLiveConfig,
        Action onDraftChanged,
        Action onSaveDraft,
        Action onDiscard,
        Func<Task> onApplyAndRestart,
        Func<string, string>? getHealthColor = null)
    {
        _getDraftConfig = getDraftConfig ?? throw new ArgumentNullException(nameof(getDraftConfig));
        _getLiveConfig = getLiveConfig ?? throw new ArgumentNullException(nameof(getLiveConfig));
        _onDraftChanged = onDraftChanged ?? throw new ArgumentNullException(nameof(onDraftChanged));
        _onSaveDraft = onSaveDraft ?? throw new ArgumentNullException(nameof(onSaveDraft));
        _onDiscard = onDiscard ?? throw new ArgumentNullException(nameof(onDiscard));
        _onApplyAndRestart = onApplyAndRestart ?? throw new ArgumentNullException(nameof(onApplyAndRestart));
        _getHealthColor = getHealthColor;
    }

    partial void OnSearchTextChanged(string value) => RefreshList();

    partial void OnSelectedItemChanged(MachineListItemViewModel? value)
    {
        SelectedMachine = value?.Model;
        SelectedId = value?.Model.Id ?? string.Empty;
        SelectedEnabled = value?.Model.Enabled ?? true;

        if (value?.Model is { } machine)
        {
            CollectorsEditor?.LoadMachine(machine);
            MacroPmcEditor?.LoadMachine(machine);
            TransportsEditor?.LoadMachine(machine);
        }
    }

    partial void OnSelectedIdChanged(string value)
    {
        if (SelectedMachine is null || SelectedMachine.Id == value)
            return;

        SelectedMachine.Id = value;
        SelectedItem?.SyncFromModel(_getHealthColor?.Invoke(value) ?? "#64748B", dirty: true);
        NotifyMachineEdited();
    }

    partial void OnSelectedEnabledChanged(bool value)
    {
        if (SelectedMachine is null || SelectedMachine.Enabled == value)
            return;

        SelectedMachine.Enabled = value;
        if (SelectedItem is not null)
            SelectedItem.Enabled = value;
        NotifyMachineEdited();
    }

    [RelayCommand]
    public void NewMachine()
    {
        var draft = _getDraftConfig();
        var nextIndex = draft.Machines.Count + 1;
        var candidateId = $"Machine-{nextIndex:D2}";
        while (draft.Machines.Any(m => string.Equals(m.Id, candidateId, StringComparison.OrdinalIgnoreCase)))
        {
            nextIndex++;
            candidateId = $"Machine-{nextIndex:D2}";
        }

        var machine = new MachineConfig
        {
            Id = candidateId,
            Enabled = true,
            Endpoint = new FanucEndpointConfig { Ip = "127.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
            Strategy = new StrategyConfig
            {
                StayConnected = true,
                Collectors =
                [
                    "l99.driver.fanuc.collectors.MachineInfo, fanuc",
                    "l99.driver.fanuc.collectors.StateData, fanuc",
                    "l99.driver.fanuc.collectors.ProductionData, fanuc"
                ]
            },
            Transport = new NullTransportConfig()
        };

        draft.Machines.Add(machine);
        _onDraftChanged();
        RefreshList(selectMachineId: machine.Id);
        Revalidate();
    }

    [RelayCommand]
    public void DuplicateSelected()
    {
        if (SelectedMachine is null)
            return;

        var draft = _getDraftConfig();
        var baseId = $"{SelectedMachine.Id}-copy";
        var newId = baseId;
        var n = 2;
        while (draft.Machines.Any(m => string.Equals(m.Id, newId, StringComparison.OrdinalIgnoreCase)))
        {
            newId = $"{baseId}-{n++}";
        }

        var yaml = FanucStudio.Contracts.Yaml.ConfigYamlSerializer.SerializeMachines(new AppConfig { Machines = [SelectedMachine] });
        var cloned = FanucStudio.Contracts.Yaml.ConfigYamlSerializer.Load(string.Empty, string.Empty, yaml).Machines[0];
        cloned.Id = newId;

        draft.Machines.Add(cloned);
        _onDraftChanged();
        RefreshList(selectMachineId: cloned.Id);
        Revalidate();
    }

    [RelayCommand]
    public void DeleteSelected()
    {
        if (SelectedMachine is null)
            return;

        var draft = _getDraftConfig();
        draft.Machines.Remove(SelectedMachine);
        _onDraftChanged();
        RefreshList();
        Revalidate();
    }

    [RelayCommand]
    public void SaveDraft()
    {
        _onSaveDraft();
        RefreshList(selectMachineId: SelectedMachine?.Id);
        Revalidate();
    }

    [RelayCommand]
    public void Discard()
    {
        _onDiscard();
        RefreshList();
        Revalidate();
    }

    [RelayCommand]
    public async Task ApplyAndRestartAsync()
    {
        Revalidate();
        if (!CanApply)
            return;

        await _onApplyAndRestart();
        RefreshList(selectMachineId: SelectedMachine?.Id);
    }

    public void NotifyMachineEdited()
    {
        _onDraftChanged();
        Revalidate();
        SelectedItem?.SyncFromModel(_getHealthColor?.Invoke(SelectedMachine?.Id ?? string.Empty) ?? "#64748B", dirty: true);
        CollectorsEditor?.RefreshYamlPreview();
    }

    public void SelectMachine(string? machineId) => RefreshList(selectMachineId: machineId);

    public void RefreshList(string? selectMachineId = null)
    {
        var draft = _getDraftConfig();
        var liveIds = _getLiveConfig().Machines.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var query = SearchText.Trim();
        var keepId = selectMachineId ?? SelectedMachine?.Id;

        FilteredMachines.Clear();
        MachineListItemViewModel? toSelect = null;

        foreach (var machine in draft.Machines)
        {
            if (query.Length > 0 &&
                !machine.Id.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !machine.Endpoint.Ip.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var item = new MachineListItemViewModel(machine, _ => NotifyMachineEdited())
            {
                HealthColor = _getHealthColor?.Invoke(machine.Id) ?? "#64748B",
                HasUnsavedChanges = !liveIds.Contains(machine.Id)
            };
            FilteredMachines.Add(item);

            if (keepId is not null && string.Equals(machine.Id, keepId, StringComparison.Ordinal))
                toSelect = item;
        }

        SelectedItem = toSelect ?? FilteredMachines.FirstOrDefault();
        Revalidate();
    }

    public void Revalidate()
    {
        var issues = ConfigValidator.Validate(_getDraftConfig());
        ValidationIssues.Clear();
        foreach (var issue in issues)
            ValidationIssues.Add(issue);

        var errorCount = issues.Count(i => i.Severity == ValidationSeverity.Error);
        var warnCount = issues.Count(i => i.Severity == ValidationSeverity.Warning);
        CanApply = errorCount == 0;
        ValidationSummaryText = errorCount == 0 && warnCount == 0
            ? "Configuration valid."
            : $"{errorCount} error(s), {warnCount} warning(s).";
    }
}
