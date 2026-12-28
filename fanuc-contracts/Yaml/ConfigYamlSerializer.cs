using System.Collections;
using System.Globalization;
using FanucStudio.Contracts.Models;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace FanucStudio.Contracts.Yaml;

public sealed class SystemTemplates
{
    public Dictionary<string, string> InfluxTransformers { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> ShdrTransformers { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> ShdrGenerator { get; set; } = new(StringComparer.Ordinal);

    public static SystemTemplates LoadFromSystemYaml(string systemYaml)
    {
        var templates = new SystemTemplates();
        var root = ConfigYamlSerializer.ParseMergedDocument(systemYaml ?? string.Empty);
        if (root is null || !ConfigYamlSerializer.TryGetDict(root, "system", out var system))
            return templates;

        if (ConfigYamlSerializer.TryGetDict(system, "default-influx-transformers", out var influxRoot) &&
            ConfigYamlSerializer.TryGetDict(influxRoot, "transformers", out var influxTransformers))
        {
            templates.InfluxTransformers = ConfigYamlSerializer.ReadStringDictionary(influxTransformers);
        }

        if (ConfigYamlSerializer.TryGetDict(system, "default-shdr-transformers", out var shdrRoot) &&
            ConfigYamlSerializer.TryGetDict(shdrRoot, "transformers", out var shdrTransformers))
        {
            templates.ShdrTransformers = ConfigYamlSerializer.ReadStringDictionary(shdrTransformers);
        }

        if (ConfigYamlSerializer.TryGetDict(system, "default-shdr-model-genny", out var genRoot) &&
            ConfigYamlSerializer.TryGetDict(genRoot, "generator", out var generator))
        {
            ConfigYamlSerializer.FlattenGeneratorTemplates(generator, string.Empty, templates.ShdrGenerator, skipMetadata: true);
        }

        return templates;
    }
}

public static class ConfigYamlSerializer
{
    internal const string DefaultMachineType = "l99.driver.fanuc.FanucMachine, fanuc";
    internal const string DefaultStrategyType = "l99.driver.fanuc.strategies.FanucMultiStrategy, fanuc";
    internal const string DefaultHandlerType = "l99.driver.fanuc.handlers.FanucOne, fanuc";

    internal const string NullTransportType = "l99.driver.fanuc.transports.Null, fanuc";
    internal const string MqttTransportType = "l99.driver.fanuc.transports.MQTT, fanuc";
    internal const string SpbTransportType = "l99.driver.fanuc.transports.SpB, fanuc";
    internal const string InfluxTransportType = "l99.driver.fanuc.transports.InfluxLP, fanuc";
    internal const string ShdrTransportType = "l99.driver.fanuc.transports.SHDR, fanuc";

    internal const string AlarmsCollectorType = "l99.driver.fanuc.collectors.Alarms, fanuc";
    internal const string MessagesCollectorType = "l99.driver.fanuc.collectors.Messages, fanuc";
    internal const string ProductionDataCollectorType = "l99.driver.fanuc.collectors.ProductionData, fanuc";
    internal const string GCodeDataCollectorType = "l99.driver.fanuc.collectors.GCodeData, fanuc";
    internal const string ExternalSubprogramCollectorType = "l99.driver.fanuc.collectors.ProductionDataExternalSubprogramDetails, fanuc";
    internal const string MacroCollectorType = "l99.driver.fanuc.collectors.Macro, fanuc";
    internal const string PmcCollectorType = "l99.driver.fanuc.collectors.Pmc, fanuc";

    public static AppConfig Load(string systemYaml, string userYaml, string machinesYaml)
    {
        var combined = string.Concat(
            systemYaml ?? string.Empty, "\n",
            userYaml ?? string.Empty, "\n",
            machinesYaml ?? string.Empty);

        var root = ParseMergedDocument(combined);
        var config = new AppConfig();

        if (root is null || !TryGetList(root, "machines", out var machinesList))
            return config;

        foreach (var item in machinesList)
        {
            if (item is not IDictionary rawMachine)
                continue;

            config.Machines.Add(ReadMachine(rawMachine));
        }

        return config;
    }

    public static string SerializeMachines(AppConfig config, SystemTemplates? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.Machines is null || config.Machines.Count == 0)
            return "\nmachines: []\n";

        var templates = defaults ?? new SystemTemplates();
        var machineNodes = new List<Dictionary<string, object?>>(config.Machines.Count);

        foreach (var machine in config.Machines)
        {
            if (machine is null)
                continue;

            machineNodes.Add(BuildMachineNode(machine, templates));
        }

        if (machineNodes.Count == 0)
            return "\nmachines: []\n";

        var doc = new Dictionary<string, object?>
        {
            ["machines"] = machineNodes
        };

        var serializer = new SerializerBuilder()
            .DisableAliases()
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.Preserve)
            .WithEventEmitter(next => new YamlTypeTagEmitter(next))
            .WithNewLine("\n")
            .Build();

        var yaml = serializer.Serialize(doc);
        return "\n" + yaml.Trim('\r', '\n') + "\n";
    }

