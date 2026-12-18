using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Parsed command line for NexDesk.Stream.Viewer:
/// <c>--host &lt;ip&gt; --port &lt;udpPort&gt; --session-id &lt;uint&gt; --session-key &lt;hex64&gt;
/// [--title &lt;text&gt;] [--fps &lt;fps&gt;] [--bitrate-kbps &lt;kbps&gt;] [--codec &lt;h264|hevc&gt;] [--fullscreen]</c>.
/// Redaction contract: parsing errors and diagnostics NEVER echo the session key (or any
/// unrecognized argument value); ToString() is always the redacted summary.
/// </summary>
public sealed class ViewerCliOptions
{
    public const string DefaultTitle = "NexDesk Viewer";
    public const int DefaultFps = 60;
    public const int DefaultBitrateKbps = 8000;
    public const int MinFps = 1;
    public const int MaxFps = 240;
    public const int MinBitrateKbps = 500;
    public const int MaxBitrateKbps = 100000;

    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public uint SessionId { get; init; }
    public byte[] SessionKey { get; init; } = Array.Empty<byte>();
    public string Title { get; init; } = DefaultTitle;
    public int Fps { get; init; } = DefaultFps;
    public int BitrateKbps { get; init; } = DefaultBitrateKbps;
    public VideoCodecKind Codec { get; init; } = VideoCodecKind.H264;
    public bool Fullscreen { get; init; }
    public bool AudioEnabled { get; init; } = true;
    /// <summary>Whether local keyboard/mouse takeover (out-of-band Ch1 injection) is permitted. Default true; false = watch-only.</summary>
    public bool AllowInput { get; init; } = true;
    public SessionSecurityMode SecurityMode { get; init; } = SessionSecurityMode.HmacAuthOnly;

    /// <summary>Redacted diagnostic summary; safe to print to logs/stdout. Never contains key material.</summary>
    public string ToRedactedString()
    {
        string codec = Codec == VideoCodecKind.Hevc ? "hevc" : "h264";
        string audio = AudioEnabled ? "on" : "off";
        string encryption = SecurityMode == SessionSecurityMode.Aes256Gcm ? "gcm" : "hmac";
        string allowInput = AllowInput ? "true" : "false";
        return string.Create(CultureInfo.InvariantCulture,
            $"host={Host} port={Port} sessionId=0x{SessionId:X8} sessionKey=<redacted:{SessionKey.Length}bytes> title=\"{Title}\" fps={Fps} bitrateKbps={BitrateKbps} codec={codec} fullscreen={Fullscreen} audio={audio} allowInput={allowInput} encryption={encryption}");
    }

    public override string ToString() => ToRedactedString();

    /// <summary>
    /// Parses viewer arguments. Returns true on success (check <paramref name="helpRequested"/> for
    /// --help) and false on error with a key-free <paramref name="error"/> message.
    /// </summary>
    public static bool TryParse(string[] args, out ViewerCliOptions? options, out string? error, out bool helpRequested)
    {
        options = null;
        error = null;
        helpRequested = false;
        if (args is null)
            throw new ArgumentNullException(nameof(args));

        string? host = null;
        int port = 0;
        bool hasPort = false;
        uint sessionId = 0;
        bool hasSessionId = false;
        byte[]? sessionKey = null;
        string title = DefaultTitle;
        int fps = DefaultFps;
        int bitrateKbps = DefaultBitrateKbps;
        VideoCodecKind codec = VideoCodecKind.H264;
        bool fullscreen = false;
        bool audioEnabled = true;
        bool allowInput = true;
        SessionSecurityMode securityMode = SessionSecurityMode.HmacAuthOnly;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg == "--help" || arg == "-h")
                {
                    helpRequested = true;
                    return true;
                }
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Unknown argument '{DescribeArgument(arg)}'.");

