using FanucStudio.Contracts.Models;
using FanucStudio.Desktop.Services;
using Xunit;

namespace FanucStudio.Tests;

public sealed class CsvRegisterCodecTests
{
    [Fact]
    public void Macro_csv_round_trips_rfc4180_quoting_and_multi_paths()
    {
        var entries = new[]
        {
            new MacroMapEntry { Id = "offset, \"z\"\nline2", Paths = ["1", "2"], Address = 520 },
            new MacroMapEntry { Id = "global_macro", Paths = ["%"], Address = 730 }
        };

        var csv = CsvRegisterCodec.ExportMacroMap(entries);
        var imported = CsvRegisterCodec.ImportMacroMap(csv);

        Assert.Equal(2, imported.Count);
        Assert.Equal("offset, \"z\"\nline2", imported[0].Id);
        Assert.Equal(["1", "2"], imported[0].Paths);
        Assert.Equal(520, imported[0].Address);
        Assert.Equal("global_macro", imported[1].Id);
        Assert.Equal(["%"], imported[1].Paths);
        Assert.Equal(730, imported[1].Address);
    }

    [Fact]
    public void Pmc_csv_round_trips_with_crlf_and_special_characters()
    {
        var entries = new[]
        {
            new PmcMapEntry { Id = "cycle, \"running\"", Address = "D0000.0", Type = "bit" },
            new PmcMapEntry { Id = "double_val", Address = "R0100", Type = "float64" }
        };

        var csv = CsvRegisterCodec.ExportPmcMap(entries).Replace("\n", "\r\n");
        var imported = CsvRegisterCodec.ImportPmcMap(csv);

        Assert.Equal(2, imported.Count);
        Assert.Equal("cycle, \"running\"", imported[0].Id);
        Assert.Equal("D0000.0", imported[0].Address);
        Assert.Equal("bit", imported[0].Type);
        Assert.Equal("double_val", imported[1].Id);
        Assert.Equal("R0100", imported[1].Address);
        Assert.Equal("float64", imported[1].Type);
    }

    [Fact]
    public void Import_throws_format_exception_on_invalid_macro_address()
    {
        const string badCsv = "id,path,address\nfoo,1,not_a_number\n";
        var ex = Assert.Throws<FormatException>(() => CsvRegisterCodec.ImportMacroMap(badCsv));
        Assert.Contains("2", ex.Message);
    }

    [Fact]
    public void Import_throws_format_exception_on_wrong_pmc_column_count()
    {
        const string badCsv = "id,address,type\nonly_two,R0050\n";
        var ex = Assert.Throws<FormatException>(() => CsvRegisterCodec.ImportPmcMap(badCsv));
        Assert.Contains("2", ex.Message);
    }
}
