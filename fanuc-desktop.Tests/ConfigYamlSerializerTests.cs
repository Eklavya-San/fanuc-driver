using System.Collections;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Validation;
using FanucStudio.Contracts.Yaml;
using l99.driver.@base;
using NLog;
using Xunit;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace FanucStudio.Tests;

public class ConfigYamlSerializerTests
{
    private static readonly string ExamplesDir = FindExamplesDir();

    private static string FindExamplesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "examples", "windows");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate examples/windows directory.");
    }

    private static (string SystemYaml, string UserYaml, string MachinesYaml) ReadExampleConfigs() =>
    (
        File.ReadAllText(Path.Combine(ExamplesDir, "config.system.yml")),
        File.ReadAllText(Path.Combine(ExamplesDir, "config.user.yml")),
        File.ReadAllText(Path.Combine(ExamplesDir, "config.machines.yml"))
    );

    private static string CreateTempNlogConfig(string tempDir)
    {
        var logDir = Path.Combine(tempDir, "logs");
        Directory.CreateDirectory(logDir);
        var source = File.ReadAllText(Path.Combine(ExamplesDir, "nlog.config"));
        var normalizedLogDir = logDir.Replace('\\', '/');
        var updated = source.Replace(@".\logs\", normalizedLogDir + "/", StringComparison.Ordinal);
        var path = Path.Combine(tempDir, "nlog.config");
        File.WriteAllText(path, updated);
        return path;
    }

    private static dynamic LoadThroughBootstrap(string systemYaml, string userYaml, string machinesYaml)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fanuc-yaml-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var previousLogConfig = LogManager.Configuration;
        try
        {
            var sysPath = Path.Combine(tempDir, "config.system.yml");
            var userPath = Path.Combine(tempDir, "config.user.yml");
            var machinesPath = Path.Combine(tempDir, "config.machines.yml");
            var nlogPath = CreateTempNlogConfig(tempDir);

            File.WriteAllText(sysPath, systemYaml);
            File.WriteAllText(userPath, userYaml);
            File.WriteAllText(machinesPath, machinesYaml);

            return Bootstrap.Start(new[]
            {
                "--config", $"{sysPath},{userPath},{machinesPath}",
                "--nlog", nlogPath
            }).GetAwaiter().GetResult();
        }
        finally
        {
            LogManager.Configuration = previousLogConfig;
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void RoundTrips_all_four_machines_from_windows_examples()
    {
        var (sys, user, machines) = ReadExampleConfigs();
        var defaults = SystemTemplates.LoadFromSystemYaml(sys);

        var original = ConfigYamlSerializer.Load(sys, user, machines);
        Assert.Equal(4, original.Machines.Count);

        var serialized = ConfigYamlSerializer.SerializeMachines(original, defaults);
        var reloaded = ConfigYamlSerializer.Load(sys, user, serialized);

        Assert.Equal(original.Machines.Count, reloaded.Machines.Count);

        for (var i = 0; i < original.Machines.Count; i++)
        {
            var a = original.Machines[i];
            var b = reloaded.Machines[i];

            Assert.Equal(a.Id, b.Id);
            Assert.Equal(a.Enabled, b.Enabled);
            Assert.Equal(a.Type, b.Type);
            Assert.Equal(a.StrategyType, b.StrategyType);
            Assert.Equal(a.HandlerType, b.HandlerType);

            Assert.Equal(a.Endpoint.Ip, b.Endpoint.Ip);
            Assert.Equal(a.Endpoint.Port, b.Endpoint.Port);
            Assert.Equal(a.Endpoint.TimeoutSeconds, b.Endpoint.TimeoutSeconds);
            Assert.Equal(a.Endpoint.SweepMs, b.Endpoint.SweepMs);

            Assert.Equal(a.Strategy.StayConnected, b.Strategy.StayConnected);
            Assert.Equal(a.Strategy.Collectors, b.Strategy.Collectors);
            Assert.Equal(a.Strategy.Exclusions.Count, b.Strategy.Exclusions.Count);

            Assert.Equal(a.Handler.Iso8601, b.Handler.Iso8601);
            Assert.Equal(a.Handler.ChangeOnly, b.Handler.ChangeOnly);
            Assert.Equal(a.Handler.SkipInternal, b.Handler.SkipInternal);

            Assert.Equal(a.Alarms.Stateful, b.Alarms.Stateful);
            Assert.Equal(a.Messages.Stateful, b.Messages.Stateful);
            Assert.Equal(a.ProductionData.Unsupported, b.ProductionData.Unsupported);
            Assert.Equal(a.GCodeData.BlockCounter, b.GCodeData.BlockCounter);
            Assert.Equal(a.GCodeData.BufferLength, b.GCodeData.BufferLength);

            Assert.Equal(a.ExternalSubprogram.Files, b.ExternalSubprogram.Files);
            Assert.Equal(a.ExternalSubprogram.LineCount, b.ExternalSubprogram.LineCount);
            Assert.Equal(a.ExternalSubprogram.ShowLines, b.ExternalSubprogram.ShowLines);
            Assert.Equal(a.ExternalSubprogram.KeepLines, b.ExternalSubprogram.KeepLines);
            Assert.Equal(a.ExternalSubprogram.KeepProperties, b.ExternalSubprogram.KeepProperties);
            Assert.Equal(a.ExternalSubprogram.PropertyMap, b.ExternalSubprogram.PropertyMap);

            Assert.Equal(a.MacroMap.Count, b.MacroMap.Count);
            for (var j = 0; j < a.MacroMap.Count; j++)
            {
                Assert.Equal(a.MacroMap[j].Id, b.MacroMap[j].Id);
                Assert.Equal(a.MacroMap[j].Paths, b.MacroMap[j].Paths);
                Assert.Equal(a.MacroMap[j].Address, b.MacroMap[j].Address);
            }

            Assert.Equal(a.PmcMap.Count, b.PmcMap.Count);
            for (var j = 0; j < a.PmcMap.Count; j++)
            {
                Assert.Equal(a.PmcMap[j].Id, b.PmcMap[j].Id);
                Assert.Equal(a.PmcMap[j].Address, b.PmcMap[j].Address);
                Assert.Equal(a.PmcMap[j].Type, b.PmcMap[j].Type);
            }

            Assert.Equal(a.Transport.Kind, b.Transport.Kind);
            switch (a.Transport)
            {
                case MqttTransportConfig ma when b.Transport is MqttTransportConfig mb:
                    Assert.Equal(ma.PublishModel, mb.PublishModel);
                    Assert.Equal(ma.Topic, mb.Topic);
                    Assert.Equal(ma.NetType, mb.NetType);
                    Assert.Equal(ma.Ip, mb.Ip);
                    Assert.Equal(ma.Port, mb.Port);
                    Assert.Equal(ma.Anonymous, mb.Anonymous);
                    Assert.Equal(ma.User, mb.User);
                    Assert.Equal(ma.Password, mb.Password);
                    break;
                case ShdrTransportConfig sa when b.Transport is ShdrTransportConfig sb:
                    Assert.Equal(sa.DeviceKey, sb.DeviceKey);
                    Assert.Equal(sa.DeviceName, sb.DeviceName);
                    Assert.Equal(sa.Port, sb.Port);
                    Assert.Equal(sa.HeartbeatMs, sb.HeartbeatMs);
                    Assert.Equal(sa.FilterDuplicates, sb.FilterDuplicates);
                    Assert.Equal(sa.GeneratorEnabled, sb.GeneratorEnabled);
                    Assert.Equal(sa.GeneratorOutput, sb.GeneratorOutput);
                    Assert.Equal(sa.Transformers, sb.Transformers);
                    Assert.Equal(sa.GeneratorTemplates, sb.GeneratorTemplates);
                    Assert.NotEmpty(sb.Transformers);
                    Assert.NotEmpty(sb.GeneratorTemplates);
                    break;
                case SparkplugBTransportConfig pa when b.Transport is SparkplugBTransportConfig pb:
                    Assert.Equal(pa.ScadaId, pb.ScadaId);
                    Assert.Equal(pa.GroupId, pb.GroupId);
                    Assert.Equal(pa.NodeId, pb.NodeId);
                    Assert.Equal(pa.DeviceId, pb.DeviceId);
                    Assert.Equal(pa.NetType, pb.NetType);
                    Assert.Equal(pa.Ip, pb.Ip);
                    Assert.Equal(pa.Port, pb.Port);
                    Assert.Equal(pa.Anonymous, pb.Anonymous);
                    Assert.Equal(pa.User, pb.User);
                    Assert.Equal(pa.Password, pb.Password);
                    Assert.Equal(pa.ReconnectSeconds, pb.ReconnectSeconds);
                    break;
                case InfluxLpTransportConfig ia when b.Transport is InfluxLpTransportConfig ib:
                    Assert.Equal(ia.Host, ib.Host);
                    Assert.Equal(ia.Token, ib.Token);
                    Assert.Equal(ia.Org, ib.Org);
                    Assert.Equal(ia.Bucket, ib.Bucket);
                    Assert.Equal(ia.Transformers, ib.Transformers);
                    Assert.NotEmpty(ib.Transformers);
                    break;
                case NullTransportConfig when b.Transport is NullTransportConfig:
                    break;
                default:
                    Assert.Fail($"Unexpected transport pair: {a.Transport.GetType().Name} vs {b.Transport.GetType().Name}");
                    break;
            }
        }

        // Verify Macro single, multi, and empty path cases specifically.
        var mqttMachine = reloaded.Machines[0];
        Assert.Equal("f_sim_mqtt_long", mqttMachine.Id);
        Assert.Equal(["1"], mqttMachine.MacroMap.Single(x => x.Id == "test").Paths);
        Assert.Equal(["1", "2"], mqttMachine.MacroMap.Single(x => x.Id == "faceoff_length").Paths);
        Assert.Empty(mqttMachine.MacroMap.Single(x => x.Id == "ejector_length").Paths);
    }

    [Fact]
    public void Serialized_output_uses_literal_bool_and_int_tags_with_zero_aliases_or_merge_keys()
    {
        var (sys, user, machines) = ReadExampleConfigs();
        var defaults = SystemTemplates.LoadFromSystemYaml(sys);
        var config = ConfigYamlSerializer.Load(sys, user, machines);

        var serialized = ConfigYamlSerializer.SerializeMachines(config, defaults);

        Assert.StartsWith("\n", serialized, StringComparison.Ordinal);
        Assert.EndsWith("\n", serialized, StringComparison.Ordinal);
        Assert.Contains("!!bool true", serialized, StringComparison.Ordinal);
        Assert.Contains("!!bool false", serialized, StringComparison.Ordinal);
        Assert.Contains("!!int 1000", serialized, StringComparison.Ordinal);
        Assert.Contains("!!int 8193", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("!<tag:yaml.org,2002:", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("<<:", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("*default-", serialized, StringComparison.Ordinal);

        // Ensure YAML parser observes zero Alias events and zero Anchors in machinesYaml.
        var parser = new Parser(new StringReader(serialized));
        while (parser.MoveNext())
        {
            Assert.IsNotType<AnchorAlias>(parser.Current);
            if (parser.Current is NodeEvent node)
                Assert.True(node.Anchor.IsEmpty, $"Unexpected YAML anchor '{node.Anchor}' emitted.");
        }
    }

    [Fact]
    public void Concatenated_files_load_directly_through_bootstrap_start()
    {
        var (sys, user, machines) = ReadExampleConfigs();
        var defaults = SystemTemplates.LoadFromSystemYaml(sys);
        var config = ConfigYamlSerializer.Load(sys, user, machines);
        var serialized = ConfigYamlSerializer.SerializeMachines(config, defaults);

        // Strip trailing newline from sys/user to prove SerializeMachines supplies leading \n itself.
        var raw = LoadThroughBootstrap(sys.TrimEnd('\r', '\n'), user.TrimEnd('\r', '\n'), serialized);

        var machinesObj = (IList)((IDictionary<object, object>)raw)["machines"];
        Assert.Equal(4, machinesObj.Count);

        var first = (IDictionary<object, object>)machinesObj[0]!;
        Assert.Equal("f_sim_mqtt_long", first["id"]);
        Assert.IsType<bool>(first["enabled"]);
        Assert.True((bool)first["enabled"]);

        var machineSection = (IDictionary<object, object>)first["l99.driver.fanuc.FanucMachine, fanuc"];
        Assert.IsType<int>(machineSection["sweep_ms"]);
        Assert.Equal(1000, (int)machineSection["sweep_ms"]);

        var shdrMachine = (IDictionary<object, object>)machinesObj[1]!;
        var shdrSection = (IDictionary<object, object>)shdrMachine["l99.driver.fanuc.transports.SHDR, fanuc"];
        var shdrTransformers = (IDictionary<object, object>)shdrSection["transformers"];
        var shdrGenerator = (IDictionary<object, object>)shdrSection["generator"];
        Assert.True(shdrTransformers.Count > 0);
        Assert.IsType<bool>(shdrGenerator["enabled"]);
        Assert.Contains("root", shdrGenerator.Keys.Cast<object>());
        Assert.Contains("controller", shdrGenerator.Keys.Cast<object>());
        Assert.Contains("axis", shdrGenerator.Keys.Cast<object>());

        var influxMachine = (IDictionary<object, object>)machinesObj[3]!;
        var influxSection = (IDictionary<object, object>)influxMachine["l99.driver.fanuc.transports.InfluxLP, fanuc"];
        var influxTransformers = (IDictionary<object, object>)influxSection["transformers"];
        Assert.True(influxTransformers.Count > 0);

        // Verify Macro path values remain string / list<string> (not int) so Macro.cs does not skip them.
        var macroSection = (IDictionary<object, object>)first["l99.driver.fanuc.collectors.Macro, fanuc"];
        var macroMap = (IList)macroSection["map"];
        var singleMacro = (IDictionary<object, object>)macroMap[0]!;
        Assert.IsType<string>(singleMacro["path"]);
        Assert.Equal("1", singleMacro["path"]);
        Assert.IsType<int>(singleMacro["address"]);
        Assert.Equal(100, (int)singleMacro["address"]);
    }

    [Fact]
    public void Empty_app_config_emits_empty_machines_list_and_passes_bootstrap()
    {
        var (sys, user, _) = ReadExampleConfigs();
        var defaults = SystemTemplates.LoadFromSystemYaml(sys);

        var serialized = ConfigYamlSerializer.SerializeMachines(new AppConfig(), defaults);
        Assert.Equal("\nmachines: []\n", serialized);

        var raw = LoadThroughBootstrap(sys.TrimEnd('\r', '\n'), user.TrimEnd('\r', '\n'), serialized);
        var machinesObj = (IList)((IDictionary<object, object>)raw)["machines"];
        Assert.Empty(machinesObj);
    }

    [Fact]
    public void SerializeMachines_expands_empty_shdr_and_influx_templates_from_defaults()
    {
        var (sys, user, _) = ReadExampleConfigs();
        var defaults = SystemTemplates.LoadFromSystemYaml(sys);

        var cfg = new AppConfig
        {
            Machines =
            [
                new MachineConfig
                {
                    Id = "shdr-1",
                    Endpoint = new() { Ip = "127.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
                    Strategy = new()
                    {
                        StayConnected = true,
                        Collectors = ["l99.driver.fanuc.collectors.MachineInfo, fanuc"],
                        Exclusions =
                        [
                            new PathExclusion { Path = 1, Items = [] },
                            new PathExclusion { Path = 2, Items = ["X", "S"] },
                            new PathExclusion { Path = 3, Items = ["%"] }
                        ]
                    },
                    Transport = new ShdrTransportConfig { DeviceName = "shdr-1", Port = 7878, HeartbeatMs = 10000 }
                },
                new MachineConfig
                {
                    Id = "influx-1",
                    Endpoint = new() { Ip = "127.0.0.1", Port = 8194, TimeoutSeconds = 3, SweepMs = 1000 },
                    Strategy = new() { StayConnected = false, Collectors = ["l99.driver.fanuc.collectors.MachineInfo, fanuc"] },
                    Transport = new InfluxLpTransportConfig
                    {
                        Host = "http://localhost:8086",
                        Token = "my-secret-token",
                        Org = "fanuc",
                        Bucket = "fanuc"
                    }
                }
            ]
        };

        var serialized = ConfigYamlSerializer.SerializeMachines(cfg, defaults);
        Assert.DoesNotContain("<<:", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("*default-", serialized, StringComparison.Ordinal);

        var reloaded = ConfigYamlSerializer.Load(sys, user, serialized);
        var shdr = Assert.IsType<ShdrTransportConfig>(reloaded.Machines[0].Transport);
        Assert.Equal(defaults.ShdrTransformers, shdr.Transformers);
        Assert.Equal(defaults.ShdrGenerator, shdr.GeneratorTemplates);
        Assert.Equal(3, reloaded.Machines[0].Strategy.Exclusions.Count);
        Assert.Empty(reloaded.Machines[0].Strategy.Exclusions[0].Items);
        Assert.Equal(["X", "S"], reloaded.Machines[0].Strategy.Exclusions[1].Items);
        Assert.Equal(["%"], reloaded.Machines[0].Strategy.Exclusions[2].Items);

        var influx = Assert.IsType<InfluxLpTransportConfig>(reloaded.Machines[1].Transport);
        Assert.Equal(defaults.InfluxTransformers, influx.Transformers);
    }

    [Fact]
    public void SecretRedactor_redacts_yaml_passwords_and_tokens()
    {
        var input = string.Join("\n",
        [
            "## password: password to use when anonymous is false",
            "user: admin",
            "password: superSecretPassword",
            "hash_password:",
            "  password: pass#word",
            "hash_password_comment:",
            "  password: pass#word # trailing comment",
            "comment_only:",
            "  password: # comment only",
            "mqtt_quoted:",
            "  password: \"quoted password #1\"",
            "  token: 'single-quoted-token'",
            "empty_auth:",
            "  password:",
            "  token: ~",
            "influx:",
            "  token: \"dewlnpy0CmcikwWmMBlqoxcoeuUWpdlDQi8yH7QyGU0tcfn0avMMcpPWYJ-ZUmLD8iHXNl27M3GBHGC4n4_EwA==\""
        ]);

        var redacted = SecretRedactor.RedactYaml(input);

        Assert.Contains("## password: password to use when anonymous is false", redacted, StringComparison.Ordinal);
        Assert.Contains("user: admin", redacted, StringComparison.Ordinal);
        Assert.Contains("password: \"***REDACTED***\"", redacted, StringComparison.Ordinal);
        Assert.Contains("  password: \"***REDACTED***\" # trailing comment", redacted, StringComparison.Ordinal);
        Assert.Contains("  password: # comment only", redacted, StringComparison.Ordinal);
        Assert.Contains("  token: \"***REDACTED***\"", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("superSecretPassword", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("pass#word", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("#word", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("quoted password #1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("single-quoted-token", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("dewlnpy0CmcikwWmMBlqoxcoeuUWpdlDQi8yH7QyGU0tcfn0avMMcpPWYJ-ZUmLD8iHXNl27M3GBHGC4n4_EwA==", redacted, StringComparison.Ordinal);
        Assert.Contains("  password:\n", redacted, StringComparison.Ordinal);
        Assert.Contains("  token: ~", redacted, StringComparison.Ordinal);

        // Verify redacted YAML remains valid and parseable by YamlDotNet.
        var parsed = new YamlDotNet.Serialization.DeserializerBuilder().Build()
            .Deserialize<Dictionary<object, object>>(redacted);
        Assert.Equal("admin", parsed["user"]);
        Assert.Equal(SecretRedactor.Mask, parsed["password"]);
        Assert.Equal(SecretRedactor.Mask, ((IDictionary<object, object>)parsed["hash_password"])["password"]);
        Assert.Equal(SecretRedactor.Mask, ((IDictionary<object, object>)parsed["hash_password_comment"])["password"]);
        Assert.Null(((IDictionary<object, object>)parsed["comment_only"])["password"]);
        Assert.Equal(SecretRedactor.Mask, ((IDictionary<object, object>)parsed["mqtt_quoted"])["password"]);
        Assert.Equal(SecretRedactor.Mask, ((IDictionary<object, object>)parsed["mqtt_quoted"])["token"]);
        Assert.Equal(SecretRedactor.Mask, ((IDictionary<object, object>)parsed["influx"])["token"]);

        // Verify CRLF line endings are preserved.
        var crlfInput = "user: admin\r\npassword: pass#word\r\ntoken: 'secret'\r\n";
        var crlfRedacted = SecretRedactor.RedactYaml(crlfInput);
        Assert.Equal("user: admin\r\npassword: \"***REDACTED***\"\r\ntoken: \"***REDACTED***\"\r\n", crlfRedacted);
    }

    [Fact]
    public void SecretRedactor_redacts_log_lines()
    {
        var line = "INFO connecting password=hunter2 token=\"abc def\" Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig {\"password\":\"jsonPw\",\"token\":\"jsonTok\"}";

        var redacted = SecretRedactor.RedactLogLine(line);

        Assert.DoesNotContain("hunter2", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("abc def", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonPw", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonTok", redacted, StringComparison.Ordinal);
        Assert.Equal(
            "INFO connecting password=***REDACTED*** token=\"***REDACTED***\" Authorization: Bearer ***REDACTED*** {\"password\":\"***REDACTED***\",\"token\":\"***REDACTED***\"}",
            redacted);
    }

    [Fact]
    public void DemoMachineFactory_creates_four_valid_null_transport_demo_machines()
    {
        var machines = DemoMachineFactory.CreateFourDemoMachines();

        Assert.Equal(4, machines.Count);
        Assert.Equal(["Mill-01", "Lathe-02", "VMC-03", "Grinder-04"], machines.Select(m => m.Id).ToArray());

        foreach (var machine in machines)
        {
            Assert.True(machine.Enabled);
            Assert.IsType<NullTransportConfig>(machine.Transport);
            Assert.NotEmpty(machine.Strategy.Collectors);
            Assert.NotEmpty(machine.MacroMap);
            Assert.NotEmpty(machine.PmcMap);
        }

        var issues = ConfigValidator.Validate(new AppConfig { Machines = machines });
        Assert.DoesNotContain(issues, i => i.Severity == ValidationSeverity.Error);
        Assert.DoesNotContain(issues, i => i.Severity == ValidationSeverity.Warning);

        // Ensure demo machines serialize cleanly and pass Bootstrap.Start.
        var (sys, user, _) = ReadExampleConfigs();
        var defaults = SystemTemplates.LoadFromSystemYaml(sys);
        var serialized = ConfigYamlSerializer.SerializeMachines(new AppConfig { Machines = machines }, defaults);
        var raw = LoadThroughBootstrap(sys.TrimEnd('\r', '\n'), user.TrimEnd('\r', '\n'), serialized);
        var rawMachines = (IList)((IDictionary<object, object>)raw)["machines"];
        Assert.Equal(4, rawMachines.Count);
    }
}
