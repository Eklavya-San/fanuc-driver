using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Validation;
using FanucStudio.Contracts.Yaml;
using FanucStudio.Desktop.Services;

namespace FanucStudio.Desktop.ViewModels;

public enum NavSection
{
    Dashboard,
    MachineDetail,
    Machines,
    Collectors,
    MacroPmc,
    Transports,
    LogsSettings
}

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly ConfigRepository _configRepo;
    private readonly TelemetryStore _telemetryStore;
    private readonly TelemetryClient _telemetryClient;
    private readonly SidecarProcessManager _sidecar;
    private readonly ConnectionTester _connectionTester;
    private readonly Action<string?> _applyTheme;
    private readonly Action _requestQuit;
    private readonly Action<Action> _dispatchToUi;

    private AppConfig _liveConfig = new();
    private AppConfig _draftConfig = new();
    private bool _disposed;

    [ObservableProperty] private NavSection _currentSection = NavSection.Dashboard;
    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private string _collectorStatusText = "Stopped";
    [ObservableProperty] private string _collectorStatusColor = "#94A3B8";
    [ObservableProperty] private string _pidText = "PID —";
    [ObservableProperty] private string _activeArchText = "—";
    [ObservableProperty] private string _onlineCountText = "0 / 0 online";
    [ObservableProperty] private bool _hasUnsavedChanges;
    [ObservableProperty] private bool _isUnresponsive;
    [ObservableProperty] private bool _isSidecarCrashed;
    [ObservableProperty] private bool _isCrashLoopPaused;
    [ObservableProperty] private string _crashSummaryText = string.Empty;
    [ObservableProperty] private string _crashLastLogsText = string.Empty;
    [ObservableProperty] private bool _hasCorruptConfig;
    [ObservableProperty] private string _corruptConfigMessage = string.Empty;
    [ObservableProperty] private string _statusBannerMessage = string.Empty;
    [ObservableProperty] private bool _hasStatusBanner;
    [ObservableProperty] private bool _canSwitchWindowsArch;

    public StudioSettings Settings { get; private set; }
    public DashboardViewModel Dashboard { get; }
    public MachineDetailViewModel MachineDetail { get; }
    public MachinesManagerViewModel MachinesManager { get; }
    public CollectorsSettingsViewModel CollectorsSettings { get; }
    public MacroPmcMapperViewModel MacroPmcMapper { get; }
    public TransportsViewModel Transports { get; }
    public LogsSettingsViewModel LogsSettings { get; }
    public ObservableCollection<ValidationIssue> ValidationIssues { get; } = [];
    public AppConfig DraftConfig => _draftConfig;
    public ConfigRepository ConfigRepo => _configRepo;
    public TelemetryStore TelemetryStore => _telemetryStore;
    public SidecarProcessManager Sidecar => _sidecar;
    public ConnectionTester ConnectionTester => _connectionTester;

    public MainWindowViewModel(
        ConfigRepository configRepo,
        TelemetryStore telemetryStore,
        TelemetryClient telemetryClient,
        SidecarProcessManager sidecar,
        ConnectionTester connectionTester,
        Action<string?>? applyTheme = null,
        Action? requestQuit = null,
        Action<Action>? dispatchToUi = null)
    {
        _configRepo = configRepo ?? throw new ArgumentNullException(nameof(configRepo));
        _telemetryStore = telemetryStore ?? throw new ArgumentNullException(nameof(telemetryStore));
        _telemetryClient = telemetryClient ?? throw new ArgumentNullException(nameof(telemetryClient));
        _sidecar = sidecar ?? throw new ArgumentNullException(nameof(sidecar));
        _connectionTester = connectionTester ?? throw new ArgumentNullException(nameof(connectionTester));
        _applyTheme = applyTheme ?? (_ => { });
        _requestQuit = requestQuit ?? (() => { });
        _dispatchToUi = dispatchToUi ?? (action => action());

        Settings = _configRepo.LoadSettings();
        CanSwitchWindowsArch = OperatingSystem.IsWindows();

        Dashboard = new DashboardViewModel(
            _telemetryStore,
            () => _draftConfig.Machines,
            onSeedDemoMachines: SeedDemoMachines,
            onAddMachine: () => NavigateToMachines(null, createNew: true),
            onOpenDetail: OpenMachineDetail,
            onOpenMachinesManager: id => NavigateToMachines(id, createNew: false),
            onOpenLogs: () => Navigate(NavSection.LogsSettings));

        MachineDetail = new MachineDetailViewModel(
            _telemetryStore,
            onBack: () => Navigate(NavSection.Dashboard));

        CollectorsSettings = new CollectorsSettingsViewModel(
            () => _configRepo.LoadSystemTemplates(),
            MarkDraftChanged);

        MacroPmcMapper = new MacroPmcMapperViewModel(
            _telemetryStore,
            MarkDraftChanged);

        Transports = new TransportsViewModel(
            _connectionTester,
            () => _configRepo.LoadSystemTemplates(),
            MarkDraftChanged);

        MachinesManager = new MachinesManagerViewModel(
            () => _draftConfig,
            () => _liveConfig,
            onDraftChanged: MarkDraftChanged,
            onSaveDraft: SaveDraftToDisk,
            onDiscard: DiscardDraft,
            onApplyAndRestart: ApplyAndRestartAsync,
            getHealthColor: GetMachineHealthColor)
        {
            CollectorsEditor = CollectorsSettings,
            MacroPmcEditor = MacroPmcMapper,
            TransportsEditor = Transports
        };

        LogsSettings = new LogsSettingsViewModel(
            _configRepo,
            _sidecar,
            Settings,
            SaveSettings,
            StartSidecarAsync,
            StopSidecarAsync,
            RestartSidecarAsync,
            () =>
            {
                LoadConfigFromDisk();
                return Task.CompletedTask;
            },
            ResetDefaultsAsync);

        CurrentPage = Dashboard;

        _telemetryStore.SnapshotUpdated += OnTelemetrySnapshotUpdated;
        _sidecar.StateChanged += OnSidecarStateChanged;
        _sidecar.Exited += OnSidecarExited;
        _sidecar.HealthUpdated += OnSidecarHealthUpdated;
        _sidecar.LogLineReceived += OnSidecarLogLineReceived;
        _telemetryClient.ConnectionStateChanged += OnTelemetryConnectionChanged;
    }

    public async Task InitializeAsync()
    {
        LoadConfigFromDisk();
        UpdateTopStrip();

        if (!HasCorruptConfig)
            await StartSidecarAsync();
    }

    public void LoadConfigFromDisk()
    {
        var loaded = _configRepo.TryLoadMachines();
        if (!loaded.Success)
        {
            HasCorruptConfig = true;
            CorruptConfigMessage = loaded.ErrorLine.HasValue
                ? $"config.machines.yml is corrupt at line {loaded.ErrorLine}, col {loaded.ErrorColumn}: {loaded.ErrorMessage}"
                : $"config.machines.yml could not be loaded: {loaded.ErrorMessage}";
            _liveConfig = new AppConfig();
            _draftConfig = new AppConfig();
            Dashboard.Refresh();
            return;
        }

        HasCorruptConfig = false;
        CorruptConfigMessage = string.Empty;
        _liveConfig = CloneConfig(loaded.Config!);
        _draftConfig = CloneConfig(loaded.Config!);
        HasUnsavedChanges = false;
        SyncTelemetrySweepConfigs(_draftConfig);
        RevalidateDraft();
        MachinesManager.RefreshList(selectMachineId: Settings.LastSelectedMachineId);
        Dashboard.Refresh();
    }

    public void MarkDraftChanged()
    {
        HasUnsavedChanges = true;
        RevalidateDraft();
        Dashboard.Refresh();
        UpdateTopStrip();
    }

    public void SaveDraftToDisk()
    {
        RevalidateDraft();
        _configRepo.SaveMachines(_draftConfig);
        _liveConfig = CloneConfig(_draftConfig);
        HasUnsavedChanges = false;
        SyncTelemetrySweepConfigs(_liveConfig);
        ShowStatusBanner("Saved config.machines.yml draft.");
    }

    public void DiscardDraft()
    {
        _draftConfig = CloneConfig(_liveConfig);
        HasUnsavedChanges = false;
        RevalidateDraft();
        MachinesManager.RefreshList();
        Dashboard.Refresh();
        UpdateTopStrip();
    }

    public void SaveSettings(StudioSettings updated)
    {
        Settings = updated;
        _configRepo.SaveSettings(updated);
        _applyTheme(updated.Theme);
    }

    [RelayCommand]
    public void Navigate(NavSection section)
    {
        CurrentSection = section;
        CurrentPage = section switch
        {
            NavSection.Dashboard => Dashboard,
            NavSection.MachineDetail => MachineDetail,
            NavSection.Machines => MachinesManager,
            NavSection.Collectors => CollectorsSettings,
            NavSection.MacroPmc => MacroPmcMapper,
            NavSection.Transports => Transports,
            NavSection.LogsSettings => LogsSettings,
            _ => Dashboard
        };

        if (section == NavSection.Dashboard)
            Dashboard.Refresh();
        else if (section == NavSection.Machines)
            MachinesManager.RefreshList();
        else if (section == NavSection.Collectors && MachinesManager.SelectedMachine is { } cm)
            CollectorsSettings.LoadMachine(cm);
        else if (section == NavSection.MacroPmc && MachinesManager.SelectedMachine is { } mm)
            MacroPmcMapper.LoadMachine(mm);
        else if (section == NavSection.Transports && MachinesManager.SelectedMachine is { } tm)
            Transports.LoadMachine(tm);
        else if (section == NavSection.LogsSettings)
        {
            LogsSettings.RefreshFiles();
            LogsSettings.UpdateRuntimeStatus(_telemetryClient.IsConnected);
        }
    }

    [RelayCommand]
    public void NavigateDashboard() => Navigate(NavSection.Dashboard);

    [RelayCommand]
    public void NavigateMachines() => Navigate(NavSection.Machines);

    [RelayCommand]
    public void NavigateCollectors() => Navigate(NavSection.Collectors);

    [RelayCommand]
    public void NavigateMacroPmc() => Navigate(NavSection.MacroPmc);

    [RelayCommand]
    public void NavigateTransports() => Navigate(NavSection.Transports);

    [RelayCommand]
    public void NavigateLogsSettings() => Navigate(NavSection.LogsSettings);

    public void OpenMachineDetail(string machineId)
    {
        var machine = _draftConfig.Machines.FirstOrDefault(m => string.Equals(m.Id, machineId, StringComparison.Ordinal));
        if (machine is null)
            return;

        Settings.LastSelectedMachineId = machine.Id;
        _configRepo.SaveSettings(Settings);
        MachineDetail.SetMachine(machine);
        CurrentSection = NavSection.MachineDetail;
        CurrentPage = MachineDetail;
    }

    public void NavigateToMachines(string? machineId, bool createNew)
    {
        Navigate(NavSection.Machines);
        if (createNew)
            MachinesManager.NewMachine();
        else if (!string.IsNullOrWhiteSpace(machineId))
            MachinesManager.SelectMachine(machineId);
    }

    [RelayCommand]
    public async Task ApplyAndRestartAsync()
    {
        var errors = RevalidateDraft().Where(i => i.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            ShowStatusBanner($"Cannot apply: {errors.Count} validation error(s). First: {errors[0].MachineId} ({errors[0].FieldPath}): {errors[0].Message}");
            return;
        }

        try
        {
            _configRepo.SaveMachines(_draftConfig);
            _liveConfig = CloneConfig(_draftConfig);
            HasUnsavedChanges = false;
            SyncTelemetrySweepConfigs(_liveConfig);
            Dashboard.Refresh();
            await RestartSidecarAsync();
            ShowStatusBanner("Applied configuration and restarted collector.");
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"Apply & Restart failed: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task StartSidecarAsync()
    {
        try
        {
            IsSidecarCrashed = false;
            await _sidecar.StartAsync(_configRepo.ConfigDir, Settings.DriverArch, Settings.SimulateMode);
            if (_sidecar.Port is { } port && !string.IsNullOrEmpty(_sidecar.CurrentToken))
                await _telemetryClient.ConnectAsync(port, _sidecar.CurrentToken);
            UpdateTopStrip();
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"Failed to start collector: {ex.Message}");
            UpdateTopStrip();
        }
    }

    [RelayCommand]
    public async Task StopSidecarAsync()
    {
        await _telemetryClient.DisconnectAsync();
        await _sidecar.StopAsync();
        _telemetryStore.MarkSidecarOffline();
        Dashboard.Refresh();
        UpdateTopStrip();
    }

    [RelayCommand]
    public async Task RestartSidecarAsync()
    {
        await _telemetryClient.DisconnectAsync();
        _telemetryStore.MarkSidecarOffline();
        await _sidecar.RestartAsync(_configRepo.ConfigDir, Settings.DriverArch, Settings.SimulateMode);
        if (_sidecar.Port is { } port && !string.IsNullOrEmpty(_sidecar.CurrentToken))
            await _telemetryClient.ConnectAsync(port, _sidecar.CurrentToken);
        UpdateTopStrip();
    }

    [RelayCommand]
    public async Task ForceRestartAsync()
    {
        try
        {
            await _telemetryClient.DisconnectAsync();
            _telemetryStore.MarkSidecarOffline();
            await _sidecar.ForceRestartAsync();
            if (_sidecar.Port is { } port && !string.IsNullOrEmpty(_sidecar.CurrentToken))
                await _telemetryClient.ConnectAsync(port, _sidecar.CurrentToken);
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"Force restart failed: {ex.Message}");
        }
        UpdateTopStrip();
    }

    [RelayCommand]
    public async Task RetrySidecarAsync()
    {
        try
        {
            IsSidecarCrashed = false;
            await _telemetryClient.DisconnectAsync();
            await _sidecar.RetryAfterPauseAsync();
            if (_sidecar.Port is { } port && !string.IsNullOrEmpty(_sidecar.CurrentToken))
                await _telemetryClient.ConnectAsync(port, _sidecar.CurrentToken);
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"Retry failed: {ex.Message}");
        }
        UpdateTopStrip();
    }

    [RelayCommand]
    public async Task SwitchWindowsArchAsync()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Settings.DriverArch = Settings.DriverArch == DriverArchitecture.X64
            ? DriverArchitecture.X86
            : DriverArchitecture.X64;
        _configRepo.SaveSettings(Settings);
        await RetrySidecarAsync();
    }

    [RelayCommand]
    public async Task RestoreLatestBackupAsync()
    {
        var latest = _configRepo.ListBackups().FirstOrDefault();
        if (latest is null)
        {
            ShowStatusBanner("No backups found to restore.");
            return;
        }

        _configRepo.RestoreBackup(latest);
        LoadConfigFromDisk();
        if (!HasCorruptConfig)
            await StartSidecarAsync();
    }

    [RelayCommand]
    public void OpenConfigFolder() => OpenFolder(_configRepo.ConfigDir);

    [RelayCommand]
    public async Task ResetDefaultsAsync()
    {
        _configRepo.ResetMachinesToDefault();
        LoadConfigFromDisk();
        await StartSidecarAsync();
    }

    [RelayCommand]
    public void DismissStatusBanner() => HasStatusBanner = false;

    [RelayCommand]
    public void Quit() => _requestQuit();

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _telemetryStore.SnapshotUpdated -= OnTelemetrySnapshotUpdated;
        _sidecar.StateChanged -= OnSidecarStateChanged;
        _sidecar.Exited -= OnSidecarExited;
        _sidecar.HealthUpdated -= OnSidecarHealthUpdated;
        _sidecar.LogLineReceived -= OnSidecarLogLineReceived;
        _telemetryClient.ConnectionStateChanged -= OnTelemetryConnectionChanged;
    }

    public static void OpenFolder(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start("open", $"\"{path}\"");
            else
                Process.Start("xdg-open", $"\"{path}\"");
        }
        catch
        {
        }
    }

    public IReadOnlyList<ValidationIssue> RevalidateDraft()
    {
        var issues = ConfigValidator.Validate(_draftConfig);
        ValidationIssues.Clear();
        foreach (var issue in issues)
            ValidationIssues.Add(issue);
        return issues;
    }

    private void SeedDemoMachines()
    {
        _draftConfig.Machines.AddRange(DemoMachineFactory.CreateFourDemoMachines());
        SyncTelemetrySweepConfigs(_draftConfig);
        MarkDraftChanged();
        ShowStatusBanner("Seeded 4 demo machines (Null transport). Click Apply & Restart to collect.");
    }

    private void SyncTelemetrySweepConfigs(AppConfig config)
    {
        foreach (var machine in config.Machines)
        {
            if (machine is not null && !string.IsNullOrWhiteSpace(machine.Id))
                _telemetryStore.ConfigureMachine(machine.Id, machine.Endpoint.SweepMs);
        }
    }

    private void OnTelemetrySnapshotUpdated(object? sender, EventArgs e) =>
        _dispatchToUi(() =>
        {
            Dashboard.Refresh();
            if (CurrentSection == NavSection.MachineDetail)
                MachineDetail.Refresh();
            else if (CurrentSection is NavSection.MacroPmc or NavSection.Machines)
                MacroPmcMapper.RefreshLiveValues();
            UpdateTopStrip();
        });

    private void OnSidecarLogLineReceived(object? sender, SidecarLogEntry entry) =>
        _dispatchToUi(() => LogsSettings.AddConsoleLine(entry));

    private string GetMachineHealthColor(string machineId)
    {
        var snap = _telemetryStore.GetMachineSnapshot(machineId);
        if (snap is null || snap.Online == false)
            return "#64748B";
        if (string.Equals(snap.Status, "failed", StringComparison.OrdinalIgnoreCase))
            return "#EF4444";
        return snap.IsStale ? "#F59E0B" : "#22C55E";
    }

    private void OnSidecarStateChanged(object? sender, SidecarState state) =>
        _dispatchToUi(() =>
        {
            if (state == SidecarState.Running && _sidecar.Port is { } port && !string.IsNullOrEmpty(_sidecar.CurrentToken) && !_telemetryClient.IsConnected)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _telemetryClient.ConnectAsync(port, _sidecar.CurrentToken);
                    }
                    catch
                    {
                    }
                });
            }

            if (state is SidecarState.Stopped or SidecarState.Crashed or SidecarState.Faulted)
                _telemetryStore.MarkSidecarOffline();

            IsUnresponsive = state == SidecarState.Unresponsive;
            IsCrashLoopPaused = _sidecar.IsCrashLoopPaused;
            UpdateTopStrip();
        });

    private void OnSidecarExited(object? sender, int exitCode) =>
        _dispatchToUi(() =>
        {
            IsSidecarCrashed = true;
            IsCrashLoopPaused = _sidecar.IsCrashLoopPaused;
            CrashSummaryText = IsCrashLoopPaused
                ? $"Sidecar exited (code {exitCode}) 3 times in 60s — auto-restart paused."
                : $"Sidecar exited unexpectedly (code {exitCode}). Attempting auto-restart...";
            CrashLastLogsText = string.Join(Environment.NewLine, _sidecar.GetLastLogLines(20));
            _telemetryStore.MarkSidecarOffline();
            Dashboard.Refresh();
            UpdateTopStrip();
        });

    private void OnSidecarHealthUpdated(object? sender, HealthResponse health) =>
        _dispatchToUi(UpdateTopStrip);

    private void OnTelemetryConnectionChanged(object? sender, (bool Connected, string? Error) e) =>
        _dispatchToUi(UpdateTopStrip);

    private void UpdateTopStrip()
    {
        var state = _sidecar.State;
        (CollectorStatusText, CollectorStatusColor) = state switch
        {
            SidecarState.Running => ("Running", "#22C55E"),
            SidecarState.Starting => ("Starting", "#38BDF8"),
            SidecarState.Unresponsive => ("Unresponsive", "#F59E0B"),
            SidecarState.Crashed => ("Crashed", "#EF4444"),
            SidecarState.Faulted => ("Faulted", "#EF4444"),
            _ => ("Stopped", "#94A3B8")
        };

        PidText = _sidecar.ProcessId is { } pid ? $"PID {pid}" : "PID —";
        ActiveArchText = string.IsNullOrWhiteSpace(_sidecar.ActiveArch)
            ? Settings.DriverArch.ToString()
            : _sidecar.ActiveArch!;

        var enabledMachines = _draftConfig.Machines.Where(m => m.Enabled).ToList();
        var onlineCount = enabledMachines.Count(m => _telemetryStore.GetMachineSnapshot(m.Id) is { Online: true, IsStale: false });
        OnlineCountText = $"{onlineCount} / {enabledMachines.Count} online";
        LogsSettings.UpdateRuntimeStatus(_telemetryClient.IsConnected);
    }

    private void ShowStatusBanner(string message)
    {
        StatusBannerMessage = message;
        HasStatusBanner = true;
    }

    private static AppConfig CloneConfig(AppConfig source)
    {
        var yaml = ConfigYamlSerializer.SerializeMachines(source);
        return ConfigYamlSerializer.Load(string.Empty, string.Empty, yaml);
    }
}
