using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Desktop.Services;
using Newtonsoft.Json.Linq;

namespace FanucStudio.Desktop.ViewModels;

public sealed partial class MachineCardViewModel : ObservableObject
{
    public string MachineId { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string Model { get; init; } = "—";
    public string CncType { get; init; } = "—";
    public string StatusBadgeText { get; init; } = "Offline";
    public string StatusColor { get; init; } = "#94A3B8";
    public string ModeExecutionText { get; init; } = "—";
    public string ActiveProgram { get; init; } = "—";
    public string SpindleRpmText { get; init; } = "—";
    public double SpindleLoadPercent { get; init; }
    public string SpindleLoadText { get; init; } = "—";
    public string PartsText { get; init; } = "—";
    public double PartsProgressPercent { get; init; }
    public string OverridesText { get; init; } = "—";
    public string SweepMsText { get; init; } = "—";
    public bool IsFailed { get; init; }
    public bool IsOffline { get; init; }
    public bool IsStale { get; init; }
    public bool HasActiveAlarm { get; init; }
    public string ActiveAlarmText { get; init; } = string.Empty;
    public string AgeBadgeText { get; init; } = string.Empty;
    public string ErrorDetail { get; init; } = string.Empty;
    public string FilterCategory { get; init; } = "Failed/Offline";

    public IRelayCommand OpenDetailCommand { get; init; } = null!;
    public IRelayCommand OpenMachinesManagerCommand { get; init; } = null!;
    public IRelayCommand OpenLogsCommand { get; init; } = null!;
}

public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly TelemetryStore _store;
    private readonly Func<IReadOnlyList<MachineConfig>> _getMachines;
    private readonly Action _onSeedDemoMachines;
    private readonly Action _onAddMachine;
    private readonly Action<string> _onOpenDetail;
    private readonly Action<string> _onOpenMachinesManager;
    private readonly Action _onOpenLogs;
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<MachineCardViewModel> _allCards = [];

    public static IReadOnlyList<string> StatusFilterOptions { get; } =
        ["All", "Running", "Hold", "Alarm", "Failed/Offline", "Stale"];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedStatusFilter = "All";
    [ObservableProperty] private int _runningCount;
    [ObservableProperty] private int _holdCount;
    [ObservableProperty] private int _alarmCount;
    [ObservableProperty] private int _failedOrOfflineCount;
    [ObservableProperty] private bool _isEmpty = true;

    public ObservableCollection<MachineCardViewModel> FilteredCards { get; } = [];

