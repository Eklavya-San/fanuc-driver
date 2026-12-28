using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;
using FanucStudio.Desktop.Services;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Newtonsoft.Json.Linq;
using SkiaSharp;
using ChartAxis = LiveChartsCore.SkiaSharpView.Axis;

namespace FanucStudio.Desktop.ViewModels;

public sealed record AxisRowViewModel(
    string Name,
    string AbsPos,
    string MachPos,
    string RelPos,
    string DistPos,
    string Feed,
    string Load,
    string ServoTemp,
    string CoderTemp,
    string Power,
    bool Motion);

public sealed record SpindleCardViewModel(
    string Name,
    string Speed,
    string Load,
    string MaxRpm,
    string GearRatio,
    string Temperature,
    string Power,
    string StatusText);

public sealed record AlarmMessageRow(string Kind, string Code, string State, string Message, string Timestamp);

public sealed record GCodeBlockRow(int BlockNumber, string BlockText);

public sealed record RegisterLiveRow(string Kind, string Id, string Address, string Type, string Value);

public sealed partial class MachineDetailViewModel : ObservableObject
{
    private const int MaxSweepPoints = 60;

    private readonly TelemetryStore _store;
    private readonly Action _onBack;
    private readonly Func<DateTimeOffset> _clock;
    private MachineConfig? _machine;

    [ObservableProperty] private string _machineId = string.Empty;
    [ObservableProperty] private string _model = "—";
    [ObservableProperty] private string _endpoint = "—";
    [ObservableProperty] private string _mode = "—";
    [ObservableProperty] private string _execution = "—";
    [ObservableProperty] private string _emergencyText = "—";
    [ObservableProperty] private string _activeToolText = "—";
    [ObservableProperty] private string _sweepMsText = "—";
    [ObservableProperty] private string _ageBadgeText = "—";
    [ObservableProperty] private bool _isStale;
    [ObservableProperty] private int _selectedPath = 1;
    [ObservableProperty] private int _selectedTabIndex;

    // Overview tab
    [ObservableProperty] private string _feedOverrideText = "—";
    [ObservableProperty] private string _rapidOverrideText = "—";
    [ObservableProperty] private string _spindleOverrideText = "—";
    [ObservableProperty] private string _powerOnTimerText = "—";
    [ObservableProperty] private string _operatingTimerText = "—";
    [ObservableProperty] private string _cuttingTimerText = "—";
    [ObservableProperty] private string _cycleTimeText = "—";
    [ObservableProperty] private string _activeProgramText = "—";
    [ObservableProperty] private string _partsProducedText = "—";
    [ObservableProperty] private string _partsLifeText = "—";
    [ObservableProperty] private string _partsRemainingText = "—";
    [ObservableProperty] private string _cncSeriesVersionText = "—";

    // Diagnostics tab
    [ObservableProperty] private string _focasPerfSummaryText = "No sweeps yet";
    [ObservableProperty] private string _rawLatestJson = "{}";

    public ObservableCollection<int> AvailablePaths { get; } = [1];
    public ObservableCollection<AxisRowViewModel> Axes { get; } = [];
    public ObservableCollection<SpindleCardViewModel> Spindles { get; } = [];
    public ObservableCollection<AlarmMessageRow> AlarmsAndMessages { get; } = [];
    public ObservableCollection<GCodeBlockRow> GCodeBlocks { get; } = [];
    public ObservableCollection<RegisterLiveRow> Registers { get; } = [];
    public ObservableCollection<FocasFailedMethod> FailedMethods { get; } = [];
    public ObservableCollection<double> SweepSamples { get; } = [];

    public ISeries[] SweepSeries { get; }
    public ChartAxis[] SweepXAxes { get; } = [new ChartAxis { Name = "Sweeps", ShowSeparatorLines = false }];
    public ChartAxis[] SweepYAxes { get; } = [new ChartAxis { Name = "ms", MinLimit = 0 }];

    public MachineDetailViewModel(
        TelemetryStore store,
        Action onBack,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _onBack = onBack ?? throw new ArgumentNullException(nameof(onBack));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        SweepSeries =
        [
            new LineSeries<double>
            {
                Name = "Sweep ms",
                Values = SweepSamples,
                Fill = null,
                GeometrySize = 0,
                LineSmoothness = 0.25,
                Stroke = new SolidColorPaint(SKColor.Parse("#38BDF8")) { StrokeThickness = 2 }
            }
        ];
    }

