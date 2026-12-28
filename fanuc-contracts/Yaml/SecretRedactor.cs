using System.Text.RegularExpressions;

namespace FanucStudio.Contracts.Yaml;

public static partial class SecretRedactor
{
    public const string Mask = "***REDACTED***";

    [GeneratedRegex(
        @"^(?<prefix>[ \t]*[""']?(?:password|token)[""']?[ \t]*:[ \t]*)(?<value>""(?:\\.|[^""\\])*""|'(?:''|[^'])*'|[^#\r\n]+?)(?<suffix>[ \t]*(?:#[^\r\n]*)?)\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YamlSecretRegex();

    [GeneratedRegex(
        @"(?<prefix>\bBearer[ \t]+)(?<value>[^\s,;""'}\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(
        @"(?<prefix>[""']?(?:password|token)[""']?[ \t]*[:=][ \t]*)(?<value>""(?:\\.|[^""\\])*""|'(?:\\.|''|[^'\\])*'|[^\s,;""'}\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LogSecretRegex();

    public static string RedactYaml(string yaml)
    {
        if (string.IsNullOrEmpty(yaml))
            return yaml;

        return YamlSecretRegex().Replace(yaml, static match =>
        {
            var rawValue = match.Groups["value"].Value.Trim();
            if (IsEmptyOrNullYamlScalar(rawValue))
                return match.Value;

            var lineEnding = match.Value.EndsWith("\r\n", StringComparison.Ordinal)
                ? "\r\n"
                : match.Value.EndsWith("\r", StringComparison.Ordinal)
                    ? "\r"
                    : string.Empty;

            return $"{match.Groups["prefix"].Value}{Mask}{match.Groups["suffix"].Value}{lineEnding}";
        });
    }

    public static string RedactLogLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return line;

        var redacted = BearerTokenRegex().Replace(line, static match =>
        {
            var value = match.Groups["value"].Value;
            return value == Mask ? match.Value : $"{match.Groups["prefix"].Value}{Mask}";
        });

        redacted = LogSecretRegex().Replace(redacted, static match =>
        {
            var value = match.Groups["value"].Value;
            if (value == Mask || IsEmptyOrNullYamlScalar(value))
                return match.Value;

            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                return $"{match.Groups["prefix"].Value}\"{Mask}\"";

            if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
                return $"{match.Groups["prefix"].Value}'{Mask}'";

            return $"{match.Groups["prefix"].Value}{Mask}";
        });

        return redacted;
    }

    private static bool IsEmptyOrNullYamlScalar(string value) =>
        value.Length == 0 ||
        value == "~" ||
        value == "\"\"" ||
        value == "''" ||
        string.Equals(value, "null", StringComparison.OrdinalIgnoreCase);
}
