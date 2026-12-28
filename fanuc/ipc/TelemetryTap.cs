using System.Threading.Channels;
using FanucStudio.Contracts.Models;

// ReSharper disable once CheckNamespace
namespace l99.driver.fanuc.ipc;

public static class TelemetryTap
{
    private const int Capacity = 2048;

    private static readonly Channel<IpcEnvelope> Channel = System.Threading.Channels.Channel.CreateBounded<IpcEnvelope>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private static volatile bool _isEnabled;

    public static bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public static ChannelReader<IpcEnvelope> Reader => Channel.Reader;

    public static void PublishData(
        string machineId,
        string veneer,
        int? path,
        string? sliceKey,
        double deltaMs,
        object data)
    {
        if (!_isEnabled)
            return;

        Channel.Writer.TryWrite(new IpcEnvelope
        {
            Kind = "data",
            MachineId = machineId,
            Veneer = veneer,
            Path = path,
            SliceKey = sliceKey,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            DeltaMs = deltaMs,
            Data = data
        });
    }

    public static void PublishSweep(
        string machineId,
        bool online,
        bool healthy,
        double uptimeMs)
    {
        if (!_isEnabled)
            return;

        Channel.Writer.TryWrite(new IpcEnvelope
        {
            Kind = "sweep",
            MachineId = machineId,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Online = online,
            Healthy = healthy,
            UptimeMs = (long)uptimeMs
        });
    }
}
