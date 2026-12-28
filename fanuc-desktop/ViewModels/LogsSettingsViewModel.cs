using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Desktop.Services;

namespace FanucStudio.Desktop.ViewModels;

public sealed partial class LogsSettingsViewModel : ObservableObject
{
    public static IReadOnlyList<string> LevelFilterOptions { get; } = ["ALL", "DEBUG", "INFO", "WARN", "ERROR"];
    public static IReadOnlyList<string> ThemeOptions { get; } = ["System", "Light", "Dark"];
    public static IReadOnlyList<DriverArchitecture> DriverArchOptions { get; } =
        [DriverArchitecture.Auto, DriverArchitecture.X86, DriverArchitecture.X64];

    private readonly ConfigRepository _configRepo;
    private readonly SidecarProcessManager _sidecar;
    private readonly Action<StudioSettings> _onSaveSettings;
    private readonly Func<Task> _onStart;
    private readonly Func<Task> _onStop;
    private readonly Func<Task> _onRestart;
    private readonly Func<Task> _onReloadConfig;
    private readonly Func<Task> _onResetDefaults;
    private readonly List<SidecarLogEntry> _allLogs = [];

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private string _sidecarStatusText = "Stopped";
    [ObservableProperty] private string _pidText = "—";
    [ObservableProperty] private string _activeArchText = "—";
    [ObservableProperty] private string _ipcStateText = "Disconnected";
    [ObservableProperty] private string _uptimeText = "0s";

    [ObservableProperty] private string _selectedLevelFilter = "ALL";
    [ObservableProperty] private string _logSearchText = string.Empty;
    [ObservableProperty] private bool _followTail = true;

    [ObservableProperty] private DriverArchitecture _driverArch;
    [ObservableProperty] private bool _simulateMode;
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private string _theme = "System";
    [ObservableProperty] private bool _isWindows = OperatingSystem.IsWindows();
    [ObservableProperty] private string _configDirPath = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string? _selectedBackupPath;

    public ObservableCollection<SidecarLogEntry> FilteredLogs { get; } = [];
    public ObservableCollection<string> LogArchiveFiles { get; } = [];
    public ObservableCollection<string> BackupFiles { get; } = [];

    public LogsSettingsViewModel(
        ConfigRepository configRepo,
        SidecarProcessManager sidecar,
        StudioSettings initialSettings,
        Action<StudioSettings> onSaveSettings,
        Func<Task> onStart,
        Func<Task> onStop,
        Func<Task> onRestart,
        Func<Task> onReloadConfig,
        Func<Task> onResetDefaults)
    {
        _configRepo = configRepo ?? throw new ArgumentNullException(nameof(configRepo));
        _sidecar = sidecar ?? throw new ArgumentNullException(nameof(sidecar));
        _onSaveSettings = onSaveSettings ?? throw new ArgumentNullException(nameof(onSaveSettings));
        _onStart = onStart ?? throw new ArgumentNullException(nameof(onStart));
        _onStop = onStop ?? throw new ArgumentNullException(nameof(onStop));
        _onRestart = onRestart ?? throw new ArgumentNullException(nameof(onRestart));
        _onReloadConfig = onReloadConfig ?? throw new ArgumentNullException(nameof(onReloadConfig));
        _onResetDefaults = onResetDefaults ?? throw new ArgumentNullException(nameof(onResetDefaults));

        ConfigDirPath = configRepo.ConfigDir;
        LoadSettings(initialSettings);
        RefreshFiles();
    }

    public void LoadSettings(StudioSettings settings)
    {
        DriverArch = settings.DriverArch;
        SimulateMode = settings.SimulateMode;
        MinimizeToTray = settings.MinimizeToTray;
        Theme = settings.Theme;
    }

    public void AddConsoleLine(SidecarLogEntry entry)
    {
        if (_allLogs.Count >= SidecarProcessManager.LogCapacity)
            _allLogs.RemoveAt(0);

        _allLogs.Add(entry);
        if (MatchesFilter(entry))
            FilteredLogs.Add(entry);
    }

