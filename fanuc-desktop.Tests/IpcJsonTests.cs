using System.Dynamic;
using FanucStudio.Contracts.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanucStudio.Tests;

public class IpcJsonTests
{
    private sealed class NumericPayload
    {
        public double NonNullDouble { get; set; }
        public float NonNullFloat { get; set; }
        public double? NullableDouble { get; set; }
        public float? NullableFloat { get; set; }
    }

    [Fact]
    public void Non_finite_floats_and_doubles_serialize_as_null_in_strict_json()
    {
        dynamic expando = new ExpandoObject();
        expando.nanDouble = double.NaN;
        expando.infDouble = double.PositiveInfinity;
        expando.negInfFloat = float.NegativeInfinity;
        expando.ok = 42.5;
        var dict = new Dictionary<object, object> { ["macro_100"] = expando };

        var json = IpcJson.Serialize(dict);
        var parsed = JObject.Parse(json);

        Assert.Equal(JTokenType.Null, parsed["macro_100"]!["nanDouble"]!.Type);
        Assert.Equal(JTokenType.Null, parsed["macro_100"]!["infDouble"]!.Type);
        Assert.Equal(JTokenType.Null, parsed["macro_100"]!["negInfFloat"]!.Type);
        Assert.Equal(42.5, parsed["macro_100"]!["ok"]!.Value<double>());
    }

    [Fact]
    public void Null_deserializes_to_nan_for_non_nullable_and_null_for_nullable_floats()
    {
        const string json = """
            {"nonNullDouble":null,"nonNullFloat":null,"nullableDouble":null,"nullableFloat":null}
            """;

        var result = IpcJson.Deserialize<NumericPayload>(json);

        Assert.NotNull(result);
        Assert.True(double.IsNaN(result.NonNullDouble));
        Assert.True(float.IsNaN(result.NonNullFloat));
        Assert.Null(result.NullableDouble);
        Assert.Null(result.NullableFloat);
    }

    [Theory]
    [InlineData("""{"nonNullDouble":{}}""")]
    [InlineData("""{"nonNullFloat":[]}""")]
    [InlineData("""{"nullableDouble":{}}""")]
    public void Non_value_token_throws_json_serialization_exception(string json)
    {
        Assert.Throws<JsonSerializationException>(() => IpcJson.Deserialize<NumericPayload>(json));
    }

    [Fact]
    public void Dictionary_keys_preserve_exact_casing_while_properties_use_camel_case()
    {
        var payload = new
        {
            TagValues = new Dictionary<string, int> { ["PartCount"] = 12 }
        };

        var json = IpcJson.Serialize(payload);
        var parsed = JObject.Parse(json);

        Assert.NotNull(parsed["tagValues"]);
        Assert.Equal(12, parsed["tagValues"]!["PartCount"]!.Value<int>());
        Assert.Null(parsed["tagValues"]!["partCount"]);
    }
}