    internal static IDictionary? ParseMergedDocument(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            return null;

        using var reader = new StringReader(yaml);
        var parser = new Parser(reader);
        var mergingParser = new MergingParser(parser);

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();

        return deserializer.Deserialize(mergingParser) as IDictionary;
    }

    private static MachineConfig ReadMachine(IDictionary raw)
    {
        var machine = new MachineConfig
        {
            Id = GetString(raw, "id") ?? string.Empty,
            Enabled = GetBool(raw, "enabled", defaultValue: false),
            Type = GetString(raw, "type") ?? DefaultMachineType,
            StrategyType = GetString(raw, "strategy") ?? DefaultStrategyType,
            HandlerType = GetString(raw, "handler") ?? DefaultHandlerType
        };

        if (TryGetDict(raw, machine.Type, out var machineSection))
        {
            machine.Endpoint.SweepMs = GetInt(machineSection, "sweep_ms", 1000);
            if (TryGetDict(machineSection, "net", out var net))
            {
                machine.Endpoint.Ip = GetString(net, "ip") ?? string.Empty;
                machine.Endpoint.Port = GetInt(net, "port", 8193);
                machine.Endpoint.TimeoutSeconds = GetInt(net, "timeout_s", 3);
            }
        }

        if (TryGetDict(raw, machine.StrategyType, out var strategySection))
        {
            machine.Strategy.StayConnected = GetBool(strategySection, "stay_connected", defaultValue: false);
            if (TryGetList(strategySection, "collectors", out var collectors))
            {
                foreach (var c in collectors)
                {
                    var name = c?.ToString();
                    if (!string.IsNullOrWhiteSpace(name))
                        machine.Strategy.Collectors.Add(name);
                }
            }

            if (TryGetDict(strategySection, "exclusions", out var exclusions))
            {
                foreach (DictionaryEntry entry in exclusions)
                {
                    var keyText = entry.Key?.ToString();
                    if (!int.TryParse(keyText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pathNumber))
                        continue;

                    var items = new List<string>();
                    if (entry.Value is IList list)
                    {
                        foreach (var v in list)
                        {
                            var s = v?.ToString();
                            if (!string.IsNullOrWhiteSpace(s))
                                items.Add(s);
                        }
                    }
                    else if (entry.Value is not null)
                    {
                        var s = entry.Value.ToString();
                        if (!string.IsNullOrWhiteSpace(s))
                            items.Add(s);
                    }

                    machine.Strategy.Exclusions.Add(new PathExclusion
                    {
                        Path = pathNumber,
                        Items = items
                    });
                }
            }
        }

        if (TryGetDict(raw, machine.HandlerType, out var handlerSection))
        {
            machine.Handler.Iso8601 = GetBool(handlerSection, "iso8601", defaultValue: false);
            machine.Handler.ChangeOnly = GetBool(handlerSection, "change_only", defaultValue: true);
            machine.Handler.SkipInternal = GetBool(handlerSection, "skip_internal", defaultValue: true);
        }

        var transportType = GetString(raw, "transport") ?? NullTransportType;
        TryGetDict(raw, transportType, out var transportSection);
        machine.Transport = ReadTransport(transportType, transportSection);

        if (TryGetDict(raw, AlarmsCollectorType, out var alarms))
            machine.Alarms.Stateful = GetBool(alarms, "stateful", defaultValue: true);

        if (TryGetDict(raw, MessagesCollectorType, out var messages))
            machine.Messages.Stateful = GetBool(messages, "stateful", defaultValue: true);

        if (TryGetDict(raw, ProductionDataCollectorType, out var production))
            machine.ProductionData.Unsupported = GetBool(production, "unsupported", defaultValue: false);

        if (TryGetDict(raw, GCodeDataCollectorType, out var gcode))
        {
            machine.GCodeData.BlockCounter = GetBool(gcode, "block_counter", defaultValue: false);
            machine.GCodeData.BufferLength = GetInt(gcode, "buffer_length", 512);
        }

        if (TryGetDict(raw, ExternalSubprogramCollectorType, out var ext) &&
            TryGetDict(ext, "extraction", out var extraction))
        {
            if (TryGetDict(extraction, "files", out var files))
            {
                foreach (DictionaryEntry entry in files)
                {
                    if (int.TryParse(entry.Key?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var programNo))
                        machine.ExternalSubprogram.Files[programNo] = entry.Value?.ToString() ?? string.Empty;
                }
            }

            if (TryGetDict(extraction, "lines", out var lines))
            {
                machine.ExternalSubprogram.LineCount = GetInt(lines, "count", 60);
                machine.ExternalSubprogram.ShowLines = GetBool(lines, "show", defaultValue: false);
                machine.ExternalSubprogram.KeepLines = GetBool(lines, "keep", defaultValue: false);
            }
            else if (TryGetRaw(extraction, "lines", out var rawLines) && rawLines is not null)
            {
                machine.ExternalSubprogram.LineCount = ParseInt(rawLines, 60);
            }

            if (TryGetDict(extraction, "properties", out var props))
            {
                machine.ExternalSubprogram.KeepProperties = GetBool(props, "keep", defaultValue: true);
                if (TryGetDict(props, "map", out var propMap))
                    machine.ExternalSubprogram.PropertyMap = ReadStringDictionary(propMap);
            }
        }

        if (TryGetDict(raw, MacroCollectorType, out var macro) &&
            TryGetList(macro, "map", out var macroMap))
        {
            foreach (var item in macroMap)
            {
                if (item is not IDictionary entry)
                    continue;

                var paths = new List<string>();
                if (TryGetRaw(entry, "path", out var rawPath) && rawPath is not null)
                {
                    if (rawPath is IList pathList)
                    {
                        foreach (var p in pathList)
                        {
                            var s = p?.ToString();
                            if (!string.IsNullOrWhiteSpace(s))
                                paths.Add(s);
                        }
                    }
                    else
                    {
                        var s = rawPath.ToString();
                        if (!string.IsNullOrWhiteSpace(s))
                            paths.Add(s);
                    }
                }

                machine.MacroMap.Add(new MacroMapEntry
                {
                    Id = GetString(entry, "id") ?? string.Empty,
                    Paths = paths,
                    Address = GetInt(entry, "address", 0)
                });
            }
        }

        if (TryGetDict(raw, PmcCollectorType, out var pmc) &&
            TryGetList(pmc, "map", out var pmcMap))
        {
            foreach (var item in pmcMap)
            {
                if (item is not IDictionary entry)
                    continue;

                machine.PmcMap.Add(new PmcMapEntry
                {
                    Id = GetString(entry, "id") ?? string.Empty,
                    Address = GetString(entry, "address") ?? string.Empty,
                    Type = GetString(entry, "type") ?? "word"
                });
            }
        }

        return machine;
    }

