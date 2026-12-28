using l99.driver.fanuc.strategies;
using System.Dynamic;

// ReSharper disable once CheckNamespace
namespace l99.driver.fanuc.collectors;


public readonly record struct PmcRange(
    short AdrType,
    short DataType,
    ushort StartNumber,
    ushort EndNumber,
    ushort Length,
    int IodbPmcType,
    int Bit);

public static class PmcValueHelper
{
    public static PmcRange? ParseRange(string address, string type)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length < 2)
            return null;

        var adrType = ResolveAddressType(address[0]);

        switch (type)
        {
            case "bit":
            {
                if (address.Length < 4 || address[^2] != '.')
                    return null;

                var bit = address[^1] - '0';
                if (bit is < 0 or > 7)
                    return null;

                if (!ushort.TryParse(address.AsSpan(1, address.Length - 3), out var start))
                    return null;

                return new PmcRange(adrType, 0, start, start, 9, 0, bit);
            }
            case "byte":
            {
                if (!ushort.TryParse(address.AsSpan(1), out var start))
                    return null;

                return new PmcRange(adrType, 0, start, start, 9, 0, -1);
            }
            case "word":
            {
                if (!ushort.TryParse(address.AsSpan(1), out var start))
                    return null;

                return new PmcRange(adrType, 1, start, (ushort)(start + 1), 10, 1, -1);
            }
            case "long": // is long 4 or 8 bytes?
            {
                if (!ushort.TryParse(address.AsSpan(1), out var start))
                    return null;

                return new PmcRange(adrType, 2, start, (ushort)(start + 3), 12, 2, -1);
            }
            case "float32":
            {
                if (!ushort.TryParse(address.AsSpan(1), out var start))
                    return null;

                return new PmcRange(adrType, 4, start, (ushort)(start + 3), 12, 2, -1);
            }
            case "float64":
            {
                if (!ushort.TryParse(address.AsSpan(1), out var start))
                    return null;

                return new PmcRange(adrType, 5, start, (ushort)(start + 7), 16, 2, -1);
            }
            default:
                return null;
        }
    }

    public static double CombineFloat64(int lowWord, int highWord)
    {
        var bits = ((long)(uint)highWord << 32) | (uint)lowWord;
        return BitConverter.Int64BitsToDouble(bits);
    }

    public static short ResolveAddressType(char adrLetter)
    {
        return adrLetter switch
        {
            'G' => 0,
            'F' => 1,
            'Y' => 2,
            'X' => 3,
            'A' => 4,
            'R' => 5,
            'T' => 6,
            'K' => 7,
            'C' => 8,
            'D' => 9,
            'M' => 10,
            'N' => 11,
            'E' => 11,
            'Z' => 12,
            _ => 0
        };
    }
}

public class Pmc : FanucMultiStrategyCollector
{
    public Pmc(FanucMultiStrategy strategy, object configuration) : base(strategy, configuration)
    {
        if (!Configuration.ContainsKey("map")) 
            Configuration.Add("map", new Dictionary<object, object>());
    }

    public override async Task InitRootAsync()
    {
        await Strategy.Apply(typeof(veneers.Pmc), "pmc");
    }

    public override async Task CollectRootAsync()
    {
        foreach (var pmcEntry in Configuration["map"])
        {
            if (!new[] { "id", "address", "type" }.All(key => pmcEntry.ContainsKey(key))) continue;

            var range = PmcValueHelper.ParseRange((string)pmcEntry["address"], (string)pmcEntry["type"]);
            if (range is null)
                continue;

            var r = range.Value;
            var nr = await Strategy.Platform.RdPmcRngAsync(r.AdrType, r.DataType, r.StartNumber, r.EndNumber, r.Length, r.IodbPmcType);
            dynamic value;

            switch (pmcEntry["type"])
            {
                case "bit":
                    value = (nr.response.pmc_rdpmcrng.buf.cdata[0] >> r.Bit) & 1;
                    break;
                case "byte":
                    value = nr.response.pmc_rdpmcrng.buf.cdata[0];
                    break;
                case "word":
                    value = nr.response.pmc_rdpmcrng.buf.idata[0];
                    break;
                case "long": 
                    value = nr.response.pmc_rdpmcrng.buf.ldata[0];
                    break;
                case "float32":
                    value = BitConverter.Int32BitsToSingle(nr.response.pmc_rdpmcrng.buf.ldata[0]);
                    break;
                case "float64":
                    value = PmcValueHelper.CombineFloat64(
                        (int)nr.response.pmc_rdpmcrng.buf.ldata[0],
                        (int)nr.response.pmc_rdpmcrng.buf.ldata[1]);
                    break;
                default:
                    // unsupported
                    continue;
            }

            nr.bag["id"] = pmcEntry["id"];
            nr.bag["address"] = pmcEntry["address"];
            nr.bag["type"] = pmcEntry["type"];
            nr.bag["value"] = value;
            
            await Strategy.SetNativeKeyed($"pmc_{pmcEntry["id"]}", nr);
        }

        await Strategy.Peel("pmc",
            Strategy.GetKeyedStartsWith("pmc_").ToArray(),
            new dynamic[]
            {
            });
    }
}
