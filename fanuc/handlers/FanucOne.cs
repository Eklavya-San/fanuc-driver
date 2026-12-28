using System.Globalization;
using l99.driver.@base;
using l99.driver.fanuc.ipc;

// ReSharper disable once CheckNamespace
namespace l99.driver.fanuc.handlers;

// ReSharper disable once UnusedType.Global
public class FanucOne : Handler
{

    //get the time when the machine starts running
    private DateTime _startTime = DateTime.UtcNow;
    
    public FanucOne(Machine machine) : base(machine)
    {
        if (!machine.Configuration.handler.ContainsKey("iso8601"))
            machine.Configuration.handler.Add("iso8601", false);
        
        if (!machine.Configuration.handler.ContainsKey("change_only"))
            machine.Configuration.handler.Add("change_only", true);

        if (!machine.Configuration.handler.ContainsKey("skip_internal"))
            machine.Configuration.handler.Add("skip_internal", true);
    }

    protected override async Task<dynamic?> OnDataArrivalAsync(Veneers veneers, Veneer veneer, dynamic? beforeArrival)
    {
        var lastArrived = (object?)veneer.LastArrivedValue;
        if (TelemetryTap.IsEnabled && lastArrived != null)
        {
            var (path, sliceKey) = ExtractMarker(veneer.Marker);
            TelemetryTap.PublishData(
                veneers.Machine.Id,
                veneer.Name,
                path,
                sliceKey,
                veneer.ArrivalDelta.TotalMilliseconds,
                lastArrived);
        }

        if (veneer.GetType().Name == "FocasPerf")
        {
            // always allow perf
        }
        else if (Machine.Configuration.handler["change_only"] == true)
        {
            // change only
            return null;
        }
        else
        {
            if (Machine.Configuration.handler["skip_internal"] == true && veneer.IsInternal)
                // all data, but skip internals
                return null;
        }

        dynamic ts = Machine.Configuration.handler["iso8601"] == true ? DateTime.UtcNow.ToString("o") : new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds();
        
        dynamic payload = new
        {
            observation = new
            {
                time = ts,
                machine = veneers.Machine.Id,
                name = veneer.Name,
                marker = veneer.Marker ?? new dynamic[]{}
            },
            state = new
            {
                time = veneer.ArrivalDelta.TotalMilliseconds,
                data = veneer.LastArrivedValue
            }
        };

        return payload;
    }

    protected override async Task AfterDataArrivalAsync(Veneers veneers, Veneer veneer, dynamic? onArrival)
    {
        if (onArrival == null)
            return;

        await veneers.Machine.Transport.SendAsync("DATA_ARRIVE", veneer, onArrival);
    }

    protected override async Task<dynamic?> OnDataChangeAsync(Veneers veneers, Veneer veneer, dynamic? beforeChange)
    {
        if (Machine.Configuration.handler["change_only"] == false)
            return null;

        if (Machine.Configuration.handler["skip_internal"] == true && veneer.IsInternal)
            return null;

        dynamic ts = Machine.Configuration.handler["iso8601"] == true ? DateTime.UtcNow.ToString("o") : new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds();
        
        dynamic payload = new
        {
            observation = new
            {
                time = ts,
                machine = veneers.Machine.Id,
                name = veneer.Name,
                marker = veneer.Marker ?? new dynamic[]{}
            },
            state = new
            {
                time = veneer.ChangeDelta.TotalMilliseconds,
                data = veneer.LastChangedValue
            }
        };

        return payload;
    }

    protected override async Task AfterDataChangeAsync(Veneers veneers, Veneer veneer, dynamic? onChange)
    {
        if (onChange == null)
            return;

        await veneers.Machine.Transport.SendAsync("DATA_ARRIVE", veneer, onChange);
    }

    protected override async Task<dynamic?> OnStrategySweepCompleteAsync(Machine machine, dynamic? beforeSweepComplete)
    {
        dynamic ts = Machine.Configuration.handler["iso8601"] == true ? DateTime.UtcNow.ToString("o") : new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds();
        
        dynamic payload = new
        {
            observation = new
            {
                time = ts,
                machine = machine.Id,
                name = "sweep"
            },
            state = new
            {
                data = new
                {
                    online = machine.StrategySuccess,
                    healthy = machine.StrategyHealthy,
                    uptime_ms = (DateTime.UtcNow - _startTime).TotalMilliseconds
                }
            }
        };

        return payload;
    }

    protected override async Task AfterSweepCompleteAsync(Machine machine, dynamic? onSweepComplete)
    {
        if (TelemetryTap.IsEnabled)
        {
            TelemetryTap.PublishSweep(
                machine.Id,
                machine.StrategySuccess,
                machine.StrategyHealthy,
                (DateTime.UtcNow - _startTime).TotalMilliseconds);
        }

        await machine.Transport.SendAsync("SWEEP_END", null, onSweepComplete);
    }

    private static (int? Path, string? SliceKey) ExtractMarker(IEnumerable<dynamic>? marker)
    {
        if (marker == null)
            return (null, null);

        int? path = null;
        string? sliceKey = null;

        foreach (var item in marker)
        {
            if (item == null)
                continue;

            var type = ((object)item).GetType();
            var markerType = type.GetProperty("type")?.GetValue(item) as string;

            if (string.Equals(markerType, "path", StringComparison.Ordinal))
            {
                var number = type.GetProperty("number")?.GetValue(item);
                if (number != null)
                    path = Convert.ToInt32(number, CultureInfo.InvariantCulture);
            }
            else if (string.Equals(markerType, "axis", StringComparison.Ordinal) ||
                     string.Equals(markerType, "spindle", StringComparison.Ordinal))
            {
                var name = type.GetProperty("name")?.GetValue(item)?.ToString();
                if (!string.IsNullOrEmpty(name))
                    sliceKey = name;
            }
        }

        return (path, sliceKey);
    }
}