    public DashboardViewModel(
        TelemetryStore store,
        Func<IReadOnlyList<MachineConfig>> getMachines,
        Action onSeedDemoMachines,
        Action onAddMachine,
        Action<string> onOpenDetail,
        Action<string> onOpenMachinesManager,
        Action onOpenLogs,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _getMachines = getMachines ?? throw new ArgumentNullException(nameof(getMachines));
        _onSeedDemoMachines = onSeedDemoMachines ?? throw new ArgumentNullException(nameof(onSeedDemoMachines));
        _onAddMachine = onAddMachine ?? throw new ArgumentNullException(nameof(onAddMachine));
        _onOpenDetail = onOpenDetail ?? throw new ArgumentNullException(nameof(onOpenDetail));
        _onOpenMachinesManager = onOpenMachinesManager ?? throw new ArgumentNullException(nameof(onOpenMachinesManager));
        _onOpenLogs = onOpenLogs ?? throw new ArgumentNullException(nameof(onOpenLogs));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    partial void OnSearchTextChanged(string value) => ApplyFilters();
    partial void OnSelectedStatusFilterChanged(string value) => ApplyFilters();

    [RelayCommand]
    public void SeedDemoMachines() => _onSeedDemoMachines();

    [RelayCommand]
    public void AddMachine() => _onAddMachine();

    [RelayCommand]
    public void SelectFilter(string filter) => SelectedStatusFilter = filter;

    public void Refresh()
    {
        var now = _clock();
        var machines = _getMachines().Where(m => m is not null && m.Enabled).ToList();
        IsEmpty = machines.Count == 0;

        _allCards.Clear();
        var running = 0;
        var hold = 0;
        var alarm = 0;
        var failedOrOffline = 0;

        foreach (var machine in machines)
        {
            var snap = _store.GetMachineSnapshot(machine.Id);
            var card = BuildCard(machine, snap, now);
            _allCards.Add(card);

            switch (card.FilterCategory)
            {
                case "Running": running++; break;
                case "Hold": hold++; break;
                case "Alarm": alarm++; break;
                default: failedOrOffline++; break;
            }
        }

        RunningCount = running;
        HoldCount = hold;
        AlarmCount = alarm;
        FailedOrOfflineCount = failedOrOffline;
        ApplyFilters();
    }

    private MachineCardViewModel BuildCard(MachineConfig machine, MachineTelemetrySnapshot? snap, DateTimeOffset now)
    {
        var isFailed = string.Equals(snap?.Status, "failed", StringComparison.OrdinalIgnoreCase);
        var isOffline = snap is null || snap.Online == false || string.Equals(snap.Status, "offline", StringComparison.OrdinalIgnoreCase);
        var isStale = snap?.IsStale ?? true;
        var cleared = snap?.MotionReadoutsCleared ?? true;

        var activeAlarmText = ReadActiveAlarmSummary(machine.Id);
        var hasAlarm = (snap?.Alarm ?? 0) > 0 || !string.IsNullOrEmpty(activeAlarmText);

        var (badge, color, category) = ClassifyCard(snap, isFailed, isOffline, hasAlarm);
        var ageBadge = BuildAgeBadge(snap, isFailed, isOffline, isStale, now);

        var model = snap?.SysInfo?["model"]?.Value<string>() ?? "—";
        var cncType = snap?.SysInfo?["cnc_type"]?.Value<string>() ?? "—";
        var rpmText = !cleared && snap?.SpindleRpm is { } rpm ? $"{rpm:F0} RPM" : "—";
        var loadVal = !cleared && snap?.SpindleLoad is { } load ? Math.Clamp(load, 0, 100) : 0;
        var loadText = !cleared && snap?.SpindleLoad is { } loadValRaw ? $"{loadValRaw:F1}%" : "—";
        var overridesText = !cleared && (snap?.FeedOverride is not null || snap?.RapidOverride is not null || snap?.SpindleOverride is not null)
            ? $"F:{snap?.FeedOverride?.ToString() ?? "—"}% R:{snap?.RapidOverride?.ToString() ?? "—"}% S:{snap?.SpindleOverride?.ToString() ?? "—"}%"
            : "—";

        var produced = snap?.PartsProduced ?? 0;
        var remaining = snap?.PartsRemaining ?? 0;
        var total = produced + remaining;
        var partsProgress = total > 0 ? Math.Clamp(produced * 100.0 / total, 0, 100) : 0;
        var partsText = snap?.PartsProduced is not null ? $"{produced} / {(total > 0 ? total.ToString() : "—")}" : "—";

        var sweepText = snap?.FocasPerf is { } perf
            ? $"{perf.SweepMs:F0} ms"
            : snap?.ObservedSweepMs is { } obs
                ? $"{obs:F0} ms"
                : $"{machine.Endpoint.SweepMs} ms cfg";

        var errorDetail = isFailed
            ? $"{snap?.Stage ?? "init"}: {snap?.Error ?? "Unknown error"}"
            : isOffline && !string.IsNullOrWhiteSpace(snap?.Error)
                ? snap.Error!
                : string.Empty;

        var modeExec = snap?.Mode is not null || snap?.Execution is not null
            ? $"{snap?.Mode ?? "—"} · {snap?.Execution ?? "—"}"
            : "—";

        return new MachineCardViewModel
        {
            MachineId = machine.Id,
            Endpoint = $"{machine.Endpoint.Ip}:{machine.Endpoint.Port}",
            Model = model,
            CncType = cncType,
            StatusBadgeText = badge,
            StatusColor = color,
            ModeExecutionText = modeExec,
            ActiveProgram = snap?.ActiveProgram ?? "—",
            SpindleRpmText = rpmText,
            SpindleLoadPercent = loadVal,
            SpindleLoadText = loadText,
            PartsText = partsText,
            PartsProgressPercent = partsProgress,
            OverridesText = overridesText,
            SweepMsText = sweepText,
            IsFailed = isFailed,
            IsOffline = isOffline,
            IsStale = isStale,
            HasActiveAlarm = hasAlarm,
            ActiveAlarmText = !string.IsNullOrEmpty(activeAlarmText) ? activeAlarmText : (hasAlarm ? "Active CNC alarm" : string.Empty),
            AgeBadgeText = ageBadge,
            ErrorDetail = errorDetail,
            FilterCategory = category,
            OpenDetailCommand = new RelayCommand(() => _onOpenDetail(machine.Id)),
            OpenMachinesManagerCommand = new RelayCommand(() => _onOpenMachinesManager(machine.Id)),
            OpenLogsCommand = new RelayCommand(_onOpenLogs)
        };
    }

    private string ReadActiveAlarmSummary(string machineId)
    {
        var entries = _store.GetEntriesForMachine(machineId)
            .Where(e => e.Key.Veneer == VeneerNames.Alarms);

        foreach (var entry in entries)
        {
            if (entry.Data is not JObject obj || obj["alarms"] is not JObject alarms)
                continue;

            foreach (var prop in alarms.Properties())
            {
                if (prop.Value is not JObject alarmObj)
                    continue;

                var state = alarmObj["state"]?.Value<string>();
                if (string.Equals(state, "CLEARED", StringComparison.OrdinalIgnoreCase))
                    continue;

                var msg = alarmObj["message"]?.Value<string>() ?? prop.Name;
                return $"{prop.Name}: {msg}";
            }
        }

        return string.Empty;
    }

    private static (string Badge, string Color, string Category) ClassifyCard(
        MachineTelemetrySnapshot? snap,
        bool isFailed,
        bool isOffline,
        bool hasAlarm)
    {
        if (isFailed)
            return ("Failed to Load", "#EF4444", "Failed/Offline");

        if (isOffline || snap is null)
            return (snap?.Status == "initializing" ? "Initializing" : "Offline", "#64748B", "Failed/Offline");

        if (hasAlarm)
            return ("Alarm", "#EF4444", "Alarm");

        var exec = snap.Execution ?? string.Empty;
        if (exec.Contains("HOLD", StringComparison.OrdinalIgnoreCase) ||
            exec.Contains("STOP", StringComparison.OrdinalIgnoreCase) ||
            exec.Contains("INTERRUPTED", StringComparison.OrdinalIgnoreCase))
        {
            return ("Hold", "#F59E0B", "Hold");
        }

        if (exec.Contains("ACTIVE", StringComparison.OrdinalIgnoreCase) ||
            exec.Contains("RUN", StringComparison.OrdinalIgnoreCase))
        {
            return ("Running", "#22C55E", "Running");
        }

        return ("Online", "#38BDF8", "Running");
    }

    private static string BuildAgeBadge(
        MachineTelemetrySnapshot? snap,
        bool isFailed,
        bool isOffline,
        bool isStale,
        DateTimeOffset now)
    {
        if (isFailed)
            return "failed";

        if (snap?.LastSweepAtUtc is not { } lastSeen)
            return isOffline ? "offline" : "awaiting sweep";

        var ageSeconds = Math.Max(0, (int)Math.Round((now - lastSeen).TotalSeconds));
        var ageText = ageSeconds >= 60 ? $"{ageSeconds / 60}m ago" : $"{ageSeconds}s ago";

        if (snap.MotionReadoutsCleared)
            return $"unavailable · {ageText}";

        if (isStale)
            return $"stale · {ageText}";

        return $"fresh · {ageText}";
    }

    private void ApplyFilters()
    {
        FilteredCards.Clear();
        var query = SearchText.Trim();
        var filter = SelectedStatusFilter;

        foreach (var card in _allCards)
        {
            if (filter == "Stale" && !card.IsStale)
                continue;
            else if (filter != "All" && filter != "Stale" && !string.Equals(card.FilterCategory, filter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (query.Length > 0 &&
                !card.MachineId.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !card.Endpoint.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !card.Model.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredCards.Add(card);
        }
    }
}