    [RelayCommand]
    public void BackToDashboard() => _onBack();

    partial void OnSelectedPathChanged(int value) => Refresh();

    public void SetMachine(MachineConfig machine)
    {
        _machine = machine ?? throw new ArgumentNullException(nameof(machine));
        MachineId = machine.Id;
        Endpoint = $"{machine.Endpoint.Ip}:{machine.Endpoint.Port}";
        SweepSamples.Clear();
        SelectedPath = 1;
        Refresh();
    }

    public void Refresh()
    {
        if (_machine is null)
            return;

        var entries = _store.GetEntriesForMachine(_machine.Id);
        var snap = _store.GetMachineSnapshot(_machine.Id);
        var now = _clock();

        UpdateAvailablePaths(entries);

        Model = snap?.SysInfo?["model"]?.Value<string>() ?? "—";
        var series = snap?.SysInfo?["series"]?.Value<string>() ?? "—";
        var version = snap?.SysInfo?["version"]?.Value<string>() ?? "—";
        CncSeriesVersionText = $"{snap?.SysInfo?["cnc_type"]?.Value<string>() ?? "—"} · {series} / {version}";

        IsStale = snap?.IsStale ?? true;
        AgeBadgeText = snap?.LastSweepAtUtc is { } lastSeen
            ? $"{(IsStale ? "stale" : "fresh")} · {Math.Max(0, (int)Math.Round((now - lastSeen).TotalSeconds))}s ago"
            : "awaiting sweep";

        SweepMsText = snap?.FocasPerf is { } perf
            ? $"{perf.SweepMs:F1} ms"
            : snap?.ObservedSweepMs is { } obs
                ? $"{obs:F1} ms"
                : "—";

        var cleared = snap?.MotionReadoutsCleared ?? true;
        Mode = snap?.Mode ?? "—";
        Execution = snap?.Execution ?? "—";
        EmergencyText = snap?.Emergency is { } em ? (em == 0 ? "OK" : $"E-STOP ({em})") : "—";

        FeedOverrideText = !cleared && snap?.FeedOverride is { } fo ? $"{fo}%" : "—";
        RapidOverrideText = !cleared && snap?.RapidOverride is { } ro ? $"{ro}%" : "—";
        SpindleOverrideText = !cleared && snap?.SpindleOverride is { } so ? $"{so}%" : "—";

        var stateObj = FindEntryData(entries, VeneerNames.State, SelectedPath) as JObject;
        if (stateObj?["timers"] is JObject timers)
        {
            PowerOnTimerText = FormatMinutes(timers["poweron_min"]?.Value<double?>());
            OperatingTimerText = FormatMinutes(timers["operating_min"]?.Value<double?>());
            CuttingTimerText = FormatMinutes(timers["cutting_min"]?.Value<double?>());
        }

        var toolObj = FindEntryData(entries, VeneerNames.Tool, SelectedPath) as JObject;
        ActiveToolText = toolObj?["tool"]?.Value<int?>() is { } tool ? $"T{tool:D2}" : "—";

        var prodObj = FindEntryData(entries, VeneerNames.Production, SelectedPath) as JObject;
        ActiveProgramText = snap?.ActiveProgram ?? "—";
        PartsProducedText = prodObj?["pieces"]?["produced"]?.Value<int?>()?.ToString() ?? "—";
        PartsLifeText = prodObj?["pieces"]?["produced_life"]?.Value<int?>()?.ToString() ?? "—";
        PartsRemainingText = prodObj?["pieces"]?["remaining"]?.Value<int?>()?.ToString() ?? "—";
        CycleTimeText = prodObj?["timers"]?["cycle_time_ms"]?.Value<long?>() is { } ctMs
            ? $"{ctMs / 1000.0:F1} s"
            : "—";

        PopulateAxes(entries, cleared);
        PopulateSpindles(entries, cleared);
        PopulateAlarmsAndMessages(entries);
        PopulateGCode(entries);
        PopulateRegisters(entries);
        PopulateDiagnostics(snap, entries);
    }

    private void UpdateAvailablePaths(IReadOnlyList<TelemetryEntrySnapshot> entries)
    {
        var paths = entries.Where(e => e.Key.Path.HasValue).Select(e => e.Key.Path!.Value).Distinct().OrderBy(p => p).ToList();
        if (paths.Count == 0)
            paths.Add(1);

        if (!paths.SequenceEqual(AvailablePaths))
        {
            AvailablePaths.Clear();
            foreach (var p in paths)
                AvailablePaths.Add(p);
        }

        if (!paths.Contains(SelectedPath))
            SelectedPath = paths[0];
    }

