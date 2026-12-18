using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Host;

/// <summary>
/// Standalone CLI entry point for the native streaming host:
/// <c>NexDesk.Stream.Host --port &lt;udp&gt; --session-id &lt;uint&gt; --session-key &lt;hex64&gt;
/// --display &lt;idx&gt; --fps &lt;fps&gt; --bitrate-kbps &lt;kbps&gt; --codec &lt;h264|hevc&gt; [--offscreen-test]</c>.
/// Prints one JSON line to stdout once the UDP socket and capture source are ready, then exits
/// cleanly (releasing all held input) on stdin "stop", stdin EOF or Ctrl+C.
/// </summary>
public static class Program
{
    private const string DpiAwarenessPerMonitorV2 = "-4";

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    private sealed class CliOptions
    {
        public int Port = 0;
        public uint SessionId;
        public bool HasSessionId;
        public byte[]? SessionKey;
        public int Display = 0;
        public int Fps = 60;
        public int BitrateKbps = 8000;
        public VideoCodecKind Codec = VideoCodecKind.H264;
        public bool OffscreenTest;
    }

    public static int Main(string[] args)
    {
        EnableDpiAwareness();

        CliOptions options;
        try
        {
            options = ParseArguments(args, out bool helpRequested);
            if (helpRequested)
            {
                PrintUsage(Console.Out);
                return 0;
            }
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine("error: " + error.Message);
            PrintUsage(Console.Error);
            return 2;
        }

        IVideoCaptureSource? source = null;
        NativeStreamHost? host = null;
        try
        {
            if (options.OffscreenTest)
            {
                source = new OffscreenCaptureSource(new OffscreenPatternOptions
                {
                    Width = OffscreenPatternCapturer.DefaultWidth,
                    Height = OffscreenPatternCapturer.DefaultHeight,
                    Fps = options.Fps,
                    Bitrate = options.BitrateKbps * 1000,
                    Codec = options.Codec,
                });
            }
            else
            {
                source = new DxgiCaptureSource(new DxgiDesktopCapturerOptions
                {
                    DisplayIndex = options.Display,
                    Fps = options.Fps,
                    Bitrate = options.BitrateKbps * 1000,
                    Codec = options.Codec,
                });
            }

            host = new NativeStreamHost(source, new Win32SendInputInjector(), options.Port);
            source = null; // ownership transferred to host
            host.RegisterSession(options.SessionId, options.SessionKey!, new HostSessionOptions());
            host.Start();

            var readyWatch = Stopwatch.StartNew();
            while ((host.CaptureWidth <= 0 || host.CaptureHeight <= 0) && readyWatch.ElapsedMilliseconds < 5000)
                Thread.Sleep(10);
            if (host.CaptureWidth <= 0 || host.CaptureHeight <= 0)
            {
                Console.Error.WriteLine("error: capture source did not become ready within 5 seconds.");
                return 1;
            }

            string codecName = host.ActualCodec == VideoCodecKind.Hevc ? "hevc" : "h264";
            string readyJson = string.Create(CultureInfo.InvariantCulture,
                $"{{\"ok\":true,\"port\":{host.Port},\"sessionId\":{options.SessionId},\"codec\":\"{codecName}\"}}");
            Console.Out.WriteLine(readyJson);
            Console.Out.Flush();

            var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Set();
            };

            var stdinThread = new Thread(() =>
            {
                try
                {
                    string? line;
                    while ((line = Console.In.ReadLine()) is not null)
                    {
                        if (line.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
                catch
                {
                    // Stdin closed or unavailable.
                }
                stop.Set();
            })
            {
                IsBackground = true,
                Name = "NexDesk.Stream.Host.Stdin",
            };
            stdinThread.Start();

            stop.Wait();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("error: " + error.Message);
            return 1;
        }
        finally
        {
            if (host is not null)
            {
                try
                {
                    host.Dispose();
                }
                catch
                {
                    // Ignore teardown errors in CLI exit path.
                }
            }
            try
            {
                source?.Dispose();
            }
            catch
            {
                // Ignore teardown errors in CLI exit path.
            }
        }
    }

    private static void EnableDpiAwareness()
    {
        try
        {
            SetProcessDpiAwarenessContext(new IntPtr(int.Parse(DpiAwarenessPerMonitorV2, CultureInfo.InvariantCulture)));
        }
        catch
        {
            // Best effort: older Windows versions do not expose the API.
        }
    }

    private static CliOptions ParseArguments(string[] args, out bool helpRequested)
    {
        helpRequested = false;
        var options = new CliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--help" || arg == "-h")
            {
                helpRequested = true;
                return options;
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

            if (name == "--offscreen-test")
            {
                if (inlineValue is not null)
                    throw new ArgumentException("--offscreen-test does not take a value.");
                options.OffscreenTest = true;
                continue;
            }

            switch (name)
            {
                case "--port":
                    options.Port = ParseInt(TakeValue(args, ref i, inlineValue, name), name, 0, 65535);
                    break;
                case "--session-id":
                    options.SessionId = ParseUInt(TakeValue(args, ref i, inlineValue, name), name);
                    options.HasSessionId = true;
                    break;
                case "--session-key":
                    options.SessionKey = ParseKey(TakeValue(args, ref i, inlineValue, name), name);
                    break;
                case "--display":
                    options.Display = ParseInt(TakeValue(args, ref i, inlineValue, name), name, 0, 64);
                    break;
                case "--fps":
                    options.Fps = ParseInt(TakeValue(args, ref i, inlineValue, name), name, 1, 240);
                    break;
                case "--bitrate-kbps":
                    options.BitrateKbps = ParseInt(TakeValue(args, ref i, inlineValue, name), name,
                        NativeStreamHost.MinBitrateKbps, NativeStreamHost.MaxBitrateKbps);
                    break;
                case "--codec":
                    options.Codec = ParseCodec(TakeValue(args, ref i, inlineValue, name), name);
                    break;
                default:
                    // Never echo the raw token: an unknown "--name=value" may carry a session key.
                    throw new ArgumentException($"Unknown argument '{DescribeArgument(arg)}'.");
            }
        }

        if (!options.HasSessionId)
            throw new ArgumentException("--session-id is required.");
        if (options.SessionKey is null)
            throw new ArgumentException("--session-key is required (64 hex characters).");
        return options;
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

    private static VideoCodecKind ParseCodec(string value, string name)
    {
        if (value.Equals("h264", StringComparison.OrdinalIgnoreCase) || value.Equals("avc", StringComparison.OrdinalIgnoreCase))
            return VideoCodecKind.H264;
        if (value.Equals("hevc", StringComparison.OrdinalIgnoreCase) || value.Equals("h265", StringComparison.OrdinalIgnoreCase))
            return VideoCodecKind.Hevc;
        throw new ArgumentException($"{name} must be 'h264' or 'hevc'.");
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: NexDesk.Stream.Host --session-id <uint> --session-key <hex64> [options]");
        writer.WriteLine("  --port <udpPort>          UDP listen port (0 = ephemeral; actual port printed in JSON)");
        writer.WriteLine("  --display <idx>           DXGI display index (default 0)");
        writer.WriteLine("  --fps <fps>               Capture/encode fps, 1..240 (default 60)");
        writer.WriteLine("  --bitrate-kbps <kbps>     Target bitrate, 500..100000 (default 8000)");
        writer.WriteLine("  --codec <h264|hevc>       Video codec (default h264)");
        writer.WriteLine("  --offscreen-test          Use the GPU offscreen pattern source instead of the desktop");
        writer.WriteLine("  --help                    Show this help");
    }
}
