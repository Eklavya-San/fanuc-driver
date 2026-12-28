using System.IO.Compression;
using System.Text;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Yaml;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;
using YamlDotNet.Core;

namespace FanucStudio.Desktop.Services;

public sealed class StudioSettings
{
    public DriverArchitecture DriverArch { get; set; } = DriverArchitecture.Auto;
    public bool SimulateMode { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public string Theme { get; set; } = "System";
    public string? LastSelectedMachineId { get; set; }
}

public sealed record ConfigLoadResult(
    bool Success,
    AppConfig? Config,
    bool IsCorrupt,
    string? ErrorMessage,
    long? ErrorLine,
    long? ErrorColumn);

public sealed class ConfigRepository
{
    public const int MaxBackups = 10;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerSettings SettingsJsonOptions = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        Converters = { new StringEnumConverter() },
        Formatting = Formatting.Indented
    };

    private readonly string? _defaultsDir;

    public string ConfigDir { get; }
    public string BackupsDir { get; }
    public string LogsDir { get; }
    public string SystemConfigPath { get; }
    public string UserConfigPath { get; }
    public string MachinesConfigPath { get; }
    public string NLogConfigPath { get; }
    public string SettingsPath { get; }

    public ConfigRepository(string? configDir = null, string? defaultsDir = null)
    {
        ConfigDir = string.IsNullOrWhiteSpace(configDir)
            ? GetDefaultConfigDirectory()
            : Path.GetFullPath(configDir);

        _defaultsDir = defaultsDir ?? Path.Combine(AppContext.BaseDirectory, "defaults");
        BackupsDir = Path.Combine(ConfigDir, "backups");
        LogsDir = Path.Combine(ConfigDir, "logs");
        SystemConfigPath = Path.Combine(ConfigDir, "config.system.yml");
        UserConfigPath = Path.Combine(ConfigDir, "config.user.yml");
        MachinesConfigPath = Path.Combine(ConfigDir, "config.machines.yml");
        NLogConfigPath = Path.Combine(ConfigDir, "nlog.config");
        SettingsPath = Path.Combine(ConfigDir, "studio-settings.json");
    }