    private void PopulateAxes(IReadOnlyList<TelemetryEntrySnapshot> entries, bool cleared)
    {
        Axes.Clear();
        foreach (var entry in entries
                     .Where(e => e.Key.Veneer == VeneerNames.Axis && (e.Key.Path == SelectedPath || !e.Key.Path.HasValue))
                     .OrderBy(e => e.Key.SliceKey, StringComparer.Ordinal))
        {
            if (entry.Data is not JObject obj)
                continue;

            var pos = obj["position"] as JObject;
            Axes.Add(new AxisRowViewModel(
                Name: obj["name"]?.Value<string>() ?? entry.Key.SliceKey ?? "?",
                AbsPos: FormatDouble(pos?["absolute"]?.Value<double?>(), 3),
                MachPos: FormatDouble(pos?["machine"]?.Value<double?>(), 3),
                RelPos: FormatDouble(pos?["relative"]?.Value<double?>(), 3),
                DistPos: FormatDouble(pos?["distance"]?.Value<double?>(), 3),
                Feed: cleared ? "—" : FormatDouble(obj["feed"]?.Value<double?>(), 0),
                Load: cleared ? "—" : $"{FormatDouble(obj["load"]?.Value<double?>(), 1)}%",
                ServoTemp: $"{FormatDouble(obj["servo_temp"]?.Value<double?>(), 0)} °C",
                CoderTemp: $"{FormatDouble(obj["coder_temp"]?.Value<double?>(), 0)} °C",
                Power: $"{FormatDouble(obj["power"]?.Value<double?>(), 0)} W",
                Motion: !cleared && (obj["motion"]?.Value<bool?>() ?? false)));
        }
    }

    private void PopulateSpindles(IReadOnlyList<TelemetryEntrySnapshot> entries, bool cleared)
    {
        Spindles.Clear();
        foreach (var entry in entries
                     .Where(e => e.Key.Veneer == VeneerNames.Spindle && (e.Key.Path == SelectedPath || !e.Key.Path.HasValue))
                     .OrderBy(e => e.Key.SliceKey, StringComparer.Ordinal))
        {
            if (entry.Data is not JObject obj)
                continue;

            var err = obj["error"]?.Value<int?>() ?? 0;
            var warn = obj["warning"]?.Value<int?>() ?? 0;
            var status = err != 0 ? $"Error {err}" : warn != 0 ? $"Warn {warn}" : "Healthy";

            Spindles.Add(new SpindleCardViewModel(
                Name: obj["name"]?.Value<string>() ?? entry.Key.SliceKey ?? "S",
                Speed: cleared ? "—" : $"{FormatDouble(obj["speed"]?.Value<double?>(), 0)} RPM",
                Load: cleared ? "—" : $"{FormatDouble(obj["load"]?.Value<double?>(), 1)}%",
                MaxRpm: $"{FormatDouble(obj["maxrpm"]?.Value<double?>(), 0)} RPM",
                GearRatio: obj["gearratio"]?.ToString() ?? "—",
                Temperature: $"{FormatDouble(obj["temperature"]?.Value<double?>(), 0)} °C",
                Power: $"{FormatDouble(obj["power"]?.Value<double?>(), 0)} W",
                StatusText: status));
        }
    }

    private void PopulateAlarmsAndMessages(IReadOnlyList<TelemetryEntrySnapshot> entries)
    {
        AlarmsAndMessages.Clear();

        foreach (var entry in entries.Where(e => e.Key.Veneer == VeneerNames.Alarms))
        {
            if (entry.Data is not JObject obj || obj["alarms"] is not JObject alarms)
                continue;

            foreach (var prop in alarms.Properties())
            {
                if (prop.Value is not JObject a)
                    continue;

                AlarmsAndMessages.Add(new AlarmMessageRow(
                    "Alarm",
                    prop.Name,
                    a["state"]?.Value<string>() ?? "ACTIVE",
                    a["message"]?.Value<string>() ?? string.Empty,
                    a["timestamp"]?.Value<string>() ?? "—"));
            }
        }

        foreach (var entry in entries.Where(e => e.Key.Veneer == VeneerNames.Messages))
        {
            if (entry.Data is not JObject obj || obj["messages"] is not JObject msgs)
                continue;

            foreach (var prop in msgs.Properties())
            {
                if (prop.Value is not JObject m)
                    continue;

                AlarmsAndMessages.Add(new AlarmMessageRow(
                    "Message",
                    prop.Name,
                    m["state"]?.Value<string>() ?? "ACTIVE",
                    m["message"]?.Value<string>() ?? string.Empty,
                    m["timestamp"]?.Value<string>() ?? "—"));
            }
        }
    }