                string name = arg;
                string? inlineValue = null;
                int equals = arg.IndexOf('=');
                if (equals >= 0)
                {
                    name = arg.Substring(0, equals);
                    inlineValue = arg.Substring(equals + 1);
                }

                switch (name)
                {
                    case "--host":
                        host = ParseHost(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    case "--port":
                        port = ParseInt(TakeValue(args, ref i, inlineValue, name), name, 1, 65535);
                        hasPort = true;
                        break;
                    case "--session-id":
                        sessionId = ParseUInt(TakeValue(args, ref i, inlineValue, name), name);
                        hasSessionId = true;
                        break;
                    case "--session-key":
                        if (sessionKey is not null)
                            throw new ArgumentException("Specify --session-key or --session-key-env only once.");
                        sessionKey = ParseKey(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    case "--session-key-env":
                        if (sessionKey is not null)
                        {
                            // Still erase the variable so a redundant secret source never lingers.
                            ReadAndEraseEnvironmentVariable(TakeValue(args, ref i, inlineValue, name), name);
                            throw new ArgumentException("Specify --session-key or --session-key-env only once.");
                        }
                        sessionKey = ReadKeyFromEnvironment(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    case "--title":
                        title = ParseTitle(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    case "--fps":
                        fps = ParseInt(TakeValue(args, ref i, inlineValue, name), name, MinFps, MaxFps);
                        break;
                    case "--bitrate-kbps":
                        bitrateKbps = ParseInt(TakeValue(args, ref i, inlineValue, name), name, MinBitrateKbps, MaxBitrateKbps);
                        break;
                    case "--codec":
                        codec = ParseCodec(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    case "--fullscreen":
                        if (inlineValue is not null)
                            throw new ArgumentException("--fullscreen does not take a value.");
                        fullscreen = true;
                        break;
                    case "--audio":
                        audioEnabled = ParseAudioEnabled(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    case "--allow-input":
                        allowInput = ParseBooleanOption(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    case "--read-only":
                        if (inlineValue is not null)
                            throw new ArgumentException("--read-only does not take a value.");
                        allowInput = false;
                        break;
                    case "--encryption":
                        securityMode = ParseEncryption(TakeValue(args, ref i, inlineValue, name), name);
                        break;
                    default:
                        // Never echo the raw token: an unknown "--name=value" may carry a session key.
                        throw new ArgumentException($"Unknown argument '{DescribeArgument(arg)}'.");
                }
            }

            if (host is null)
                throw new ArgumentException("--host is required.");
            if (!hasPort)
                throw new ArgumentException("--port is required.");
            if (!hasSessionId)
                throw new ArgumentException("--session-id is required.");
            if (sessionKey is null)
                throw new ArgumentException("--session-key or --session-key-env is required (64 hex characters).");

            options = new ViewerCliOptions
            {
                Host = host,
                Port = port,
                SessionId = sessionId,
                SessionKey = sessionKey,
                Title = title,
                Fps = fps,
                BitrateKbps = bitrateKbps,
                Codec = codec,
                Fullscreen = fullscreen,
                AudioEnabled = audioEnabled,
                AllowInput = allowInput,
                SecurityMode = securityMode,
            };
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string TakeValue(string[] args, ref int index, string? inlineValue, string name)
    {
        if (inlineValue is not null)
            return inlineValue;
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Missing value for argument '{name}'.");
        return args[++index];
    }

    /// <summary>
    /// Reads the 64-hex session key from the named environment variable and immediately clears
    /// that variable. Diagnostics never echo the variable name or its value, so a misplaced key
    /// supplied as the variable name can never leak into stderr.
    /// </summary>
    private static string? ReadAndEraseEnvironmentVariable(string envName, string optionName)
    {
        if (string.IsNullOrWhiteSpace(envName) || envName.Length > 128)
            throw new ArgumentException($"{optionName} requires an environment variable name.");
        for (int i = 0; i < envName.Length; i++)
        {
            char c = envName[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c))
                throw new ArgumentException($"{optionName} requires an environment variable name.");
        }
        string? value = Environment.GetEnvironmentVariable(envName);
        // Erase first: even an invalid key must not remain readable in the environment block.
        Environment.SetEnvironmentVariable(envName, null);
        return value;
    }

    private static byte[] ReadKeyFromEnvironment(string envName, string optionName)
    {
        string? value = ReadAndEraseEnvironmentVariable(envName, optionName);
        if (string.IsNullOrEmpty(value))
            throw new ArgumentException($"{optionName}: environment variable is not set or empty.");
        return ParseKey(value, optionName);
    }

    /// <summary>
    /// Produces a safe diagnostic token for an argument. Anything after '=' is replaced by
    /// &lt;redacted&gt; so a mis-parsed --session-key value can never reach stdout/stderr.
    /// </summary>
    private static string DescribeArgument(string arg)
    {
        int equals = arg.IndexOf('=');
        string name = equals >= 0 ? arg.Substring(0, equals) : arg;
        bool safe = name.StartsWith("--", StringComparison.Ordinal) && name.Length <= 48;
        if (safe)
        {
            for (int i = 2; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                {
                    safe = false;
                    break;
                }
            }
        }
        if (!safe)
            return "<argument>";
        return equals >= 0 ? name + "=<redacted>" : name;
    }

    private static string ParseHost(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 255)
            throw new ArgumentException($"{name} must be a non-empty hostname or IP address (max 255 characters).");
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c))
                throw new ArgumentException($"{name} must not contain whitespace or control characters.");
        }
        return value;
    }

    private static string ParseTitle(string value, string name)
    {
        if (value.Length > 200)
            throw new ArgumentException($"{name} must be at most 200 characters.");
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
                throw new ArgumentException($"{name} must not contain control characters.");
        }
        return value;
    }