    public void UpdateRuntimeStatus(bool ipcConnected)
    {
        SidecarStatusText = _sidecar.State.ToString();
        PidText = _sidecar.ProcessId?.ToString() ?? "—";
        ActiveArchText = _sidecar.ActiveArch ?? DriverArch.ToString();
        IpcStateText = ipcConnected ? $"Connected (:{_sidecar.Port})" : "Disconnected";
        UptimeText = _sidecar.Uptime > TimeSpan.Zero ? $"{(int)_sidecar.Uptime.TotalSeconds}s" : "0s";
    }

    public void RefreshFiles()
    {
        LogArchiveFiles.Clear();
        if (Directory.Exists(_configRepo.LogsDir))
        {
            foreach (var file in Directory.EnumerateFiles(_configRepo.LogsDir, "driver*.log").OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
                LogArchiveFiles.Add(file);
        }

        BackupFiles.Clear();
        foreach (var backup in _configRepo.ListBackups())
            BackupFiles.Add(backup);

        SelectedBackupPath ??= BackupFiles.FirstOrDefault();
    }

    partial void OnSelectedLevelFilterChanged(string value) => RebuildFilteredLogs();
    partial void OnLogSearchTextChanged(string value) => RebuildFilteredLogs();

    [RelayCommand]
    public Task StartSidecarAsync() => _onStart();

    [RelayCommand]
    public Task StopSidecarAsync() => _onStop();

    [RelayCommand]
    public Task RestartSidecarAsync() => _onRestart();

    [RelayCommand]
    public void ClearConsole()
    {
        _allLogs.Clear();
        FilteredLogs.Clear();
        _sidecar.ClearLogs();
    }

    public string GetVisibleConsoleText() =>
        string.Join(Environment.NewLine, FilteredLogs.Select(e => $"{e.TimestampUtc:HH:mm:ss} [{e.Stream}] {e.Line}"));

    [RelayCommand]
    public void OpenConfigFolder() => MainWindowViewModel.OpenFolder(_configRepo.ConfigDir);

    [RelayCommand]
    public void OpenLogsFolder() => MainWindowViewModel.OpenFolder(_configRepo.LogsDir);

    public void ExportRedactedZip(string destinationPath)
    {
        _configRepo.ExportRedactedDiagnosticsZip(destinationPath, _allLogs.Select(l => l.Line));
        StatusMessage = $"Exported redacted diagnostics bundle to {destinationPath}.";
    }

    [RelayCommand]
    public void SaveRuntimeSettings()
    {
        _onSaveSettings(new StudioSettings
        {
            DriverArch = DriverArch,
            SimulateMode = SimulateMode,
            MinimizeToTray = MinimizeToTray,
            Theme = Theme
        });
        StatusMessage = "Saved runtime settings.";
    }

    [RelayCommand]
    public async Task RestoreSelectedBackupAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedBackupPath))
            return;

        _configRepo.RestoreBackup(SelectedBackupPath);
        await _onReloadConfig();
        RefreshFiles();
        StatusMessage = $"Restored {Path.GetFileName(SelectedBackupPath)}.";
    }

    [RelayCommand]
    public async Task ResetDefaultsAsync()
    {
        await _onResetDefaults();
        RefreshFiles();
        StatusMessage = "Reset config.machines.yml to empty defaults.";
    }

    private void RebuildFilteredLogs()
    {
        FilteredLogs.Clear();
        foreach (var entry in _allLogs)
        {
            if (MatchesFilter(entry))
                FilteredLogs.Add(entry);
        }
    }

    private bool MatchesFilter(SidecarLogEntry entry)
    {
        if (!string.Equals(SelectedLevelFilter, "ALL", StringComparison.OrdinalIgnoreCase) &&
            !entry.Line.Contains(SelectedLevelFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = LogSearchText.Trim();
        return query.Length == 0 || entry.Line.Contains(query, StringComparison.OrdinalIgnoreCase);
    }
}