    private void PopulateGCode(IReadOnlyList<TelemetryEntrySnapshot> entries)
    {
        GCodeBlocks.Clear();
        var gcodeObj = FindEntryData(entries, VeneerNames.GCode, SelectedPath) as JObject;
        if (gcodeObj?["blocks"] is not JArray blocks)
            return;

        foreach (var item in blocks.OfType<JObject>())
        {
            var number = item["blockNumber"]?.Value<int?>() ?? item["block_number"]?.Value<int?>() ?? 0;
            var text = item["blockText"]?.Value<string>() ?? item["block_text"]?.Value<string>() ?? string.Empty;
            GCodeBlocks.Add(new GCodeBlockRow(number, text));
        }
    }

    private void PopulateRegisters(IReadOnlyList<TelemetryEntrySnapshot> entries)
    {
        Registers.Clear();

        if (FindEntryData(entries, VeneerNames.Macro, SelectedPath) is JObject macroObj)
        {
            foreach (var prop in macroObj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (prop.Value is not JObject item)
                    continue;

                Registers.Add(new RegisterLiveRow(
                    "Macro",
                    prop.Name,
                    $"#{item["address"]}",
                    "double",
                    item["value"]?.ToString() ?? "—"));
            }
        }

        if (FindEntryData(entries, VeneerNames.Pmc, null) is JObject pmcObj)
        {
            foreach (var prop in pmcObj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (prop.Value is not JObject item)
                    continue;

                Registers.Add(new RegisterLiveRow(
                    "PMC",
                    prop.Name,
                    item["address"]?.Value<string>() ?? "—",
                    item["type"]?.Value<string>() ?? "—",
                    item["value"]?.ToString() ?? "—"));
            }
        }
    }

    private void PopulateDiagnostics(MachineTelemetrySnapshot? snap, IReadOnlyList<TelemetryEntrySnapshot> entries)
    {
        FailedMethods.Clear();
        if (snap?.FocasPerf is { } perf)
        {
            FocasPerfSummaryText =
                $"Sweep {perf.SweepMs:F1} ms · {perf.InvocationCount} calls · min {perf.MinMs:F0} / avg {perf.AvgMs:F0} / max {perf.MaxMs:F0} ms ({perf.MaxMethod}) · sum {perf.SumMs:F0} ms";

            foreach (var fm in perf.FailedMethods)
                FailedMethods.Add(fm);

            SweepSamples.Add(perf.SweepMs);
            while (SweepSamples.Count > MaxSweepPoints)
                SweepSamples.RemoveAt(0);
        }
        else
        {
            FocasPerfSummaryText = "No FocasPerf telemetry received yet.";
        }

        var snapshotObj = new JObject();
        foreach (var entry in entries.OrderBy(e => e.Key.Veneer, StringComparer.Ordinal))
        {
            var label = entry.Key.SliceKey is not null
                ? $"{entry.Key.Veneer}[p{entry.Key.Path?.ToString() ?? "*"}:{entry.Key.SliceKey}]"
                : $"{entry.Key.Veneer}[p{entry.Key.Path?.ToString() ?? "*"}]";
            snapshotObj[label] = entry.Data;
        }

        RawLatestJson = Newtonsoft.Json.JsonConvert.SerializeObject(snapshotObj, Newtonsoft.Json.Formatting.Indented, IpcJson.Settings);
    }

    private static JToken? FindEntryData(IReadOnlyList<TelemetryEntrySnapshot> entries, string veneer, int? path) =>
        entries.FirstOrDefault(e => e.Key.Veneer == veneer && e.Key.Path == path)?.Data ??
        entries.FirstOrDefault(e => e.Key.Veneer == veneer)?.Data;

    private static string FormatDouble(double? value, int decimals) =>
        value is { } d && double.IsFinite(d) ? d.ToString($"F{decimals}") : "—";

    private static string FormatMinutes(double? minutes) =>
        minutes is { } m && double.IsFinite(m) ? $"{m / 60.0:F1} h ({m:F0} m)" : "—";
}
