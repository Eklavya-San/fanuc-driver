using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using FanucStudio.Contracts.Models;

namespace FanucStudio.Contracts.Validation;

public enum ValidationSeverity
{
    Warning,
    Error
}

public sealed record ValidationIssue(
    string MachineId,
    string FieldPath,
    ValidationSeverity Severity,
    string Message);

public static partial class ConfigValidator
{
    private static readonly HashSet<string> ValidPmcTypes = new(StringComparer.Ordinal)
    {
        "bit", "byte", "word", "long", "float32", "float64"
    };

    private static readonly HashSet<string> ValidMqttNetTypes = new(StringComparer.Ordinal)
    {
        "tcp", "ws"
    };

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MachineIdRegex();

    [GeneratedRegex(@"\A[GFYXARTKCDMNEZ]\d+\.[0-7]\z", RegexOptions.CultureInvariant)]
    private static partial Regex PmcBitAddressRegex();

    [GeneratedRegex(@"\A[GFYXARTKCDMNEZ]\d+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PmcAddressRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostLabelRegex();

    public static IReadOnlyList<ValidationIssue> Validate(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var issues = new List<ValidationIssue>();
        if (config.Machines is null)
        {
            issues.Add(new("config", "machines", ValidationSeverity.Error,
                "Machines list is required."));
            return issues;
        }

        var seenMachineIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enabledShdrPorts = new Dictionary<int, string>();

        for (var i = 0; i < config.Machines.Count; i++)
        {
            var machine = config.Machines[i];
            if (machine is null)
            {
                issues.Add(new($"machines[{i}]", $"machines[{i}]", ValidationSeverity.Error,
                    "Machine configuration entry is required."));
                continue;
            }

            var machineLabel = string.IsNullOrWhiteSpace(machine.Id) ? $"machines[{i}]" : machine.Id;

            ValidateMachineId(machine.Id, machineLabel, seenMachineIds, issues);
            ValidateEndpoint(machine.Endpoint, machineLabel, issues);
            ValidateCollectors(machine, machineLabel, issues);
            ValidateMacroMap(machine.MacroMap, machineLabel, issues);
            ValidatePmcMap(machine.PmcMap, machineLabel, issues);
            ValidateTransport(machine, machineLabel, enabledShdrPorts, issues);
        }

        return issues;
    }

    private static void ValidateMachineId(
        string? id,
        string machineLabel,
        HashSet<string> seenMachineIds,
        List<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            issues.Add(new(machineLabel, "id", ValidationSeverity.Error,
                "Machine ID is required."));
            return;
        }

        if (!MachineIdRegex().IsMatch(id))
        {
            issues.Add(new(machineLabel, "id", ValidationSeverity.Error,
                "Machine ID must match ^[A-Za-z0-9_-]{1,64}$."));
        }

        if (!seenMachineIds.Add(id))
        {
            issues.Add(new(machineLabel, "id", ValidationSeverity.Error,
                $"Duplicate machine ID '{id}'."));
        }
    }

    private static void ValidateEndpoint(
        FanucEndpointConfig? endpoint,
        string machineLabel,
        List<ValidationIssue> issues)
    {
        if (endpoint is null)
        {
            issues.Add(new(machineLabel, "endpoint", ValidationSeverity.Error,
                "Fanuc endpoint configuration is required."));
            return;
        }

        if (!IsValidHost(endpoint.Ip))
        {
            issues.Add(new(machineLabel, "endpoint.ip", ValidationSeverity.Error,
                "Fanuc endpoint IP/hostname must be a valid IPv4, IPv6, or hostname."));
        }

        if (!IsValidPort(endpoint.Port))
        {
            issues.Add(new(machineLabel, "endpoint.port", ValidationSeverity.Error,
                "Fanuc endpoint port must be between 1 and 65535."));
        }

        if (endpoint.TimeoutSeconds is < 1 or > 60)
        {
            issues.Add(new(machineLabel, "endpoint.timeout_s", ValidationSeverity.Error,
                "Fanuc endpoint timeout_s must be between 1 and 60."));
        }

        if (endpoint.SweepMs < 50)
        {
            issues.Add(new(machineLabel, "endpoint.sweep_ms", ValidationSeverity.Error,
                "Fanuc endpoint sweep_ms must be at least 50."));
        }
    }

    private static void ValidateCollectors(
        MachineConfig machine,
        string machineLabel,
        List<ValidationIssue> issues)
    {
        if (machine.Strategy is null)
        {
            issues.Add(new(machineLabel, "strategy", ValidationSeverity.Error,
                "Strategy configuration is required."));
        }
        else if (machine.Strategy.Collectors is null)
        {
            issues.Add(new(machineLabel, "strategy.collectors", ValidationSeverity.Error,
                "Strategy collectors list is required."));
        }
        else if (machine.Strategy.Collectors.Count == 0)
        {
            issues.Add(new(machineLabel, "strategy.collectors", ValidationSeverity.Warning,
                "No collectors configured; at least one collector is recommended."));
        }

        if (machine.GCodeData is null)
        {
            issues.Add(new(machineLabel, "gcode", ValidationSeverity.Error,
                "GCodeData configuration is required."));
        }
        else if (machine.GCodeData.BufferLength < 64)
        {
            issues.Add(new(machineLabel, "gcode.buffer_length", ValidationSeverity.Error,
                "GCodeData.buffer_length must be at least 64."));
        }
    }

    private static void ValidateMacroMap(
        List<MacroMapEntry>? macroMap,
        string machineLabel,
        List<ValidationIssue> issues)
    {
        if (macroMap is null)
        {
            issues.Add(new(machineLabel, "macro.map", ValidationSeverity.Error,
                "Macro map list is required."));
            return;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < macroMap.Count; i++)
        {
            var entry = macroMap[i];
            var prefix = $"macro.map[{i}]";

            if (entry is null)
            {
                issues.Add(new(machineLabel, prefix, ValidationSeverity.Error,
                    "Macro entry is required."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                issues.Add(new(machineLabel, $"{prefix}.id", ValidationSeverity.Error,
                    "Macro entry ID is required."));
            }
            else if (!seenIds.Add(entry.Id))
            {
                issues.Add(new(machineLabel, $"{prefix}.id", ValidationSeverity.Error,
                    $"Duplicate macro entry ID '{entry.Id}'."));
            }

            if (entry.Address is < 0 or > short.MaxValue)
            {
                issues.Add(new(machineLabel, $"{prefix}.address", ValidationSeverity.Error,
                    $"Macro address must be between 0 and {short.MaxValue}."));
            }

            if (entry.Paths is null)
            {
                issues.Add(new(machineLabel, $"{prefix}.path", ValidationSeverity.Error,
                    "Macro entry path list is required."));
                continue;
            }

            if (entry.Paths.Count == 0)
            {
                issues.Add(new(machineLabel, $"{prefix}.path", ValidationSeverity.Warning,
                    "Macro entry path is empty; Macro collector skips entries with empty paths."));
                continue;
            }

            for (var j = 0; j < entry.Paths.Count; j++)
            {
                var path = entry.Paths[j];
                if (path == "%")
                    continue;

                if (!int.TryParse(path, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
                {
                    issues.Add(new(machineLabel, $"{prefix}.path[{j}]", ValidationSeverity.Error,
                        $"Macro path '{path}' must be a positive integer or '%'."));
                }
            }
        }
    }

    private static void ValidatePmcMap(
        List<PmcMapEntry>? pmcMap,
        string machineLabel,
        List<ValidationIssue> issues)
    {
        if (pmcMap is null)
        {
            issues.Add(new(machineLabel, "pmc.map", ValidationSeverity.Error,
                "PMC map list is required."));
            return;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < pmcMap.Count; i++)
        {
            var entry = pmcMap[i];
            var prefix = $"pmc.map[{i}]";

            if (entry is null)
            {
                issues.Add(new(machineLabel, prefix, ValidationSeverity.Error,
                    "PMC entry is required."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                issues.Add(new(machineLabel, $"{prefix}.id", ValidationSeverity.Error,
                    "PMC entry ID is required."));
            }
            else if (!seenIds.Add(entry.Id))
            {
                issues.Add(new(machineLabel, $"{prefix}.id", ValidationSeverity.Error,
                    $"Duplicate PMC entry ID '{entry.Id}'."));
            }

            if (!ValidPmcTypes.Contains(entry.Type))
            {
                issues.Add(new(machineLabel, $"{prefix}.type", ValidationSeverity.Error,
                    $"PMC type '{entry.Type}' must be one of: bit, byte, word, long, float32, float64."));
                continue;
            }

            var isBit = entry.Type == "bit";
            var address = entry.Address ?? string.Empty;
            var matches = isBit
                ? PmcBitAddressRegex().IsMatch(address)
                : PmcAddressRegex().IsMatch(address);

            if (!matches)
            {
                var expected = isBit ? "^[GFYXARTKCDMNEZ]\\d+\\.[0-7]$" : "^[GFYXARTKCDMNEZ]\\d+$";
                issues.Add(new(machineLabel, $"{prefix}.address", ValidationSeverity.Error,
                    $"PMC address '{address}' for type '{entry.Type}' must match {expected}."));
            }
        }
    }

    private static void ValidateTransport(
        MachineConfig machine,
        string machineLabel,
        Dictionary<int, string> enabledShdrPorts,
        List<ValidationIssue> issues)
    {
        switch (machine.Transport)
        {
            case NullTransportConfig:
                break;

            case MqttTransportConfig mqtt:
                if (!ValidMqttNetTypes.Contains(mqtt.NetType))
                {
                    issues.Add(new(machineLabel, "transport.net.type", ValidationSeverity.Error,
                        "MQTT net.type must be 'tcp' or 'ws'."));
                }

                if (!IsValidHost(mqtt.Ip))
                {
                    issues.Add(new(machineLabel, "transport.net.ip", ValidationSeverity.Error,
                        "MQTT broker IP/hostname must be valid."));
                }

                if (!IsValidPort(mqtt.Port))
                {
                    issues.Add(new(machineLabel, "transport.net.port", ValidationSeverity.Error,
                        "MQTT broker port must be between 1 and 65535."));
                }

                if (string.IsNullOrWhiteSpace(mqtt.Topic))
                {
                    issues.Add(new(machineLabel, "transport.topic", ValidationSeverity.Error,
                        "MQTT topic is required."));
                }

                if (!mqtt.Anonymous && string.IsNullOrWhiteSpace(mqtt.User))
                {
                    issues.Add(new(machineLabel, "transport.user", ValidationSeverity.Error,
                        "MQTT user is required when anonymous is false."));
                }
                break;

            case SparkplugBTransportConfig spb:
                if (!IsValidHost(spb.Ip))
                {
                    issues.Add(new(machineLabel, "transport.net.ip", ValidationSeverity.Error,
                        "SparkplugB broker IP/hostname must be valid."));
                }

                if (!IsValidPort(spb.Port))
                {
                    issues.Add(new(machineLabel, "transport.net.port", ValidationSeverity.Error,
                        "SparkplugB broker port must be between 1 and 65535."));
                }

                if (spb.ReconnectSeconds < 1)
                {
                    issues.Add(new(machineLabel, "transport.reconnect_s", ValidationSeverity.Error,
                        "SparkplugB reconnect_s must be at least 1."));
                }

                if (!spb.Anonymous && string.IsNullOrWhiteSpace(spb.User))
                {
                    issues.Add(new(machineLabel, "transport.user", ValidationSeverity.Error,
                        "SparkplugB user is required when anonymous is false."));
                }
                break;

            case InfluxLpTransportConfig influx:
                if (!IsValidHttpUri(influx.Host))
                {
                    issues.Add(new(machineLabel, "transport.host", ValidationSeverity.Error,
                        "InfluxLP host must be a valid HTTP or HTTPS URI."));
                }

                if (string.IsNullOrWhiteSpace(influx.Org))
                {
                    issues.Add(new(machineLabel, "transport.org", ValidationSeverity.Error,
                        "InfluxLP org is required."));
                }

                if (string.IsNullOrWhiteSpace(influx.Bucket))
                {
                    issues.Add(new(machineLabel, "transport.bucket", ValidationSeverity.Error,
                        "InfluxLP bucket is required."));
                }

                if (string.IsNullOrWhiteSpace(influx.Token))
                {
                    issues.Add(new(machineLabel, "transport.token", ValidationSeverity.Error,
                        "InfluxLP token is required."));
                }
                break;

            case ShdrTransportConfig shdr:
                if (string.IsNullOrWhiteSpace(shdr.DeviceName))
                {
                    issues.Add(new(machineLabel, "transport.device_name", ValidationSeverity.Error,
                        "SHDR device_name is required."));
                }

                if (!IsValidPort(shdr.Port))
                {
                    issues.Add(new(machineLabel, "transport.net.port", ValidationSeverity.Error,
                        "SHDR port must be between 1 and 65535."));
                }
                else if (machine.Enabled)
                {
                    if (enabledShdrPorts.TryGetValue(shdr.Port, out var existingMachineId))
                    {
                        issues.Add(new(machineLabel, "transport.net.port", ValidationSeverity.Error,
                            $"SHDR port {shdr.Port} conflicts with enabled machine '{existingMachineId}'."));
                    }
                    else
                    {
                        enabledShdrPorts[shdr.Port] = machineLabel;
                    }
                }

                if (shdr.HeartbeatMs < 1000)
                {
                    issues.Add(new(machineLabel, "transport.net.heartbeat_ms", ValidationSeverity.Error,
                        "SHDR heartbeat_ms must be at least 1000."));
                }
                break;

            default:
                issues.Add(new(machineLabel, "transport", ValidationSeverity.Error,
                    $"Unsupported transport configuration type '{machine.Transport?.GetType().Name ?? "null"}'."));
                break;
        }
    }

    private static bool IsValidPort(int port) => port is >= 1 and <= 65535;

    private static bool IsValidHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
            return false;

        if ((host.Contains(':') || host.Count(c => c == '.') == 3) && IPAddress.TryParse(host, out _))
            return true;

        if (Uri.CheckHostName(host) != UriHostNameType.Dns)
            return false;

        var labels = host.Split('.');
        if (labels.All(label => label.Length > 0 && label.All(char.IsAsciiDigit)))
            return false;

        return labels.All(label => HostLabelRegex().IsMatch(label));
    }

    private static bool IsValidHttpUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        !string.IsNullOrWhiteSpace(uri.Host);
}
