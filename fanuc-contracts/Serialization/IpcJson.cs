using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace FanucStudio.Contracts.Serialization;

public sealed class SanitizingFloatConverter : JsonConverter
{
    public override bool CanConvert(Type objectType) =>
        objectType == typeof(double) || objectType == typeof(double?) ||
        objectType == typeof(float) || objectType == typeof(float?);

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
    {
        switch (value)
        {
            case double d when double.IsFinite(d): writer.WriteValue(d); break;
            case double: writer.WriteNull(); break;
            case float f when float.IsFinite(f): writer.WriteValue(f); break;
            case float: writer.WriteNull(); break;
            default: writer.WriteNull(); break;
        }
    }

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) =>
        reader.TokenType == JsonToken.Null
            ? null
            : Convert.ChangeType(reader.Value, Nullable.GetUnderlyingType(objectType) ?? objectType, CultureInfo.InvariantCulture);
}

public static class IpcJson
{
    public static JsonSerializerSettings Settings { get; } = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        Converters = { new SanitizingFloatConverter() },
        NullValueHandling = NullValueHandling.Include,
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore
    };

    public static string Serialize(object value) => JsonConvert.SerializeObject(value, Settings);
    public static T? Deserialize<T>(string json) => JsonConvert.DeserializeObject<T>(json, Settings);
}