    private static int ParseInt(string value, string name, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < min || parsed > max)
            throw new ArgumentException($"{name} must be an integer in [{min}, {max}].");
        return parsed;
    }

    private static uint ParseUInt(string value, string name)
    {
        bool ok;
        uint parsed;
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            ok = uint.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed);
        else
            ok = uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed);
        if (!ok)
            throw new ArgumentException($"{name} must be an unsigned 32-bit integer.");
        return parsed;
    }

    private static byte[] ParseKey(string value, string name)
    {
        ReadOnlySpan<char> hex = value.AsSpan();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            hex = hex.Slice(2);
        if (hex.Length != 64)
            throw new ArgumentException($"{name} must be exactly 64 hex characters (32 bytes).");
        var key = new byte[32];
        for (int i = 0; i < key.Length; i++)
        {
            int hi = HexNibble(hex[i * 2]);
            int lo = HexNibble(hex[i * 2 + 1]);
            if (hi < 0 || lo < 0)
                throw new ArgumentException($"{name} must contain only hex characters (0-9, a-f).");
            key[i] = (byte)((hi << 4) | lo);
        }
        return key;
    }

    private static int HexNibble(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    }

    private static SessionSecurityMode ParseEncryption(string value, string name)
    {
        if (value.Equals("hmac", StringComparison.OrdinalIgnoreCase) || value.Equals("hmac-sha256", StringComparison.OrdinalIgnoreCase))
            return SessionSecurityMode.HmacAuthOnly;
        if (value.Equals("gcm", StringComparison.OrdinalIgnoreCase) || value.Equals("aes256gcm", StringComparison.OrdinalIgnoreCase) || value.Equals("aes-256-gcm", StringComparison.OrdinalIgnoreCase))
            return SessionSecurityMode.Aes256Gcm;
        throw new ArgumentException($"{name} must be 'gcm' or 'hmac'.");
    }

    private static bool ParseAudioEnabled(string value, string name)
    {
        if (value.Equals("on", StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Equals("off", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new ArgumentException($"{name} must be 'on' or 'off'.");
    }

    private static bool ParseBooleanOption(string value, string name)
    {
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new ArgumentException($"{name} must be 'true' or 'false'.");
    }

    private static VideoCodecKind ParseCodec(string value, string name)
    {
        if (value.Equals("h264", StringComparison.OrdinalIgnoreCase) || value.Equals("avc", StringComparison.OrdinalIgnoreCase))
            return VideoCodecKind.H264;
        if (value.Equals("hevc", StringComparison.OrdinalIgnoreCase) || value.Equals("h265", StringComparison.OrdinalIgnoreCase))
            return VideoCodecKind.Hevc;
        throw new ArgumentException($"{name} must be 'h264' or 'hevc'.");
    }

    public static void WriteUsage(TextWriter writer)
    {
        if (writer is null) throw new ArgumentNullException(nameof(writer));
        writer.WriteLine("Usage: NexDesk.Stream.Viewer --host <ip> --port <udpPort> --session-id <uint> --session-key <hex64> [options]");
        writer.WriteLine("       NexDesk.Stream.Viewer --host <ip> --port <udpPort> --session-id <uint> --session-key-env <ENV> [options]");
        writer.WriteLine("  --host <ip|name>         Host address to connect to (required)");
        writer.WriteLine("  --port <udpPort>         Host UDP stream port, 1..65535 (required)");
        writer.WriteLine("  --session-id <uint>      Session id (decimal or 0x hex) (required)");
        writer.WriteLine("  --session-key <hex64>    Session key: 64 hex characters (32 bytes, required; never echoed)");
        writer.WriteLine("  --session-key-env <ENV>  Read the 64-hex session key from ENV, then erase ENV (preferred over --session-key)");
        writer.WriteLine("  --title <text>           Window title (default \"NexDesk Viewer\")");
        writer.WriteLine("  --fps <fps>              Requested fps, 1..240 (default 60)");
        writer.WriteLine("  --bitrate-kbps <kbps>    Requested bitrate, 500..100000 (default 8000)");
        writer.WriteLine("  --codec <h264|hevc>      Requested codec (default h264)");
        writer.WriteLine("  --fullscreen             Start in borderless fullscreen (toggle with F11)");
        writer.WriteLine("  --audio <on|off>         Play remote Ch3 system audio locally (default on)");
        writer.WriteLine("  --allow-input <true|false> Allow keyboard/mouse takeover of the remote host (default true)");
        writer.WriteLine("  --read-only              Alias for --allow-input false: watch only, local keyboard/mouse pass through");
        writer.WriteLine("  --encryption <gcm|hmac>  Session payload security: AES-256-GCM or HMAC-only (default hmac)");
        writer.WriteLine("  --help                   Show this help");
        writer.WriteLine("Options may also be written as --name=value (for example --session-key=<hex64>).");
    }
}

/// <summary>Resolves the CLI host string (IP literal or DNS name) to an IPEndPoint.</summary>
public static class ViewerEndpoint
{
    public static IPEndPoint Resolve(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Host must not be empty.", nameof(host));
        if (port < 1 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        if (IPAddress.TryParse(host, out IPAddress? parsed))
            return new IPEndPoint(parsed, port);

        IPAddress[] addresses = Dns.GetHostAddresses(host);
        IPAddress? selected = null;
        for (int i = 0; i < addresses.Length; i++)
        {
            if (addresses[i].AddressFamily == AddressFamily.InterNetwork)
            {
                selected = addresses[i];
                break;
            }
        }
        if (selected is null)
        {
            for (int i = 0; i < addresses.Length; i++)
            {
                if (addresses[i].AddressFamily == AddressFamily.InterNetworkV6)
                {
                    selected = addresses[i];
                    break;
                }
            }
        }
        if (selected is null)
            throw new InvalidOperationException($"Host '{host}' did not resolve to an IP address.");
        return new IPEndPoint(selected, port);
    }
}
