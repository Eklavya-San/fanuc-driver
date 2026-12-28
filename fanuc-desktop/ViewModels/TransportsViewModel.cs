using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Yaml;
using FanucStudio.Desktop.Services;

namespace FanucStudio.Desktop.ViewModels;

public sealed partial class TransportsViewModel : ObservableObject
{
    public static IReadOnlyList<string> NetTypes { get; } = ["tcp", "ws"];

    private readonly ConnectionTester _tester;
    private readonly Func<SystemTemplates> _getTemplates;
    private readonly Action _onChanged;
    private MachineConfig? _machine;
    private bool _loading;

    [ObservableProperty] private string _machineIdText = "No machine selected";
    [ObservableProperty] private TransportKind _selectedKind = TransportKind.Null;
    [ObservableProperty] private bool _isNullSelected = true;
    [ObservableProperty] private bool _isMqttSelected;
    [ObservableProperty] private bool _isSparkplugSelected;
    [ObservableProperty] private bool _isInfluxSelected;
    [ObservableProperty] private bool _isShdrSelected;

    // MQTT
    [ObservableProperty] private string _mqttNetType = "tcp";
    [ObservableProperty] private string _mqttIp = "127.0.0.1";
    [ObservableProperty] private int _mqttPort = 1883;
    [ObservableProperty] private bool _mqttAnonymous = true;
    [ObservableProperty] private string _mqttUser = string.Empty;
    [ObservableProperty] private string _mqttPassword = string.Empty;
    [ObservableProperty] private bool _mqttPublishModel;
    [ObservableProperty] private string _mqttTopic = "fanuc/{{machine.Id}}/{{veneer.Name}}{{if veneer.SliceKey}}/{{veneer.SliceKey}}{{end}}";

    // SparkplugB
    [ObservableProperty] private string _spbScadaId = string.Empty;
    [ObservableProperty] private string _spbGroupId = string.Empty;
    [ObservableProperty] private string _spbNodeId = string.Empty;
    [ObservableProperty] private string _spbDeviceId = string.Empty;
    [ObservableProperty] private string _spbNetType = "tcp";
    [ObservableProperty] private string _spbIp = "127.0.0.1";
    [ObservableProperty] private int _spbPort = 1883;
    [ObservableProperty] private bool _spbAnonymous = true;
    [ObservableProperty] private string _spbUser = string.Empty;
    [ObservableProperty] private string _spbPassword = string.Empty;
    [ObservableProperty] private int _spbReconnectSeconds = 30;

    // InfluxLP
    [ObservableProperty] private string _influxHost = "http://localhost:8086";
    [ObservableProperty] private string _influxOrg = string.Empty;
    [ObservableProperty] private string _influxBucket = string.Empty;
    [ObservableProperty] private string _influxToken = string.Empty;

    // SHDR
    [ObservableProperty] private string _shdrDeviceKey = string.Empty;
    [ObservableProperty] private string _shdrDeviceName = string.Empty;
    [ObservableProperty] private int _shdrPort = 7878;
    [ObservableProperty] private int _shdrHeartbeatMs = 10000;
    [ObservableProperty] private bool _shdrFilterDuplicates = true;

    [ObservableProperty] private string _advancedTemplatesText = string.Empty;
    [ObservableProperty] private string _testResultText = string.Empty;
    [ObservableProperty] private bool _testResultSucceeded;
    [ObservableProperty] private bool _hasTestResult;
    [ObservableProperty] private bool _isTesting;

    public TransportsViewModel(ConnectionTester tester, Func<SystemTemplates> getTemplates, Action onChanged)
    {
        _tester = tester ?? throw new ArgumentNullException(nameof(tester));
        _getTemplates = getTemplates ?? throw new ArgumentNullException(nameof(getTemplates));
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
    }

    public void LoadMachine(MachineConfig machine)
    {
        _loading = true;
        try
        {
            _machine = machine ?? throw new ArgumentNullException(nameof(machine));
            MachineIdText = machine.Id;
            HasTestResult = false;
            ApplyTransportToFields(machine.Transport ?? new NullTransportConfig());
        }
        finally
        {
            _loading = false;
        }
    }

    [RelayCommand]
    public void SelectKind(TransportKind kind)
    {
        if (_machine is null)
            return;

        _loading = true;
        try
        {
            var templates = _getTemplates();
            TransportConfig created = kind switch
            {
                TransportKind.Mqtt => new MqttTransportConfig(),
                TransportKind.SparkplugB => new SparkplugBTransportConfig(),
                TransportKind.InfluxLp => new InfluxLpTransportConfig
                {
                    Transformers = new Dictionary<string, string>(templates.InfluxTransformers, StringComparer.Ordinal)
                },
                TransportKind.Shdr => new ShdrTransportConfig
                {
                    Transformers = new Dictionary<string, string>(templates.ShdrTransformers, StringComparer.Ordinal),
                    GeneratorTemplates = new Dictionary<string, string>(templates.ShdrGenerator, StringComparer.Ordinal)
                },
                _ => new NullTransportConfig()
            };

            _machine.Transport = created;
            ApplyTransportToFields(created);
        }
        finally
        {
            _loading = false;
        }

        _onChanged();
    }

