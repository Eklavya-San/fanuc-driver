using l99.driver.fanuc.collectors;
using Xunit;

namespace FanucStudio.Tests;

public class PmcHelperTests
{
    [Theory]
    [InlineData("D204", "byte", 9, 0, 204, 204, 9, 0, -1)]
    [InlineData("R50", "byte", 5, 0, 50, 50, 9, 0, -1)]
    [InlineData("G10.3", "bit", 0, 0, 10, 10, 9, 0, 3)]
    [InlineData("F100.7", "bit", 1, 0, 100, 100, 9, 0, 7)]
    [InlineData("D100", "word", 9, 1, 100, 101, 10, 1, -1)]
    [InlineData("D120", "long", 9, 2, 120, 123, 12, 2, -1)]
    [InlineData("D130", "float32", 9, 4, 130, 133, 12, 2, -1)]
    [InlineData("D140", "float64", 9, 5, 140, 147, 16, 2, -1)]
    public void ParseRange_returns_expected_focas_parameters(
        string address,
        string type,
        short expectedAdrType,
        short expectedDataType,
        ushort expectedStart,
        ushort expectedEnd,
        ushort expectedLength,
        int expectedIodbType,
        int expectedBit)
    {
        var range = PmcValueHelper.ParseRange(address, type);

        Assert.NotNull(range);
        Assert.Equal(expectedAdrType, range.Value.AdrType);
        Assert.Equal(expectedDataType, range.Value.DataType);
        Assert.Equal(expectedStart, range.Value.StartNumber);
        Assert.Equal(expectedEnd, range.Value.EndNumber);
        Assert.Equal(expectedLength, range.Value.Length);
        Assert.Equal(expectedIodbType, range.Value.IodbPmcType);
        Assert.Equal(expectedBit, range.Value.Bit);
    }

    [Fact]
    public void ParseRange_returns_null_for_unsupported_type()
    {
        Assert.Null(PmcValueHelper.ParseRange("D100", "string"));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(123.456789012345)]
    [InlineData(-9876.54321)]
    [InlineData(1.0000000002328306)] // low 32-bit word has bit 31 set
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    public void CombineFloat64_reassembles_two_32bit_words_without_sign_extension(double expected)
    {
        var bits = BitConverter.DoubleToInt64Bits(expected);
        var lowWord = unchecked((int)(bits & 0xFFFFFFFFL));
        var highWord = unchecked((int)((bits >> 32) & 0xFFFFFFFFL));

        var actual = PmcValueHelper.CombineFloat64(lowWord, highWord);

        Assert.Equal(expected, actual);
    }
}
