using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Validation;
using l99.driver.@base;
using l99.driver.fanuc.ipc;
using l99.driver.fanuc.utils.gcode;

// ReSharper disable once CheckNamespace
namespace l99.driver.fanuc.simulation;

public static class SimulatedMachineRunner
{
    private const short SimPath = 1;
    private const string SimPathText = "1";
    private const string ExclusionWildcard = "%";

    private const string MachineInfoCollector = "l99.driver.fanuc.collectors.MachineInfo";
    private const string StateDataCollector = "l99.driver.fanuc.collectors.StateData";
    private const string ProductionDataCollector = "l99.driver.fanuc.collectors.ProductionData";
    private const string ToolDataCollector = "l99.driver.fanuc.collectors.ToolData";
    private const string GCodeDataCollector = "l99.driver.fanuc.collectors.GCodeData";
    private const string AxisDataCollector = "l99.driver.fanuc.collectors.AxisData";
    private const string SpindleDataCollector = "l99.driver.fanuc.collectors.SpindleData";
    private const string AlarmsCollector = "l99.driver.fanuc.collectors.Alarms";
    private const string MessagesCollector = "l99.driver.fanuc.collectors.Messages";
    private const string MacroCollector = "l99.driver.fanuc.collectors.Macro";
    private const string PmcCollector = "l99.driver.fanuc.collectors.Pmc";

    private static readonly string[] SimAxes = ["X", "Y", "Z"];
    private static readonly string[] SimSpindles = ["S"];
    private static readonly string[] SimGCodeProgram =
    [
        "N10 G90 G54 G17 G21",
        "N20 T01 M06",
        "N30 S2400 M03",
        "N40 G00 X0.0 Y0.0 Z25.0",
        "N50 G01 Z-2.5 F450.0",
        "N60 G01 X48.0 Y12.5 F600.0",
        "N70 G01 X48.0 Y36.0 F600.0",
        "N80 G00 Z25.0 M05"
    ];

    public static async Task RunAsync(AppConfig config, CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.Machines is null || config.Machines.Count == 0)
            return;

        var errorsByMachine = new Dictionary<string, List<ValidationIssue>>(StringComparer.OrdinalIgnoreCase);
        foreach (var issue in ConfigValidator.Validate(config))
        {
            if (issue.Severity != ValidationSeverity.Error)
                continue;

            if (!errorsByMachine.TryGetValue(issue.MachineId, out var list))
            {
                list = [];
                errorsByMachine[issue.MachineId] = list;
            }

            list.Add(issue);
        }

        var machineTasks = new List<Task>();

        for (var i = 0; i < config.Machines.Count; i++)
        {
            var machine = config.Machines[i];
            if (machine is null || !machine.Enabled)
                continue;

            var machineLabel = string.IsNullOrWhiteSpace(machine.Id) ? $"machines[{i}]" : machine.Id;
            if (errorsByMachine.TryGetValue(machineLabel, out var errors) && errors.Count > 0)
            {
                MachineStatusRegistry.Set(
                    machineLabel,
                    MachineLifecycleState.Failed,
                    "config",
                    errors[0].Message);
                continue;
            }

            machineTasks.Add(SimulateMachineAsync(machine, stoppingToken));
        }