    [RelayCommand]
    public async Task TestConnectionAsync()
    {
        if (_machine is null)
            return;

        IsTesting = true;
        try
        {
            var result = await _tester.TestTransportAsync(_machine.Transport);
            TestResultSucceeded = result.Success;
            TestResultText = $"{(result.Success ? "PASS" : "FAIL")} ({result.LatencyMs} ms): {result.Message}";
            HasTestResult = true;
        }
        finally
        {
            IsTesting = false;
        }
    }

    private void ApplyTransportToFields(TransportConfig transport)
    {
        SelectedKind = transport.Kind;
        IsNullSelected = transport.Kind == TransportKind.Null;
        IsMqttSelected = transport.Kind == TransportKind.Mqtt;
        IsSparkplugSelected = transport.Kind == TransportKind.SparkplugB;
        IsInfluxSelected = transport.Kind == TransportKind.InfluxLp;
        IsShdrSelected = transport.Kind == TransportKind.Shdr;

        switch (transport)
        {
            case MqttTransportConfig mqtt:
                MqttNetType = mqtt.NetType;
                MqttIp = mqtt.Ip;
                MqttPort = mqtt.Port;
                MqttAnonymous = mqtt.Anonymous;
                MqttUser = mqtt.User ?? string.Empty;
                MqttPassword = mqtt.Password ?? string.Empty;
                MqttPublishModel = mqtt.PublishModel;
                MqttTopic = mqtt.Topic;
                AdvancedTemplatesText = string.Empty;
                break;

            case SparkplugBTransportConfig spb:
                SpbScadaId = spb.ScadaId ?? string.Empty;
                SpbGroupId = spb.GroupId ?? string.Empty;
                SpbNodeId = spb.NodeId ?? string.Empty;
                SpbDeviceId = spb.DeviceId ?? string.Empty;
                SpbNetType = spb.NetType;
                SpbIp = spb.Ip;
                SpbPort = spb.Port;
                SpbAnonymous = spb.Anonymous;
                SpbUser = spb.User ?? string.Empty;
                SpbPassword = spb.Password ?? string.Empty;
                SpbReconnectSeconds = spb.ReconnectSeconds;
                AdvancedTemplatesText = string.Empty;
                break;

            case InfluxLpTransportConfig influx:
                InfluxHost = influx.Host;
                InfluxOrg = influx.Org;
                InfluxBucket = influx.Bucket;
                InfluxToken = influx.Token;
                AdvancedTemplatesText = FormatKeyValueMap("transformers", influx.Transformers);
                break;

            case ShdrTransportConfig shdr:
                ShdrDeviceKey = shdr.DeviceKey ?? string.Empty;
                ShdrDeviceName = shdr.DeviceName;
                ShdrPort = shdr.Port;
                ShdrHeartbeatMs = shdr.HeartbeatMs;
                ShdrFilterDuplicates = shdr.FilterDuplicates;
                AdvancedTemplatesText =
                    FormatKeyValueMap("transformers", shdr.Transformers) +
                    Environment.NewLine +
                    FormatKeyValueMap("generator", shdr.GeneratorTemplates);
                break;

            default:
                AdvancedTemplatesText = string.Empty;
                break;
        }
    }