    private static TransportConfig ReadTransport(string transportType, IDictionary? section)
    {
        switch (transportType)
        {
            case NullTransportType:
                return new NullTransportConfig();

            case MqttTransportType:
            {
                var cfg = new MqttTransportConfig();
                if (section is null)
                    return cfg;

                cfg.PublishModel = GetBool(section, "publish_model", defaultValue: false);
                cfg.Topic = GetString(section, "topic") ?? cfg.Topic;
                if (TryGetDict(section, "net", out var net))
                {
                    cfg.NetType = GetString(net, "type") ?? cfg.NetType;
                    cfg.Ip = GetString(net, "ip") ?? cfg.Ip;
                    cfg.Port = GetInt(net, "port", cfg.Port);
                }
                cfg.Anonymous = GetBool(section, "anonymous", defaultValue: true);
                cfg.User = GetString(section, "user");
                cfg.Password = GetString(section, "password");
                return cfg;
            }

            case SpbTransportType:
            {
                var cfg = new SparkplugBTransportConfig();
                if (section is null)
                    return cfg;

                if (TryGetDict(section, "overrides", out var overrides))
                {
                    cfg.ScadaId = GetString(overrides, "scada_id");
                    cfg.GroupId = GetString(overrides, "group_id");
                    cfg.NodeId = GetString(overrides, "node_id");
                    cfg.DeviceId = GetString(overrides, "device_id");
                }
                if (TryGetDict(section, "net", out var net))
                {
                    cfg.NetType = GetString(net, "type") ?? cfg.NetType;
                    cfg.Ip = GetString(net, "ip") ?? cfg.Ip;
                    cfg.Port = GetInt(net, "port", cfg.Port);
                }
                cfg.Anonymous = GetBool(section, "anonymous", defaultValue: true);
                cfg.User = GetString(section, "user");
                cfg.Password = GetString(section, "password");
                cfg.ReconnectSeconds = GetInt(section, "reconnect_s", cfg.ReconnectSeconds);
                return cfg;
            }

            case InfluxTransportType:
            {
                var cfg = new InfluxLpTransportConfig();
                if (section is null)
                    return cfg;

                cfg.Host = GetString(section, "host") ?? cfg.Host;
                cfg.Token = GetString(section, "token") ?? string.Empty;
                cfg.Org = GetString(section, "org") ?? string.Empty;
                cfg.Bucket = GetString(section, "bucket") ?? string.Empty;
                if (TryGetDict(section, "transformers", out var transformers))
                    cfg.Transformers = ReadStringDictionary(transformers);
                return cfg;
            }

            case ShdrTransportType:
            {
                var cfg = new ShdrTransportConfig();
                if (section is null)
                    return cfg;

                cfg.DeviceKey = GetString(section, "device_key");
                cfg.DeviceName = GetString(section, "device_name") ?? string.Empty;
                if (TryGetDict(section, "net", out var net))
                {
                    cfg.Port = GetInt(net, "port", cfg.Port);
                    cfg.HeartbeatMs = GetInt(net, "heartbeat_ms", cfg.HeartbeatMs);
                    cfg.FilterDuplicates = GetBool(net, "filter_duplicates", defaultValue: true);
                }
                if (TryGetDict(section, "transformers", out var transformers))
                    cfg.Transformers = ReadStringDictionary(transformers);
                if (TryGetDict(section, "generator", out var generator))
                {
                    cfg.GeneratorEnabled = GetBool(generator, "enabled", defaultValue: true);
                    cfg.GeneratorOutput = GetString(generator, "output") ?? cfg.GeneratorOutput;
                    FlattenGeneratorTemplates(generator, string.Empty, cfg.GeneratorTemplates, skipMetadata: true);
                }
                return cfg;
            }

            default:
                return new NullTransportConfig();
        }
    }

