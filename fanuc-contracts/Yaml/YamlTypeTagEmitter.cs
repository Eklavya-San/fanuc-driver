using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;

namespace FanucStudio.Contracts.Yaml;

public sealed class YamlTypeTagEmitter(IEventEmitter nextEmitter) : ChainedEventEmitter(nextEmitter)
{
    private static readonly TagName BoolTag = new("!!bool");
    private static readonly TagName IntTag = new("!!int");

    public override void Emit(ScalarEventInfo eventInfo, IEmitter emitter)
    {
        if (eventInfo.Source.Value is bool boolValue)
        {
            emitter.Emit(new Scalar(
                AnchorName.Empty,
                BoolTag,
                boolValue ? "true" : "false",
                ScalarStyle.Plain,
                isPlainImplicit: false,
                isQuotedImplicit: false));
            return;
        }

        if (eventInfo.Source.Value is int or long or short or ushort or uint or ulong or byte or sbyte)
        {
            var rendered = Convert.ToString(eventInfo.Source.Value, CultureInfo.InvariantCulture) ?? "0";
            emitter.Emit(new Scalar(
                AnchorName.Empty,
                IntTag,
                rendered,
                ScalarStyle.Plain,
                isPlainImplicit: false,
                isQuotedImplicit: false));
            return;
        }

        base.Emit(eventInfo, emitter);
    }
}
