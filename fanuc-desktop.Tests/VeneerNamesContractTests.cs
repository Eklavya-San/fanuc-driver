using System.Text.RegularExpressions;
using FanucStudio.Contracts.Models;
using Xunit;

namespace FanucStudio.Tests;

public class VeneerNamesContractTests
{
    [Theory]
    [InlineData("MachineInfo.cs", VeneerNames.Machine)]
    [InlineData("StateData.cs", VeneerNames.State)]
    [InlineData("ProductionData.cs", VeneerNames.Production)]
    [InlineData("ToolData.cs", VeneerNames.Tool)]
    [InlineData("Alarms.cs", VeneerNames.Alarms)]
    [InlineData("Messages.cs", VeneerNames.Messages)]
    [InlineData("GCodeData.cs", VeneerNames.GCode)]
    [InlineData("AxisData.cs", VeneerNames.Axis)]
    [InlineData("SpindleData.cs", VeneerNames.Spindle)]
    [InlineData("Macro.cs", VeneerNames.Macro)]
    [InlineData("Pmc.cs", VeneerNames.Pmc)]
    [InlineData("ProgramUpload.cs", VeneerNames.ProgramUpload)]
    public void Veneer_constant_matches_collector_strategy_apply_name(string file, string expected)
    {
        var path = Path.Combine(FindRepoRoot(), "fanuc", "collectors", file);
        var source = File.ReadAllText(path);
        var match = Regex.Match(source, @"Strategy\.Apply\([^,]+,\s*""([^""]+)""");
        Assert.True(match.Success, $"No Strategy.Apply found in {file}");
        Assert.Equal(expected, match.Groups[1].Value);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "fanuc.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("fanuc.sln not found");
    }
}