    public static string GetDefaultConfigDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "FanucDriverStudio");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
            return Path.Combine(xdg, "fanuc-driver-studio");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "fanuc-driver-studio");
    }

    public void EnsureInitialized()
    {
        EnsureSecureDirectory(ConfigDir);
        EnsureSecureDirectory(BackupsDir);
        EnsureSecureDirectory(LogsDir);

        CopyDefaultIfMissing("config.system.yml", SystemConfigPath, "system: {}\n");
        CopyDefaultIfMissing("config.user.yml", UserConfigPath, "user: {}\n");
        CopyDefaultIfMissing("nlog.config", NLogConfigPath, DefaultNLogConfig);

        if (!File.Exists(MachinesConfigPath))
            WriteSecureFile(MachinesConfigPath, "\nmachines: []\n");
    }

    public SystemTemplates LoadSystemTemplates()
    {
        var systemYaml = File.Exists(SystemConfigPath) ? File.ReadAllText(SystemConfigPath, Utf8NoBom) : string.Empty;
        return SystemTemplates.LoadFromSystemYaml(systemYaml);
    }

    public ConfigLoadResult TryLoadMachines()
    {
        var systemYaml = File.Exists(SystemConfigPath) ? File.ReadAllText(SystemConfigPath, Utf8NoBom) : string.Empty;
        var userYaml = File.Exists(UserConfigPath) ? File.ReadAllText(UserConfigPath, Utf8NoBom) : string.Empty;
        var machinesYaml = File.Exists(MachinesConfigPath) ? File.ReadAllText(MachinesConfigPath, Utf8NoBom) : "machines: []\n";

        try
        {
            var config = ConfigYamlSerializer.Load(systemYaml, userYaml, machinesYaml);
            return new ConfigLoadResult(true, config, false, null, null, null);
        }
        catch (YamlException ex)
        {
            var (line, column) = ResolveMachinesYamlErrorLocation(systemYaml, userYaml, machinesYaml, ex);
            var message = ex.InnerException?.Message ?? ex.Message;
            return new ConfigLoadResult(false, null, true, message, line, column);
        }
        catch (Exception ex)
        {
            return new ConfigLoadResult(false, null, false, ex.Message, null, null);
        }
    }

    public void SaveMachines(AppConfig config, SystemTemplates? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var templates = defaults ?? LoadSystemTemplates();
        var serialized = ConfigYamlSerializer.SerializeMachines(config, templates);

        EnsureSecureDirectory(ConfigDir);
        EnsureSecureDirectory(BackupsDir);

        if (File.Exists(MachinesConfigPath))
        {
            CreateBackupFromLive();
            PruneBackups();
        }

        WriteAtomicSecureFile(MachinesConfigPath, serialized);
    }

    public IReadOnlyList<string> ListBackups()
    {
        if (!Directory.Exists(BackupsDir))
            return [];

        return Directory.EnumerateFiles(BackupsDir, "config.machines.*.yml.bak")
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
    }

    public void RestoreBackup(string backupPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);

        var fullBackupPath = Path.GetFullPath(backupPath);
        var fullBackupsDir = Path.GetFullPath(BackupsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullBackupPath.StartsWith(fullBackupsDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Backup path must reside within the repository backups directory.");

        if (!File.Exists(fullBackupPath))
            throw new FileNotFoundException("Backup file not found.", fullBackupPath);

        EnsureSecureDirectory(ConfigDir);
        EnsureSecureDirectory(BackupsDir);

        if (File.Exists(MachinesConfigPath))
        {
            CreateBackupFromLive();
            PruneBackups();
        }

        var tmpPath = MachinesConfigPath + ".tmp";
        CopyFileSecure(fullBackupPath, tmpPath);
        File.Move(tmpPath, MachinesConfigPath, overwrite: true);
    }

    public void ResetMachinesToDefault()
    {
        EnsureSecureDirectory(ConfigDir);
        EnsureSecureDirectory(BackupsDir);

        if (File.Exists(MachinesConfigPath))
        {
            CreateBackupFromLive();
            PruneBackups();
        }

        WriteAtomicSecureFile(MachinesConfigPath, "\nmachines: []\n");
    }

    public StudioSettings LoadSettings()
    {
        if (!File.Exists(SettingsPath))
            return new StudioSettings();

        try
        {
            var json = File.ReadAllText(SettingsPath, Utf8NoBom);
            return JsonConvert.DeserializeObject<StudioSettings>(json, SettingsJsonOptions) ?? new StudioSettings();
        }
        catch (JsonException)
        {
            return new StudioSettings();
        }
    }

    public void SaveSettings(StudioSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        EnsureSecureDirectory(ConfigDir);
        var json = JsonConvert.SerializeObject(settings, SettingsJsonOptions) + "\n";
        WriteAtomicSecureFile(SettingsPath, json);
    }

    public void ExportRedactedDiagnosticsZip(string outputZipPath, IEnumerable<string>? consoleLines = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputZipPath);

        var parentDir = Path.GetDirectoryName(Path.GetFullPath(outputZipPath));
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        using var stream = CreateSecureWriteStream(outputZipPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);

        if (File.Exists(MachinesConfigPath))
        {
            var redacted = SecretRedactor.RedactYaml(File.ReadAllText(MachinesConfigPath, Utf8NoBom));
            WriteZipEntry(archive, "config.machines.redacted.yml", redacted);
        }

        if (File.Exists(SystemConfigPath))
        {
            var redacted = SecretRedactor.RedactYaml(File.ReadAllText(SystemConfigPath, Utf8NoBom));
            WriteZipEntry(archive, "config.system.redacted.yml", redacted);
        }

        if (File.Exists(UserConfigPath))
        {
            var redacted = SecretRedactor.RedactYaml(File.ReadAllText(UserConfigPath, Utf8NoBom));
            WriteZipEntry(archive, "config.user.redacted.yml", redacted);
        }

        if (File.Exists(SettingsPath))
        {
            var redacted = RedactMultilineLog(File.ReadAllText(SettingsPath, Utf8NoBom));
            WriteZipEntry(archive, "studio-settings.json", redacted);
        }

        if (consoleLines is not null)
        {
            var sb = new StringBuilder();
            foreach (var line in consoleLines)
            {
                sb.AppendLine(SecretRedactor.RedactLogLine(line ?? string.Empty));
            }
            WriteZipEntry(archive, "console.log", sb.ToString());
        }

        if (Directory.Exists(LogsDir))
        {
            foreach (var logFile in Directory.EnumerateFiles(LogsDir, "driver*.log").OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                var redacted = ReadAndRedactSharedLog(logFile);
                WriteZipEntry(archive, $"logs/{Path.GetFileName(logFile)}", redacted);
            }
        }
    }

    internal static void WriteSecureFile(string path, string content)
    {
        using var stream = CreateSecureWriteStream(path);
        var bytes = Utf8NoBom.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static void WriteAtomicSecureFile(string targetPath, string content)
    {
        var tmpPath = targetPath + ".tmp";
        WriteSecureFile(tmpPath, content);
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    private static void CopyFileSecure(string sourcePath, string destinationPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var dst = CreateSecureWriteStream(destinationPath);
        src.CopyTo(dst);
        dst.Flush(flushToDisk: true);
    }

    private static FileStream CreateSecureWriteStream(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };

        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        return new FileStream(path, options);
    }

    private static void EnsureSecureDirectory(string path)
    {
        if (Directory.Exists(path))
            return;

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(path, mode);
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    private void CopyDefaultIfMissing(string fileName, string targetPath, string fallbackContent)
    {
        if (File.Exists(targetPath))
            return;

        var defaultPath = _defaultsDir is null ? null : Path.Combine(_defaultsDir, fileName);
        if (defaultPath is not null && File.Exists(defaultPath))
        {
            CopyFileSecure(defaultPath, targetPath);
            return;
        }

        WriteSecureFile(targetPath, fallbackContent);
    }

    private void CreateBackupFromLive()
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var candidate = Path.Combine(BackupsDir, $"config.machines.{stamp}.yml.bak");
        var suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(BackupsDir, $"config.machines.{stamp}-{suffix:D2}.yml.bak");
            suffix++;
        }

        CopyFileSecure(MachinesConfigPath, candidate);
    }

    private void PruneBackups()
    {
        var ordered = Directory.EnumerateFiles(BackupsDir, "config.machines.*.yml.bak")
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        for (var i = MaxBackups; i < ordered.Count; i++)
        {
            File.Delete(ordered[i]);
        }
    }

    private static (long Line, long Column) ResolveMachinesYamlErrorLocation(
        string systemYaml,
        string userYaml,
        string machinesYaml,
        YamlException combinedException)
    {
        try
        {
            using var reader = new StringReader(machinesYaml);
            var parser = new Parser(reader);
            while (parser.MoveNext())
            {
            }
        }
        catch (YamlException localEx)
        {
            return (localEx.Start.Line, localEx.Start.Column);
        }

        var prefixLines = CountNewlines(systemYaml) + 1 + CountNewlines(userYaml) + 1;
        if (combinedException.Start.Line > prefixLines)
            return (combinedException.Start.Line - prefixLines, combinedException.Start.Column);

        return (combinedException.Start.Line, combinedException.Start.Column);
    }

    private static long CountNewlines(string text)
    {
        long count = 0;
        foreach (var ch in text)
        {
            if (ch == '\n')
                count++;
        }
        return count;
    }

    private static string ReadAndRedactSharedLog(string logFile)
    {
        using var fs = new FileStream(
            logFile,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true);

        var sb = new StringBuilder();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            sb.AppendLine(SecretRedactor.RedactLogLine(line));
        }

        return sb.ToString();
    }

    private static string RedactMultilineLog(string content)
    {
        var sb = new StringBuilder(content.Length);
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            sb.AppendLine(SecretRedactor.RedactLogLine(line));
        }
        return sb.ToString();
    }

    private static void WriteZipEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        var bytes = Utf8NoBom.GetBytes(content);
        entryStream.Write(bytes, 0, bytes.Length);
    }

    private const string DefaultNLogConfig = """
        <?xml version="1.0" encoding="utf-8" ?>
        <nlog xmlns="http://www.nlog-project.org/schemas/NLog.xsd"
              xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <targets>
            <target name="logfile" xsi:type="File" fileName="logs/driver.${shortdate}.log"
                    layout="${longdate}|${level:uppercase=true}|${logger}|${message} ${exception:format=tostring}" />
            <target name="console" xsi:type="Console"
                    layout="${longdate}|${level:uppercase=true}|${logger}|${message} ${exception:format=tostring}" />
          </targets>
          <rules>
            <logger name="*" minlevel="Info" writeTo="logfile,console" />
          </rules>
        </nlog>
        """;
}
