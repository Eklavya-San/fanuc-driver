using System.Globalization;
using System.Text;
using FanucStudio.Contracts.Models;

namespace FanucStudio.Desktop.Services;

public static class CsvRegisterCodec
{
    public static string ExportMacroMap(IEnumerable<MacroMapEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var sb = new StringBuilder();
        sb.Append("id,path,address\n");

        foreach (var entry in entries)
        {
            if (entry is null)
                continue;

            var paths = entry.Paths is { Count: > 0 } ? string.Join(";", entry.Paths) : string.Empty;
            sb.Append(FormatField(entry.Id));
            sb.Append(',');
            sb.Append(FormatField(paths));
            sb.Append(',');
            sb.Append(entry.Address.ToString(CultureInfo.InvariantCulture));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    public static List<MacroMapEntry> ImportMacroMap(string csv)
    {
        var records = ParseRecords(csv);
        var result = new List<MacroMapEntry>();

        for (var i = 0; i < records.Count; i++)
        {
            var (lineNumber, fields) = records[i];
            if (i == 0 && IsHeaderRow(fields, "id", "path", "address"))
                continue;

            if (fields.Count != 3)
                throw new FormatException($"Macro CSV line {lineNumber}: expected 3 columns (id,path,address), found {fields.Count}.");

            if (!int.TryParse(fields[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var address))
                throw new FormatException($"Macro CSV line {lineNumber}: invalid integer address '{fields[2]}'.");

            var paths = fields[1]
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            result.Add(new MacroMapEntry
            {
                Id = fields[0],
                Paths = paths,
                Address = address
            });
        }

        return result;
    }

    public static string ExportPmcMap(IEnumerable<PmcMapEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var sb = new StringBuilder();
        sb.Append("id,address,type\n");

        foreach (var entry in entries)
        {
            if (entry is null)
                continue;

            sb.Append(FormatField(entry.Id));
            sb.Append(',');
            sb.Append(FormatField(entry.Address));
            sb.Append(',');
            sb.Append(FormatField(entry.Type));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    public static List<PmcMapEntry> ImportPmcMap(string csv)
    {
        var records = ParseRecords(csv);
        var result = new List<PmcMapEntry>();

        for (var i = 0; i < records.Count; i++)
        {
            var (lineNumber, fields) = records[i];
            if (i == 0 && IsHeaderRow(fields, "id", "address", "type"))
                continue;

            if (fields.Count != 3)
                throw new FormatException($"PMC CSV line {lineNumber}: expected 3 columns (id,address,type), found {fields.Count}.");

            result.Add(new PmcMapEntry
            {
                Id = fields[0],
                Address = fields[1],
                Type = fields[2]
            });
        }

        return result;
    }

    public static string FormatField(string? value)
    {
        var text = value ?? string.Empty;
        if (!text.Contains(',') && !text.Contains('"') && !text.Contains('\r') && !text.Contains('\n'))
            return text;

        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    public static List<(int StartLine, List<string> Fields)> ParseRecords(string csv)
    {
        var records = new List<(int StartLine, List<string> Fields)>();
        if (string.IsNullOrEmpty(csv))
            return records;

        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var atFieldStart = true;
        var currentLine = 1;
        var recordStartLine = 1;

        for (var i = 0; i < csv.Length; i++)
        {
            var ch = csv[i];

            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (ch == '\r')
                    {
                        field.Append('\r');
                        if (i + 1 < csv.Length && csv[i + 1] == '\n')
                        {
                            field.Append('\n');
                            i++;
                        }
                        currentLine++;
                    }
                    else if (ch == '\n')
                    {
                        field.Append('\n');
                        currentLine++;
                    }
                    else
                    {
                        field.Append(ch);
                    }
                }
                continue;
            }

            if (atFieldStart && ch == '"')
            {
                inQuotes = true;
                atFieldStart = false;
                continue;
            }

            if (ch == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
                atFieldStart = true;
                continue;
            }

            if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
                    i++;

                fields.Add(field.ToString());
                field.Clear();

                if (!(fields.Count == 1 && fields[0].Length == 0))
                    records.Add((recordStartLine, fields));

                fields = [];
                atFieldStart = true;
                currentLine++;
                recordStartLine = currentLine;
                continue;
            }

            field.Append(ch);
            atFieldStart = false;
        }

        if (inQuotes)
            throw new FormatException($"CSV line {recordStartLine}: unterminated quoted field.");

        if (fields.Count > 0 || field.Length > 0)
        {
            fields.Add(field.ToString());
            if (!(fields.Count == 1 && fields[0].Length == 0))
                records.Add((recordStartLine, fields));
        }

        return records;
    }

    private static bool IsHeaderRow(List<string> fields, string c0, string c1, string c2) =>
        fields.Count == 3 &&
        string.Equals(fields[0].Trim(), c0, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(fields[1].Trim(), c1, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(fields[2].Trim(), c2, StringComparison.OrdinalIgnoreCase);
}