    private void CommitToMachine()
    {
        if (_loading || _machine is null)
            return;

        switch (_machine.Transport)
        {
            case MqttTransportConfig mqtt:
                mqtt.NetType = MqttNetType;
                mqtt.Ip = MqttIp;
                mqtt.Port = MqttPort;
                mqtt.Anonymous = MqttAnonymous;
                mqtt.User = string.IsNullOrEmpty(MqttUser) ? null : MqttUser;
                mqtt.Password = string.IsNullOrEmpty(MqttPassword) ? null : MqttPassword;
                mqtt.PublishModel = MqttPublishModel;
                mqtt.Topic = MqttTopic;
                break;

            case SparkplugBTransportConfig spb:
                spb.ScadaId = string.IsNullOrEmpty(SpbScadaId) ? null : SpbScadaId;
                spb.GroupId = string.IsNullOrEmpty(SpbGroupId) ? null : SpbGroupId;
                spb.NodeId = string.IsNullOrEmpty(SpbNodeId) ? null : SpbNodeId;
                spb.DeviceId = string.IsNullOrEmpty(SpbDeviceId) ? null : SpbDeviceId;
                spb.NetType = SpbNetType;
                spb.Ip = SpbIp;
                spb.Port = SpbPort;
                spb.Anonymous = SpbAnonymous;
                spb.User = string.IsNullOrEmpty(SpbUser) ? null : SpbUser;
                spb.Password = string.IsNullOrEmpty(SpbPassword) ? null : SpbPassword;
                spb.ReconnectSeconds = SpbReconnectSeconds;
                break;

            case InfluxLpTransportConfig influx:
                influx.Host = InfluxHost;
                influx.Org = InfluxOrg;
                influx.Bucket = InfluxBucket;
                influx.Token = InfluxToken;
                ParseKeyValueSections(AdvancedTemplatesText, out var influxTrans, out _);
                if (influxTrans.Count > 0)
                    influx.Transformers = influxTrans;
                break;

            case ShdrTransportConfig shdr:
                shdr.DeviceKey = string.IsNullOrEmpty(ShdrDeviceKey) ? null : ShdrDeviceKey;
                shdr.DeviceName = ShdrDeviceName;
                shdr.Port = ShdrPort;
                shdr.HeartbeatMs = ShdrHeartbeatMs;
                shdr.FilterDuplicates = ShdrFilterDuplicates;
                ParseKeyValueSections(AdvancedTemplatesText, out var shdrTrans, out var shdrGen);
                if (shdrTrans.Count > 0)
                    shdr.Transformers = shdrTrans;
                if (shdrGen.Count > 0)
                    shdr.GeneratorTemplates = shdrGen;
                break;
        }

        _onChanged();
    }

    private static string FormatKeyValueMap(string section, Dictionary<string, string> map)
    {
        var lines = new List<string> { $"[{section}]" };
        foreach (var (k, v) in map.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            lines.Add($"{k}={v}");
        return string.Join(Environment.NewLine, lines);
    }

    private static void ParseKeyValueSections(
        string text,
        out Dictionary<string, string> transformers,
        out Dictionary<string, string> generator)
    {
        transformers = new Dictionary<string, string>(StringComparer.Ordinal);
        generator = new Dictionary<string, string>(StringComparer.Ordinal);
        var current = transformers;

        using var reader = new StringReader(text ?? string.Empty);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Equals("[transformers]", StringComparison.OrdinalIgnoreCase))
            {
                current = transformers;
                continue;
            }
            if (trimmed.Equals("[generator]", StringComparison.OrdinalIgnoreCase))
            {
                current = generator;
                continue;
            }

            var idx = line.IndexOf('=');
            if (idx <= 0)
                continue;

            var key = line[..idx].Trim();
            if (key.Length > 0)
                current[key] = line[(idx + 1)..];
        }
    }

    partial void OnMqttNetTypeChanged(string value) => CommitToMachine();
    partial void OnMqttIpChanged(string value) => CommitToMachine();
    partial void OnMqttPortChanged(int value) => CommitToMachine();
    partial void OnMqttAnonymousChanged(bool value) => CommitToMachine();
    partial void OnMqttUserChanged(string value) => CommitToMachine();
    partial void OnMqttPasswordChanged(string value) => CommitToMachine();
    partial void OnMqttPublishModelChanged(bool value) => CommitToMachine();
    partial void OnMqttTopicChanged(string value) => CommitToMachine();
    partial void OnSpbScadaIdChanged(string value) => CommitToMachine();
    partial void OnSpbGroupIdChanged(string value) => CommitToMachine();
    partial void OnSpbNodeIdChanged(string value) => CommitToMachine();
    partial void OnSpbDeviceIdChanged(string value) => CommitToMachine();
    partial void OnSpbNetTypeChanged(string value) => CommitToMachine();
    partial void OnSpbIpChanged(string value) => CommitToMachine();
    partial void OnSpbPortChanged(int value) => CommitToMachine();
    partial void OnSpbAnonymousChanged(bool value) => CommitToMachine();
    partial void OnSpbUserChanged(string value) => CommitToMachine();
    partial void OnSpbPasswordChanged(string value) => CommitToMachine();
    partial void OnSpbReconnectSecondsChanged(int value) => CommitToMachine();
    partial void OnInfluxHostChanged(string value) => CommitToMachine();
    partial void OnInfluxOrgChanged(string value) => CommitToMachine();
    partial void OnInfluxBucketChanged(string value) => CommitToMachine();
    partial void OnInfluxTokenChanged(string value) => CommitToMachine();
    partial void OnShdrDeviceKeyChanged(string value) => CommitToMachine();
    partial void OnShdrDeviceNameChanged(string value) => CommitToMachine();
    partial void OnShdrPortChanged(int value) => CommitToMachine();
    partial void OnShdrHeartbeatMsChanged(int value) => CommitToMachine();
    partial void OnShdrFilterDuplicatesChanged(bool value) => CommitToMachine();
    partial void OnAdvancedTemplatesTextChanged(string value) => CommitToMachine();
}