    private static Dictionary<string, object?> BuildMachineNode(MachineConfig machine, SystemTemplates templates)
    {
        var machineType = string.IsNullOrWhiteSpace(machine.Type) ? DefaultMachineType : machine.Type;
        var strategyType = string.IsNullOrWhiteSpace(machine.StrategyType) ? DefaultStrategyType : machine.StrategyType;
        var handlerType = string.IsNullOrWhiteSpace(machine.HandlerType) ? DefaultHandlerType : machine.HandlerType;
        var transport = machine.Transport ?? new NullTransportConfig();
        var transportType = transport.Kind switch
        {
            TransportKind.Null => NullTransportType,
            TransportKind.Mqtt => MqttTransportType,
            TransportKind.SparkplugB => SpbTransportType,
            TransportKind.InfluxLp => InfluxTransportType,
            TransportKind.Shdr => ShdrTransportType,
            _ => NullTransportType
        };

        var endpoint = machine.Endpoint ?? new FanucEndpointConfig();
        var strategy = machine.Strategy ?? new StrategyConfig();
        var handler = machine.Handler ?? new HandlerConfig();
        var collectors = strategy.Collectors ?? [];

        var strategyNode = new Dictionary<string, object?>
        {
            ["stay_connected"] = strategy.StayConnected
        };

        if (strategy.Exclusions is { Count: > 0 })
        {
            var exclusionsNode = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var exclusion in strategy.Exclusions)
            {
                if (exclusion is null)
                    continue;

                var key = exclusion.Path.ToString(CultureInfo.InvariantCulture);
                exclusionsNode[key] = exclusion.Items is { Count: > 0 }
                    ? exclusion.Items.ToList()
                    : null;
            }
            strategyNode["exclusions"] = exclusionsNode;
        }

