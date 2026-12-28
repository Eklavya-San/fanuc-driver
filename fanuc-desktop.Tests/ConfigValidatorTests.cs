using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Validation;
using Xunit;

namespace FanucStudio.Tests;

public class ConfigValidatorTests
{
    private static MachineConfig ValidMachine(string id = "Mill-01") => new()
    {
        Id = id,
        Enabled = true,
        Endpoint = new() { Ip = "192.168.10.21", Port = 8193, TimeoutSeconds = 3, SweepMs = 1000 },
        Strategy = new() { StayConnected = true, Collectors = ["MachineInfo", "StateData", "ProductionData"] },
        Transport = new NullTransportConfig()
    };

    [Fact]
    public void Valid_machine_passes_without_errors()
    {
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [ValidMachine()] });
        Assert.DoesNotContain(issues, i => i.Severity == ValidationSeverity.Error);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(32767, true)]
    [InlineData(-1, false)]
    [InlineData(32768, false)]
    public void Macro_address_must_fit_signed_short(int address, bool shouldPass)
    {
        var m = ValidMachine();
        m.Strategy.Collectors.Add("Macro");
        m.MacroMap.Add(new MacroMapEntry { Id = "bar_len", Paths = ["1"], Address = address });
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m] });
        Assert.Equal(shouldPass, !issues.Any(i => i.Severity == ValidationSeverity.Error));
    }

    [Fact]
    public void Macro_empty_path_emits_warning()
    {
        var m = ValidMachine();
        m.Strategy.Collectors.Add("Macro");
        m.MacroMap.Add(new MacroMapEntry { Id = "ej", Paths = [], Address = 718 });
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m] });
        Assert.Contains(issues, i => i.Severity == ValidationSeverity.Warning && i.FieldPath.Contains("macro"));
    }

    [Theory]
    [InlineData("G0001.0", "bit", true)]
    [InlineData("F0010.7", "bit", true)]
    [InlineData("Y0002.3", "bit", true)]
    [InlineData("X0003.4", "bit", true)]
    [InlineData("A0004.5", "bit", true)]
    [InlineData("R0050.6", "bit", true)]
    [InlineData("T0001.1", "bit", true)]
    [InlineData("K0002.2", "bit", true)]
    [InlineData("C0003.3", "bit", true)]
    [InlineData("D0000.0", "bit", true)]
    [InlineData("M0005.0", "bit", true)]
    [InlineData("N0006.0", "bit", true)]
    [InlineData("E0007.0", "bit", true)]
    [InlineData("Z0008.7", "bit", true)]
    [InlineData("D0000.8", "bit", false)]
    [InlineData("D4068", "long", true)]
    [InlineData("R0050", "word", true)]
    [InlineData("Q0010", "word", false)]
    [InlineData("D4068.1", "word", false)]
    public void Pmc_address_validates_all_14_prefixes_and_bit_suffix(string address, string type, bool ok)
    {
        var m = ValidMachine();
        m.Strategy.Collectors.Add("Pmc");
        m.PmcMap.Add(new PmcMapEntry { Id = "tag1", Address = address, Type = type });
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m] });
        Assert.Equal(ok, !issues.Any(i => i.Severity == ValidationSeverity.Error));
    }

    [Fact]
    public void Duplicate_enabled_shdr_port_is_an_error()
    {
        var m1 = ValidMachine("M1");
        m1.Transport = new ShdrTransportConfig { DeviceName = "m1", Port = 7878, HeartbeatMs = 10000 };
        var m2 = ValidMachine("M2");
        m2.Transport = new ShdrTransportConfig { DeviceName = "m2", Port = 7878, HeartbeatMs = 10000 };
        var issues = ConfigValidator.Validate(new AppConfig { Machines = [m1, m2] });
        Assert.Contains(issues, i => i.Severity == ValidationSeverity.Error && i.Message.Contains("7878"));
    }
}
