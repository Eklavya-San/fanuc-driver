using System;

// ReSharper disable once CheckNamespace
namespace l99.driver.fanuc.ipc;

public sealed record IpcOptions(
    string? ConfigDir = null,
    int? IpcPort = null,
    bool Simulate = false)
{
    public bool IpcEnabled => IpcPort.HasValue;

    public static IpcOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? configDir = null;
        int? ipcPort = null;
        var simulate = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (string.Equals(arg, "--simulate", StringComparison.Ordinal))
            {
                simulate = true;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--config-dir", out var dirValue))
            {
                if (string.IsNullOrWhiteSpace(dirValue))
                    throw new ArgumentException("Option '--config-dir' requires a non-empty path.", nameof(args));

                configDir = dirValue;
                continue;
            }

            if (TryReadOptionValue(args, ref i, "--ipc-port", out var portValue))
            {
                if (!int.TryParse(portValue, out var port) || port is < 0 or > 65535)
                    throw new ArgumentException($"Option '--ipc-port' must be an integer between 0 and 65535 (got '{portValue}').", nameof(args));

                ipcPort = port;
            }
        }

        return new IpcOptions(configDir, ipcPort, simulate);
    }

    private static bool TryReadOptionValue(string[] args, ref int index, string optionName, out string? value)
    {
        var current = args[index];

        if (string.Equals(current, optionName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Length)
                throw new ArgumentException($"Option '{optionName}' requires a value.", nameof(args));

            value = args[++index];
            return true;
        }

        var prefix = optionName + "=";
        if (current.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = current.Substring(prefix.Length);
            return true;
        }

        value = null;
        return false;
    }
}