        strategyNode["collectors"] = collectors.ToList();

        var node = new Dictionary<string, object?>
        {
            ["id"] = machine.Id ?? string.Empty,
            ["enabled"] = machine.Enabled,
            ["type"] = machineType,
            ["strategy"] = strategyType,
            ["handler"] = handlerType,
            ["transport"] = transportType,
            [machineType] = new Dictionary<string, object?>
            {
                ["sweep_ms"] = endpoint.SweepMs,
                ["net"] = new Dictionary<string, object?>
                {
                    ["ip"] = endpoint.Ip ?? string.Empty,
                    ["port"] = endpoint.Port,
                    ["timeout_s"] = endpoint.TimeoutSeconds
                }
            },
            [strategyType] = strategyNode,
            [handlerType] = new Dictionary<string, object?>
            {
                ["iso8601"] = handler.Iso8601,
                ["change_only"] = handler.ChangeOnly,
                ["skip_internal"] = handler.SkipInternal
            },
            [transportType] = BuildTransportNode(transport, templates)
        };

        var alarms = machine.Alarms ?? new AlarmsCollectorConfig();
        node[AlarmsCollectorType] = new Dictionary<string, object?>
        {
            ["stateful"] = alarms.Stateful
        };

        var messages = machine.Messages ?? new MessagesCollectorConfig();
        node[MessagesCollectorType] = new Dictionary<string, object?>
        {
            ["stateful"] = messages.Stateful
        };

        var production = machine.ProductionData ?? new ProductionDataCollectorConfig();
        node[ProductionDataCollectorType] = new Dictionary<string, object?>
        {
            ["unsupported"] = production.Unsupported
        };

        var gcode = machine.GCodeData ?? new GCodeDataCollectorConfig();
        node[GCodeDataCollectorType] = new Dictionary<string, object?>
        {
            ["block_counter"] = gcode.BlockCounter,
            ["buffer_length"] = gcode.BufferLength
        };

        var ext = machine.ExternalSubprogram ?? new ExternalSubprogramConfig();
        var extFiles = ext.Files ?? [];
        var extProps = ext.PropertyMap ?? [];
        if (extFiles.Count > 0 || extProps.Count > 0 || collectors.Contains(ExternalSubprogramCollectorType, StringComparer.Ordinal))
        {
            var filesNode = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in extFiles)
                filesNode[kv.Key.ToString(CultureInfo.InvariantCulture)] = kv.Value ?? string.Empty;

