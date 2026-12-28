namespace FanucStudio.Contracts.Models;

public enum DriverArchitecture
{
    Auto,
    X86,
    X64
}

public sealed record MachineStatusDto(
    string MachineId,
    string Status,
    string? Stage,
    string? Error,
    long Sequence,
    long TimestampMs);

public sealed record HealthResponse(
    int Pid,
    string Version,
    string Arch,
    bool Simulate,
    long UptimeMs,
    IReadOnlyList<MachineStatusDto> Machines);

public sealed class IpcEnvelope
{
    public string Kind { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public long TimestampMs { get; set; }
    public long? Sequence { get; set; }
    public string? Status { get; set; }
    public string? Stage { get; set; }
    public string? Error { get; set; }
    public bool? Online { get; set; }
    public bool? Healthy { get; set; }
    public long? UptimeMs { get; set; }
    public string? Veneer { get; set; }
    public int? Path { get; set; }
    public string? SliceKey { get; set; }
    public double? DeltaMs { get; set; }
    public object? Data { get; set; }
}

public sealed record IpcTokenMessage(string Token);

public sealed record IpcReadyMessage(int Port);
