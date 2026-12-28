using System.Dynamic;
using FanucStudio.Contracts.Serialization;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FanucStudio.Tests;

public class IpcJsonTests
{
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
}
