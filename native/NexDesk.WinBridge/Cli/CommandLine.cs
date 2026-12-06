using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NexDesk.WinBridge.Cli
{
    /// <summary>
    /// Small "--name value" / "--name=value" parser. Every command validates its own
    /// allowed flags with <see cref="EnsureOnly"/> so typos never silently change semantics.
    /// </summary>
    internal sealed class CommandLine
    {
        private readonly Dictionary<string, string> _values =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public CommandLine(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string argument = args[i];
                if (!argument.StartsWith("--", StringComparison.Ordinal) || argument.Length <= 2)
                {
                    throw new UsageException($"Unexpected argument '{argument}'. Options must start with '--'.");
                }

                string key;
                string value;
                int equals = argument.IndexOf('=');

                if (equals > 2)
                {
                    key = argument.Substring(2, equals - 2);
                    value = argument.Substring(equals + 1);
                }
                else
                {
                    key = argument.Substring(2);
                    if (i + 1 >= args.Length)
                    {
                        throw new UsageException($"Missing value for --{key}.");
                    }

                    value = args[++i];
                }

                if (key.Length == 0)
                {
                    throw new UsageException("Empty option name.");
                }

                if (_values.ContainsKey(key))
                {
                    throw new UsageException($"Option --{key} was supplied more than once.");
                }

                _values.Add(key, value);
            }
        }

        public void EnsureOnly(params string[] allowed)
        {
            var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
            foreach (string key in _values.Keys)
            {
                if (!allowedSet.Contains(key))
                {
                    throw new UsageException($"Unknown option --{key}.");
                }
            }
        }

        public bool Has(string name) => _values.ContainsKey(name);

        public string? OptionalString(string name)
        {
            return _values.TryGetValue(name, out string? value) ? value : null;
        }

        public string RequireString(string name)
        {
            if (!_values.TryGetValue(name, out string? value))
            {
                throw new UsageException($"Missing required option --{name}.");
            }

            return value;
        }

        public int RequireInt(string name)
        {
            string raw = RequireString(name);
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                throw new UsageException($"--{name} must be an integer, got '{raw}'.");
            }

            return value;
        }

        public int OptionalInt(string name, int fallback)
        {
            if (!_values.TryGetValue(name, out string? raw))
            {
                return fallback;
            }

            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                throw new UsageException($"--{name} must be an integer, got '{raw}'.");
            }

            return value;
        }

        public bool OptionalBool(string name, bool fallback)
        {
            if (!_values.TryGetValue(name, out string? raw))
            {
                return fallback;
            }

            switch (raw.Trim().ToLowerInvariant())
            {
                case "true":
                case "1":
                case "yes":
                case "on":
                    return true;
                case "false":
                case "0":
                case "no":
                case "off":
                    return false;
                default:
                    throw new UsageException($"--{name} must be true or false, got '{raw}'.");
            }
        }

        /// <summary>Window handles may be written as 0x1A2B or as a decimal number.</summary>
        public long OptionalHandle(string name, long fallback)
        {
            if (!_values.TryGetValue(name, out string? raw))
            {
                return fallback;
            }

            string value = raw.Trim();
            bool parsed;

            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                parsed = long.TryParse(
                    value.Substring(2),
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,
                    out long hex);
                if (parsed)
                {
                    return hex;
                }

                throw new UsageException($"--{name} is not a valid hexadecimal handle: '{raw}'.");
            }

            parsed = long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number);
            if (!parsed)
            {
                throw new UsageException($"--{name} is not a valid handle: '{raw}'.");
            }

            return number;
        }

        public IReadOnlyList<string> OptionalCsv(string name)
        {
            if (!_values.TryGetValue(name, out string? raw) || string.IsNullOrWhiteSpace(raw))
            {
                return Array.Empty<string>();
            }

            string[] parts = raw.Split(
                new[] { ',', ';' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            return parts;
        }
    }

    internal static class Base64Text
    {
        public static string DecodeUtf8(string optionName, string value)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(value);
            }
            catch (FormatException)
            {
                throw new UsageException($"--{optionName} must be valid base64.");
            }

            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new UsageException($"--{optionName} must contain valid UTF-8 when decoded.");
            }
        }
    }
}
