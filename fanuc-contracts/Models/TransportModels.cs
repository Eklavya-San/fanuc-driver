namespace FanucStudio.Contracts.Models;

public enum TransportKind
{
    Null,
    Mqtt,
    SparkplugB,
    InfluxLp,
    Shdr
}

public abstract class TransportConfig
{
    public abstract TransportKind Kind { get; }
}

public sealed class NullTransportConfig : TransportConfig
{
    public override TransportKind Kind => TransportKind.Null;
}

public sealed class MqttTransportConfig : TransportConfig
{
    public override TransportKind Kind => TransportKind.Mqtt;
    public bool PublishModel { get; set; } = false;
    public string Topic { get; set; } = "fanuc/{{machine.Id}}/{{veneer.Name}}{{if veneer.SliceKey}}/{{veneer.SliceKey}}{{end}}";
    public string NetType { get; set; } = "tcp";
    public string Ip { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1883;
    public bool Anonymous { get; set; } = true;
    public string? User { get; set; }
    public string? Password { get; set; }
}

public sealed class SparkplugBTransportConfig : TransportConfig
{
    public override TransportKind Kind => TransportKind.SparkplugB;
    public string? ScadaId { get; set; }
    public string? GroupId { get; set; }
    public string? NodeId { get; set; }
    public string? DeviceId { get; set; }
    public string NetType { get; set; } = "tcp";
    public string Ip { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1883;
    public bool Anonymous { get; set; } = true;
    public string? User { get; set; }
    public string? Password { get; set; }
    public int ReconnectSeconds { get; set; } = 30;
}

public sealed class InfluxLpTransportConfig : TransportConfig
{
    public override TransportKind Kind => TransportKind.InfluxLp;
    public string Host { get; set; } = "http://localhost:8086";
    public string Token { get; set; } = string.Empty;
    public string Org { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public Dictionary<string, string> Transformers { get; set; } = [];
}

public sealed class ShdrTransportConfig : TransportConfig
{
    public override TransportKind Kind => TransportKind.Shdr;
    public string? DeviceKey { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public int Port { get; set; } = 7878;
    public int HeartbeatMs { get; set; } = 10000;
    public bool FilterDuplicates { get; set; } = true;
    public bool GeneratorEnabled { get; set; } = true;
    public string GeneratorOutput { get; set; } = "./user/mtc_device_{{device}}.xml";
    public Dictionary<string, string> Transformers { get; set; } = [];
    public Dictionary<string, string> GeneratorTemplates { get; set; } = [];
}