            var propMapNode = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in extProps)
                propMapNode[kv.Key] = kv.Value ?? string.Empty;

            node[ExternalSubprogramCollectorType] = new Dictionary<string, object?>
            {
                ["extraction"] = new Dictionary<string, object?>
                {
                    ["files"] = filesNode,
                    ["lines"] = new Dictionary<string, object?>
                    {
                        ["count"] = ext.LineCount,
                        ["show"] = ext.ShowLines,
                        ["keep"] = ext.KeepLines
                    },
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["keep"] = ext.KeepProperties,
                        ["map"] = propMapNode
                    }
                }
            };
        }

        var macroMap = machine.MacroMap ?? [];
        if (macroMap.Count > 0 || collectors.Contains(MacroCollectorType, StringComparer.Ordinal))
        {
            var entries = new List<Dictionary<string, object?>>(macroMap.Count);
            foreach (var entry in macroMap)
            {
                if (entry is null)
                    continue;

                object? pathValue = entry.Paths switch
                {
                    null or { Count: 0 } => null,
                    { Count: 1 } => entry.Paths[0],
                    _ => entry.Paths.ToList()
                };

                entries.Add(new Dictionary<string, object?>
                {
                    ["id"] = entry.Id ?? string.Empty,
                    ["path"] = pathValue,
                    ["address"] = entry.Address
                });
            }

            node[MacroCollectorType] = new Dictionary<string, object?>
            {
                ["map"] = entries
            };
        }

        var pmcMap = machine.PmcMap ?? [];
        if (pmcMap.Count > 0 || collectors.Contains(PmcCollectorType, StringComparer.Ordinal))
        {
            var entries = new List<Dictionary<string, object?>>(pmcMap.Count);
            foreach (var entry in pmcMap)
            {
                if (entry is null)
                    continue;

                entries.Add(new Dictionary<string, object?>
                {
                    ["id"] = entry.Id ?? string.Empty,
                    ["address"] = entry.Address ?? string.Empty,
                    ["type"] = entry.Type ?? "word"
                });
            }

            node[PmcCollectorType] = new Dictionary<string, object?>
            {
                ["map"] = entries
            };
        }

        return node;
    }

    private static Dictionary<string, object?> BuildTransportNode(TransportConfig transport, SystemTemplates templates) =>
        transport switch
        {
            NullTransportConfig => new Dictionary<string, object?>
            {
                ["enabled"] = true
            },
            MqttTransportConfig mqtt => new Dictionary<string, object?>
            {
                ["publish_model"] = mqtt.PublishModel,
                ["topic"] = mqtt.Topic ?? string.Empty,
                ["net"] = new Dictionary<string, object?>
                {
                    ["type"] = mqtt.NetType ?? "tcp",
                    ["ip"] = mqtt.Ip ?? "127.0.0.1",
                    ["port"] = mqtt.Port
                },
                ["anonymous"] = mqtt.Anonymous,
                ["user"] = mqtt.User,
                ["password"] = mqtt.Password
            },
            SparkplugBTransportConfig spb => new Dictionary<string, object?>
            {
                ["overrides"] = new Dictionary<string, object?>
                {
                    ["scada_id"] = spb.ScadaId,
                    ["group_id"] = spb.GroupId,
                    ["node_id"] = spb.NodeId,
                    ["device_id"] = spb.DeviceId
                },
                ["net"] = new Dictionary<string, object?>
                {
                    ["type"] = spb.NetType ?? "tcp",
                    ["ip"] = spb.Ip ?? "127.0.0.1",
                    ["port"] = spb.Port
                },
                ["anonymous"] = spb.Anonymous,
                ["user"] = spb.User,
                ["password"] = spb.Password,
                ["reconnect_s"] = spb.ReconnectSeconds
            },
            InfluxLpTransportConfig influx => new Dictionary<string, object?>
            {
                ["transformers"] = CopyDictionary(
                    influx.Transformers is { Count: > 0 } ? influx.Transformers : templates.InfluxTransformers),
                ["host"] = influx.Host ?? string.Empty,
                ["token"] = influx.Token ?? string.Empty,
                ["org"] = influx.Org ?? string.Empty,
                ["bucket"] = influx.Bucket ?? string.Empty
            },
            ShdrTransportConfig shdr => new Dictionary<string, object?>
            {
                ["transformers"] = CopyDictionary(
                    shdr.Transformers is { Count: > 0 } ? shdr.Transformers : templates.ShdrTransformers),
                ["generator"] = BuildGeneratorNode(
                    shdr.GeneratorEnabled,
                    shdr.GeneratorOutput ?? "./user/mtc_device_{{device}}.xml",
                    shdr.GeneratorTemplates is { Count: > 0 } ? shdr.GeneratorTemplates : templates.ShdrGenerator),
                ["device_key"] = shdr.DeviceKey,
                ["device_name"] = shdr.DeviceName ?? string.Empty,
                ["net"] = new Dictionary<string, object?>
                {
                    ["port"] = shdr.Port,
                    ["heartbeat_ms"] = shdr.HeartbeatMs,
                    ["filter_duplicates"] = shdr.FilterDuplicates
                }
            },
            _ => new Dictionary<string, object?>
            {
                ["enabled"] = true
            }
        };

    private static Dictionary<string, object?> BuildGeneratorNode(
        bool enabled,
        string output,
        Dictionary<string, string>? flatTemplates)
    {
        var generator = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["enabled"] = enabled,
            ["output"] = output
        };

        if (flatTemplates is null)
            return generator;

        foreach (var (key, value) in flatTemplates)
        {
            if (string.IsNullOrEmpty(key) || key is "enabled" or "output")
                continue;

            var segments = key.Split('.');
            var current = generator;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var segment = segments[i];
                if (!current.TryGetValue(segment, out var existing) || existing is not Dictionary<string, object?> child)
                {
                    child = new Dictionary<string, object?>(StringComparer.Ordinal);
                    current[segment] = child;
                }
                current = child;
            }

            current[segments[^1]] = value ?? string.Empty;
        }

        return generator;
    }

    private static Dictionary<string, object?> CopyDictionary(Dictionary<string, string>? source)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (source is null)
            return copy;

        foreach (var (k, v) in source)
            copy[k] = v ?? string.Empty;

        return copy;
    }

    internal static void FlattenGeneratorTemplates(
        IDictionary source,
        string prefix,
        Dictionary<string, string> target,
        bool skipMetadata)
    {
        foreach (DictionaryEntry entry in source)
        {
            var key = entry.Key?.ToString();
            if (string.IsNullOrEmpty(key))
                continue;

            if (skipMetadata && string.IsNullOrEmpty(prefix) && key is "enabled" or "output")
                continue;

            var fullKey = string.IsNullOrEmpty(prefix) ? key : $"{prefix}.{key}";
            if (entry.Value is IDictionary nested)
            {
                FlattenGeneratorTemplates(nested, fullKey, target, skipMetadata: false);
            }
            else if (entry.Value is not null)
            {
                target[fullKey] = entry.Value.ToString() ?? string.Empty;
            }
        }
    }

    internal static Dictionary<string, string> ReadStringDictionary(IDictionary source)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in source)
        {
            var key = entry.Key?.ToString();
            if (key is null)
                continue;

            result[key] = entry.Value?.ToString() ?? string.Empty;
        }

        return result;
    }

    internal static bool TryGetRaw(IDictionary dict, string key, out object? value)
    {
        foreach (DictionaryEntry entry in dict)
        {
            if (string.Equals(entry.Key?.ToString(), key, StringComparison.Ordinal))
            {
                value = entry.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    internal static bool TryGetDict(IDictionary dict, string key, out IDictionary value)
    {
        if (TryGetRaw(dict, key, out var raw) && raw is IDictionary nested)
        {
            value = nested;
            return true;
        }

        value = null!;
        return false;
    }

    private static bool TryGetList(IDictionary dict, string key, out IList value)
    {
        if (TryGetRaw(dict, key, out var raw) && raw is IList list)
        {
            value = list;
            return true;
        }

        value = null!;
        return false;
    }

    private static string? GetString(IDictionary dict, string key)
    {
        if (!TryGetRaw(dict, key, out var raw) || raw is null)
            return null;

        return raw.ToString();
    }

    private static bool GetBool(IDictionary dict, string key, bool defaultValue)
    {
        if (!TryGetRaw(dict, key, out var raw) || raw is null)
            return defaultValue;

        return raw switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => defaultValue
        };
    }

    private static int GetInt(IDictionary dict, string key, int defaultValue)
    {
        if (!TryGetRaw(dict, key, out var raw) || raw is null)
            return defaultValue;

        return ParseInt(raw, defaultValue);
    }

    private static int ParseInt(object raw, int defaultValue) => raw switch
    {
        int i => i,
        long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
        short s => s,
        byte b => b,
        string str when int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => defaultValue
    };
}
