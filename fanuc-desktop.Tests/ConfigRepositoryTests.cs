using System.IO.Compression;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Yaml;
using FanucStudio.Desktop.Services;
using Xunit;

namespace FanucStudio.Tests;

public sealed class ConfigRepositoryTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _configDir;
    private readonly string _defaultsDir;

    public ConfigRepositoryTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "fanuc-cfg-repo-test-" + Guid.NewGuid().ToString("N"));
        _configDir = Path.Combine(_rootDir, "config");
        _defaultsDir = Path.Combine(_rootDir, "defaults");
        Directory.CreateDirectory(_defaultsDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void EnsureInitialized_creates_empty_machines_yaml_and_secure_unix_modes()
    {
        File.WriteAllText(Path.Combine(_defaultsDir, "config.system.yml"), "system: {}\n");
        File.WriteAllText(Path.Combine(_defaultsDir, "config.user.yml"), "user: {}\n");
        File.WriteAllText(Path.Combine(_defaultsDir, "nlog.config"), "<nlog />\n");

        var repo = new ConfigRepository(_configDir, _defaultsDir);
        repo.EnsureInitialized();

        var machinesPath = Path.Combine(_configDir, "config.machines.yml");
        Assert.True(File.Exists(machinesPath));
        Assert.Equal("machines: []", File.ReadAllText(machinesPath).Trim());

        var loaded = repo.TryLoadMachines();
        Assert.True(loaded.Success);
        Assert.NotNull(loaded.Config);
        Assert.Empty(loaded.Config!.Machines);

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode expectedDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            const UnixFileMode expectedFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            Assert.Equal(expectedDir, File.GetUnixFileMode(_configDir));
            Assert.Equal(expectedDir, File.GetUnixFileMode(repo.BackupsDir));
            Assert.Equal(expectedFile, File.GetUnixFileMode(machinesPath));
        }
    }

    [Fact]
    public void SaveMachines_writes_live_tmp_and_backup_with_0600_mode_and_keeps_max_10_backups()
    {
        var repo = new ConfigRepository(_configDir, _defaultsDir);
        repo.EnsureInitialized();

        if (!OperatingSystem.IsWindows())
        {
            var probeTmp = Path.Combine(_configDir, "config.machines.yml.tmp");
            ConfigRepository.WriteSecureFile(probeTmp, "probe");
            const UnixFileMode expectedFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(expectedFile, File.GetUnixFileMode(probeTmp));

            // Make live file world-readable first; atomic save via 0600 .tmp must replace it with 0600.
            File.SetUnixFileMode(repo.MachinesConfigPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        for (var i = 1; i <= 12; i++)
        {
            var cfg = new AppConfig
            {
                Machines =
                [
                    new MachineConfig
                    {
                        Id = $"Mill-{i:D2}",
                        Enabled = true,
                        Endpoint = new FanucEndpointConfig { Ip = "127.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
                        Transport = new NullTransportConfig()
                    }
                ]
            };

            repo.SaveMachines(cfg);
        }

        var backups = repo.ListBackups();
        Assert.Equal(10, backups.Count);
        Assert.False(File.Exists(repo.MachinesConfigPath + ".tmp"));

        var reloaded = repo.TryLoadMachines();
        Assert.True(reloaded.Success);
        Assert.Single(reloaded.Config!.Machines);
        Assert.Equal("Mill-12", reloaded.Config.Machines[0].Id);

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode expectedFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(expectedFile, File.GetUnixFileMode(repo.MachinesConfigPath));
            foreach (var backup in backups)
            {
                Assert.Equal(expectedFile, File.GetUnixFileMode(backup));
            }
        }
    }

    [Fact]
    public void TryLoadMachines_reports_line_and_column_for_corrupt_yaml_without_overwriting_file()
    {
        File.WriteAllText(Path.Combine(_defaultsDir, "config.system.yml"), "system:\n  marker: 1\n  second: 2\n");
        File.WriteAllText(Path.Combine(_defaultsDir, "config.user.yml"), "user:\n  note: ok\n");

        var repo = new ConfigRepository(_configDir, _defaultsDir);
        repo.EnsureInitialized();

        const string corrupt = "machines:\n  - id: Broken\n    bad: ]invalid\n";
        File.WriteAllText(repo.MachinesConfigPath, corrupt);

        var result = repo.TryLoadMachines();

        Assert.False(result.Success);
        Assert.True(result.IsCorrupt);
        Assert.Null(result.Config);
        Assert.Equal(3, result.ErrorLine);
        Assert.True(result.ErrorColumn >= 1);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        Assert.Equal(corrupt, File.ReadAllText(repo.MachinesConfigPath));
    }

    [Fact]
    public void ExportRedactedDiagnosticsZip_excludes_raw_machines_yaml_and_backups_and_redacts_secrets()
    {
        var repo = new ConfigRepository(_configDir, _defaultsDir);
        repo.EnsureInitialized();

        const string mqttSecret = "super-secret-mqtt-pass-42";
        const string influxSecret = "influx-api-token-xyz-99";
        const string bearerSecret = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

        // First save creates a backup once the second save runs.
        repo.SaveMachines(new AppConfig
        {
            Machines =
            [
                new MachineConfig
                {
                    Id = "Old-01",
                    Enabled = true,
                    Endpoint = new FanucEndpointConfig { Ip = "10.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
                    Transport = new MqttTransportConfig { Ip = "10.0.0.5", Port = 1883, Anonymous = false, User = "u", Password = mqttSecret }
                }
            ]
        });

        repo.SaveMachines(new AppConfig
        {
            Machines =
            [
                new MachineConfig
                {
                    Id = "Live-01",
                    Enabled = true,
                    Endpoint = new FanucEndpointConfig { Ip = "10.0.0.2", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
                    Transport = new InfluxLpTransportConfig { Host = "http://10.0.0.6:8086", Org = "o", Bucket = "b", Token = influxSecret }
                }
            ]
        });

        var logsDir = Path.Combine(_configDir, "logs");
        Directory.CreateDirectory(logsDir);
        var activeLogPath = Path.Combine(logsDir, "driver.2026-12-28.log");
        File.WriteAllText(activeLogPath,
            $"INFO auth header Authorization: Bearer {bearerSecret}\nINFO password={mqttSecret}\n");
        File.WriteAllText(Path.Combine(logsDir, "driver-internal.log"),
            $"WARN token={influxSecret}\n");

        var zipPath = Path.Combine(_rootDir, "diag.zip");
        // Keep active log open for writing (simulating NLog holding the file open).
        using (new FileStream(activeLogPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            repo.ExportRedactedDiagnosticsZip(zipPath, [$"token=\"{influxSecret}\""]);
        }

        Assert.True(File.Exists(zipPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(zipPath));
        }

        using var archive = ZipFile.OpenRead(zipPath);
        var entryNames = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();

        Assert.DoesNotContain("config.machines.yml", entryNames, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(entryNames, n => n.StartsWith("backups/", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("config.machines.redacted.yml", entryNames);
        Assert.Contains("logs/driver.2026-12-28.log", entryNames);
        Assert.Contains("logs/driver-internal.log", entryNames);

        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.DoesNotContain(mqttSecret, text, StringComparison.Ordinal);
            Assert.DoesNotContain(influxSecret, text, StringComparison.Ordinal);
            Assert.DoesNotContain(bearerSecret, text, StringComparison.Ordinal);
        }

        using var redactedStream = archive.GetEntry("config.machines.redacted.yml")!.Open();
        using var redactedReader = new StreamReader(redactedStream);
        Assert.Contains(SecretRedactor.Mask, redactedReader.ReadToEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_round_trip_persists_with_defaults_and_0600_mode()
    {
        var repo = new ConfigRepository(_configDir, _defaultsDir);
        repo.EnsureInitialized();

        var initial = repo.LoadSettings();
        Assert.Equal(DriverArchitecture.Auto, initial.DriverArch);
        Assert.False(initial.SimulateMode);
        Assert.True(initial.MinimizeToTray);
        Assert.Equal("System", initial.Theme);

        var updated = new StudioSettings
        {
            DriverArch = DriverArchitecture.X86,
            SimulateMode = true,
            MinimizeToTray = false,
            Theme = "Dark",
            LastSelectedMachineId = "Mill-01"
        };

        repo.SaveSettings(updated);
        var loaded = repo.LoadSettings();

        Assert.Equal(DriverArchitecture.X86, loaded.DriverArch);
        Assert.True(loaded.SimulateMode);
        Assert.False(loaded.MinimizeToTray);
        Assert.Equal("Dark", loaded.Theme);
        Assert.Equal("Mill-01", loaded.LastSelectedMachineId);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(repo.SettingsPath));
        }
    }

    [Fact]
    public void RestoreBackup_replaces_live_config_atomically()
    {
        var repo = new ConfigRepository(_configDir, _defaultsDir);
        repo.EnsureInitialized();

        repo.SaveMachines(new AppConfig
        {
            Machines = [new MachineConfig { Id = "First-01", Enabled = true, Endpoint = new FanucEndpointConfig { Ip = "127.0.0.1", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 } }]
        });
        repo.SaveMachines(new AppConfig
        {
            Machines = [new MachineConfig { Id = "Second-02", Enabled = true, Endpoint = new FanucEndpointConfig { Ip = "127.0.0.1", Port = 8194, TimeoutSeconds = 3, SweepMs = 1000 } }]
        });

        var latestBackup = repo.ListBackups().First();
        repo.RestoreBackup(latestBackup);

        var restored = repo.TryLoadMachines();
        Assert.True(restored.Success);
        Assert.Equal("First-01", restored.Config!.Machines[0].Id);
    }
}