        if (machineTasks.Count > 0)
            await Task.WhenAll(machineTasks).ConfigureAwait(false);
    }

    private static async Task SimulateMachineAsync(MachineConfig machine, CancellationToken stoppingToken)
    {
        MachineStatusRegistry.Set(machine.Id, MachineLifecycleState.Initializing, "simulate");

        try
        {
            await Task.Delay(50, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        MachineStatusRegistry.Set(machine.Id, MachineLifecycleState.Ok);

        var collectors = CollectEnabledCollectorNames(machine);
        var hasMachine = collectors.Contains(MachineInfoCollector);
        var hasState = collectors.Contains(StateDataCollector);
        var hasProduction = collectors.Contains(ProductionDataCollector);
        var hasTool = collectors.Contains(ToolDataCollector);
        var hasGCode = collectors.Contains(GCodeDataCollector);
        var hasAxis = collectors.Contains(AxisDataCollector);
        var hasSpindle = collectors.Contains(SpindleDataCollector);
        var hasAlarms = collectors.Contains(AlarmsCollector);
        var hasMessages = collectors.Contains(MessagesCollector);
        var hasMacro = collectors.Contains(MacroCollector);
        var hasPmc = collectors.Contains(PmcCollector);

        var pathExclusion = machine.Strategy?.Exclusions?.FirstOrDefault(e => e.Path == SimPath);
        var exclusionItems = pathExclusion?.Items;
        var skipWholePath = exclusionItems is not null &&
                            exclusionItems.Contains(ExclusionWildcard, StringComparer.Ordinal);
        var skipPathData = skipWholePath ||
                           (pathExclusion is not null && (exclusionItems is null || exclusionItems.Count == 0));

        var sweepInterval = TimeSpan.FromMilliseconds(Math.Max(50, machine.Endpoint.SweepMs));
        var uptime = Stopwatch.StartNew();
        var sweepWatch = new Stopwatch();
        var tick = 0;
        var prevPositions = new double[SimAxes.Length];
        var lastModified = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        while (!stoppingToken.IsCancellationRequested)
        {
            sweepWatch.Restart();
            var deltaMs = tick == 0 ? 0.0 : sweepInterval.TotalMilliseconds;
            var invocationCount = 0;

            if (!skipPathData)
            {
                if (hasMachine)
                {
                    TelemetryTap.PublishData(machine.Id, VeneerNames.Machine, SimPath, null, deltaMs, BuildMachinePayload());
                    invocationCount++;
                }

                if (hasState)
                {
                    TelemetryTap.PublishData(machine.Id, VeneerNames.State, SimPath, null, deltaMs, BuildStatePayload(tick));
                    invocationCount++;
                }

                if (hasProduction)
                {
                    var unsupported = machine.ProductionData?.Unsupported ?? false;
                    TelemetryTap.PublishData(
                        machine.Id,
                        VeneerNames.Production,
                        SimPath,
                        null,
                        deltaMs,
                        BuildProductionPayload(tick, unsupported, lastModified));
                    invocationCount++;
                }

                if (hasTool)
                {
                    TelemetryTap.PublishData(machine.Id, VeneerNames.Tool, SimPath, null, deltaMs, BuildToolPayload(tick));
                    invocationCount++;
                }

                if (hasGCode)
                {
                    TelemetryTap.PublishData(machine.Id, VeneerNames.GCode, SimPath, null, deltaMs, BuildGCodePayload(tick));
                    invocationCount++;
                }

                if (hasAlarms)
                {
                    TelemetryTap.PublishData(machine.Id, VeneerNames.Alarms, SimPath, null, deltaMs, BuildAlarmsPayload());
                    invocationCount++;
                }

                if (hasMessages)
                {
                    TelemetryTap.PublishData(machine.Id, VeneerNames.Messages, SimPath, null, deltaMs, BuildMessagesPayload());
                    invocationCount++;
                }

                if (hasMacro)
                {
                    TelemetryTap.PublishData(machine.Id, VeneerNames.Macro, SimPath, null, deltaMs, BuildMacroPayload(machine, tick));
                    invocationCount++;
                }
            }

            if (hasAxis && !skipWholePath)
            {
                for (var axisIdx = 0; axisIdx < SimAxes.Length; axisIdx++)
                {
                    var axisName = SimAxes[axisIdx];
                    if (exclusionItems is not null && exclusionItems.Contains(axisName, StringComparer.Ordinal))
                        continue;

                    var absPos = Math.Round(Math.Sin(tick * 0.2 + axisIdx * 1.1) * 50.0, 3);
                    var motion = tick > 0 && absPos != prevPositions[axisIdx];
                    prevPositions[axisIdx] = absPos;

                    TelemetryTap.PublishData(
                        machine.Id,
                        VeneerNames.Axis,
                        SimPath,
                        axisName,
                        deltaMs,
                        BuildAxisPayload((short)(axisIdx + 1), axisName, absPos, motion, tick, axisIdx));
                    invocationCount++;
                }
            }

            if (hasSpindle && !skipWholePath)
            {
                for (var spIdx = 0; spIdx < SimSpindles.Length; spIdx++)
                {
                    var spindleName = SimSpindles[spIdx];
                    if (exclusionItems is not null && exclusionItems.Contains(spindleName, StringComparer.Ordinal))
                        continue;

                    TelemetryTap.PublishData(
                        machine.Id,
                        VeneerNames.Spindle,
                        SimPath,
                        spindleName,
                        deltaMs,
                        BuildSpindlePayload((short)(spIdx + 1), spindleName, tick));
                    invocationCount++;
                }
            }

            if (hasPmc)
            {
                TelemetryTap.PublishData(
                    machine.Id,
                    VeneerNames.Pmc,
                    null,
                    null,
                    deltaMs,
                    BuildPmcPayload(machine, tick));
                invocationCount++;
            }

            sweepWatch.Stop();
            TelemetryTap.PublishData(
                machine.Id,
                VeneerNames.FocasPerf,
                null,
                null,
                deltaMs,
                BuildFocasPerfPayload(sweepWatch.ElapsedMilliseconds, invocationCount));

            TelemetryTap.PublishSweep(
                machine.Id,
                online: true,
                healthy: true,
                uptimeMs: uptime.Elapsed.TotalMilliseconds);

            tick++;

            var remaining = sweepInterval - sweepWatch.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(remaining, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private static HashSet<string> CollectEnabledCollectorNames(MachineConfig machine)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var collectors = machine.Strategy?.Collectors;
        if (collectors is null)
            return result;

        foreach (var raw in collectors)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var commaIndex = raw.IndexOf(',');
            var typeName = (commaIndex >= 0 ? raw[..commaIndex] : raw).Trim();
            if (typeName.Length > 0)
                result.Add(typeName);
        }

        return result;
    }

    private static ExpandoObject BuildMachinePayload()
    {
        dynamic value = new ExpandoObject();
        value.focas_support = new[] { "30", "i", "B", "M" };
        value.loader_control = false;
        value.i_series = true;
        value.compound_machining = false;
        value.transfer_line = false;
        value.model = "MODEL B";
        value.model_code = (byte)2;
        value.max_axis = (short)8;
        value.cnc_type = "Series 30i";
        value.cnc_type_code = "30";
        value.mt_type = "Machining center";
        value.mt_type_code = "M";
        value.series = "G401";
        value.version = "09.0";
        value.axes = (short)SimAxes.Length;
        return value;
    }

    private static ExpandoObject BuildStatePayload(int tick)
    {
        var toolNum = 1 + (tick / 8) % 6;
        dynamic value = new ExpandoObject();
        value.mode = "AUTOMATIC";
        value.execution = "ACTIVE";
        value.aut = (short)1;
        value.run = (short)3;
        value.motion = (short)1;
        value.mstb = (short)0;
        value.emergency = (short)0;
        value.alarm = (short)0;
        value.timers = new ExpandoObject();
        value.timers.poweron_min = 120 + tick / 60;
        value.timers.operating_min = 95 + tick / 60;
        value.timers.cutting_min = 60 + tick / 60;
        value.@override = new ExpandoObject();
        value.@override.feed = 100;
        value.@override.rapid = 100;
        value.@override.spindle = 100;
        value.modal = new ExpandoObject();
        value.modal.m1 = 0;
        value.modal.m2 = 0;
        value.modal.m3 = 0;
        value.modal.t = toolNum;
        return value;
    }

    private static ExpandoObject BuildProductionPayload(int tick, bool unsupported, string modifiedIso)
    {
        var produced = 10 + tick / 10;
        dynamic value = new ExpandoObject();
        value.program = new ExpandoObject();
        value.program.executing = new ExpandoObject();
        value.program.executing.name = unsupported ? "O1001" : "UNAVAILABLE";
        value.program.executing.path = unsupported ? "//CNC_MEM/USER/PATH1/O1001" : "UNAVAILABLE";
        value.program.executing.sequence = unsupported ? 10 + (tick % SimGCodeProgram.Length) * 10 : -1;
        value.program.current = new ExpandoObject();
        value.program.current.name = "O1001";
        value.program.current.number = 1001;
        value.program.current.size_b = 1024;
        value.program.current.comment = "(SIM PART)";
        value.program.current.modified = modifiedIso;
        value.program.selected = new ExpandoObject();
        value.program.selected.name = "O1001";
        value.program.selected.number = 1001;
        value.program.selected.size_b = 1024;
        value.program.selected.comment = "(SIM PART)";
        value.program.selected.modified = modifiedIso;
        value.pieces = new ExpandoObject();
        value.pieces.produced = produced;
        value.pieces.produced_life = 1000 + produced;
        value.pieces.remaining = Math.Max(0, 50 - (produced % 50));
        value.timers = new ExpandoObject();
        value.timers.cycle_time_ms = 42000 + (tick % 10) * 1000;
        return value;
    }

    private static ExpandoObject BuildToolPayload(int tick)
    {
        dynamic value = new ExpandoObject();
        value.tool = 1 + (tick / 8) % 6;
        value.group = 1;
        return value;
    }

    private static ExpandoObject BuildGCodePayload(int tick)
    {
        var idx = tick % SimGCodeProgram.Length;
        dynamic value = new ExpandoObject();
        value.blocks = new[]
        {
            new Block
            {
                BlockNumber = idx,
                BlockText = SimGCodeProgram[idx]
            }
        };
        return value;
    }

    private static ExpandoObject BuildAxisPayload(
        short axisNumber,
        string axisName,
        double absPos,
        bool motion,
        int tick,
        int axisIdx)
    {
        dynamic value = new ExpandoObject();
        value.number = axisNumber;
        value.name = axisName;
        value.feed = motion ? 450 + axisIdx * 25 : 0;
        value.feed_eu = "mm/min";
        value.load = Math.Round(18.0 + axisIdx * 4.5 + Math.Abs(Math.Sin(tick * 0.2 + axisIdx)) * 12.0, 2);
        value.load_eu = "percent";
        value.servo_temp = (sbyte)(36 + axisIdx + (tick % 4));
        value.servo_temp_eu = "celsius";
        value.coder_temp = (sbyte)(31 + axisIdx + (tick % 3));
        value.coder_temp_eu = "celsius";
        value.power = 320 + axisIdx * 40 + (tick % 5) * 15;
        value.power_eu = "watt";
        value.alarms = new ExpandoObject();
        value.alarms.overtravel = false;
        value.alarms.overheat = false;
        value.position = new ExpandoObject();
        value.position.absolute = absPos;
        value.position.machine = Math.Round(absPos + 120.0 + axisIdx * 10.0, 3);
        value.position.relative = Math.Round(absPos * 0.5, 3);
        value.position.distance = Math.Round(Math.Abs(Math.Cos(tick * 0.2 + axisIdx)) * 15.0, 3);
        value.motion = motion;
        return value;
    }

    private static ExpandoObject BuildSpindlePayload(short spindleNumber, string spindleName, int tick)
    {
        var speed = 2400 + (int)Math.Round(Math.Sin(tick * 0.15) * 120.0);
        dynamic value = new ExpandoObject();
        value.number = spindleNumber;
        value.name = spindleName;
        value.speed = speed;
        value.speed_eu = "rpm";
        value.load = Math.Round(24.0 + Math.Abs(Math.Sin(tick * 0.2)) * 18.0, 2);
        value.load_eu = "percent";
        value.maxrpm = 12000;
        value.maxrpm_eu = "rpm";
        value.gearratio = 1;
        value.temperature = (sbyte)(42 + (tick % 5));
        value.temperature_eu = "celsius";
        value.power = 1850 + (tick % 6) * 50;
        value.power_eu = "watt";
        value.status_lnk = true;
        value.status_ssa = false;
        value.status_sca = false;
        value.status_cme = false;
        value.status_cer = false;
        value.status_sne = false;
        value.status_fre = false;
        value.status_cre = false;
        value.coder_feedback = (tick * 128) % 4096;
        value.loop_deviation = 0;
        value.sync_error = 0;
        value.position = (tick * 64) % 4096;
        value.position_eu = "pulse";
        value.error = (short)0;
        value.warning = (short)0;
        return value;
    }

    private static ExpandoObject BuildAlarmsPayload()
    {
        dynamic value = new ExpandoObject();
        value.alarms = new Dictionary<string, object>(StringComparer.Ordinal);
        return value;
    }

    private static ExpandoObject BuildMessagesPayload()
    {
        dynamic value = new ExpandoObject();
        value.messages = new Dictionary<string, object>(StringComparer.Ordinal);
        return value;
    }

    private static Dictionary<string, ExpandoObject> BuildMacroPayload(MachineConfig machine, int tick)
    {
        var result = new Dictionary<string, ExpandoObject>(StringComparer.Ordinal);
        if (machine.MacroMap is null)
            return result;

        foreach (var entry in machine.MacroMap)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || entry.Paths is null || entry.Paths.Count == 0)
                continue;

            if (!entry.Paths.Contains(SimPathText, StringComparer.Ordinal) &&
                !entry.Paths.Contains(ExclusionWildcard, StringComparer.Ordinal))
                continue;

            dynamic item = new ExpandoObject();
            item.address = entry.Address;
            item.value = Math.Round(100.0 + (entry.Address % 50) + Math.Sin(tick * 0.25 + entry.Address) * 5.0, 3);
            result[entry.Id] = item;
        }

        return result;
    }

    private static Dictionary<string, ExpandoObject> BuildPmcPayload(MachineConfig machine, int tick)
    {
        var result = new Dictionary<string, ExpandoObject>(StringComparer.Ordinal);
        if (machine.PmcMap is null)
            return result;

        for (var i = 0; i < machine.PmcMap.Count; i++)
        {
            var entry = machine.PmcMap[i];
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id))
                continue;

            object? typedValue = entry.Type switch
            {
                "bit" => (tick + i) & 1,
                "byte" => (byte)((tick * 3 + i * 7) % 256),
                "word" => (short)(1000 + ((tick * 10 + i * 13) % 500)),
                "long" => 100 + tick + i,
                "float32" => (float)Math.Round(12.5 + Math.Sin(tick * 0.2 + i) * 2.5, 3),
                "float64" => Math.Round(250.0 + Math.Cos(tick * 0.15 + i) * 10.0, 4),
                _ => null
            };

            if (typedValue is null)
                continue;

            dynamic item = new ExpandoObject();
            item.address = entry.Address;
            item.type = entry.Type;
            item.value = typedValue;
            result[entry.Id] = item;
        }

        return result;
    }

    private static ExpandoObject BuildFocasPerfPayload(long sweepElapsedMs, int invocationCount)
    {
        var hasInvocations = invocationCount > 0;
        dynamic value = new ExpandoObject();
        value.sweep_ms = sweepElapsedMs;
        value.invocation = new ExpandoObject();
        value.invocation.count = invocationCount;
        value.invocation.max_method = hasInvocations ? "cnc_rddynamic2" : "none";
        value.invocation.max_ms = hasInvocations ? 4 : 0;
        value.invocation.min_ms = hasInvocations ? 1 : 0;
        value.invocation.avg_ms = hasInvocations ? 2 : 0;
        value.invocation.sum_ms = hasInvocations ? invocationCount * 2 : 0;
        value.invocation.failed_methods = Array.Empty<object>();
        return value;
    }
}
