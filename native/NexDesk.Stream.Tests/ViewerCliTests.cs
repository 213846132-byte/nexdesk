using System;
using System.Collections.Generic;
using NexDesk.Stream.Core;
using NexDesk.Stream.Viewer;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class ViewerCliTests
{
    private const string KeyHex = "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F";
    private static readonly byte[] KeyBytes =
    {
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F,
        0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F,
    };

    private static void AssertNoKeyLeak(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        string upper = text.ToUpperInvariant();
        Assert.DoesNotContain(KeyHex, upper);
        Assert.DoesNotContain(KeyHex.Substring(0, 16), upper);
        Assert.DoesNotContain(KeyHex.Substring(16, 16), upper);
        Assert.DoesNotContain(KeyHex.Substring(8, 24), upper);
    }

    [Fact]
    public void TryParse_SpaceSeparated_AllOptionsParsed()
    {
        string[] args =
        {
            "--host", "192.168.1.50",
            "--port", "9400",
            "--session-id", "0x45503034",
            "--session-key", KeyHex,
            "--title", "NexDesk 测试窗口",
            "--fps", "120",
            "--bitrate-kbps", "12000",
            "--codec", "hevc",
            "--fullscreen",
        };
        Assert.True(ViewerCliOptions.TryParse(args, out ViewerCliOptions? options, out string? error, out bool help));
        Assert.Null(error);
        Assert.False(help);
        Assert.NotNull(options);
        Assert.Equal("192.168.1.50", options!.Host);
        Assert.Equal(9400, options.Port);
        Assert.Equal(0x45503034u, options.SessionId);
        Assert.Equal(KeyBytes, options.SessionKey);
        Assert.Equal("NexDesk 测试窗口", options.Title);
        Assert.Equal(120, options.Fps);
        Assert.Equal(12000, options.BitrateKbps);
        Assert.Equal(VideoCodecKind.Hevc, options.Codec);
        Assert.True(options.Fullscreen);
        Assert.Equal(typeof(VideoCodecKind), typeof(NexDesk.Stream.Viewer.VideoCodecKind));
    }

    [Fact]
    public void TryParse_EqualsForm_DefaultsForOptionalFields()
    {
        string[] args =
        {
            "--host=127.0.0.1",
            "--port=9000",
            "--session-id=123456789",
            "--session-key=" + KeyHex.ToLowerInvariant(),
        };
        Assert.True(ViewerCliOptions.TryParse(args, out ViewerCliOptions? options, out string? error, out bool help));
        Assert.Null(error);
        Assert.False(help);
        Assert.Equal("127.0.0.1", options!.Host);
        Assert.Equal(9000, options.Port);
        Assert.Equal(123456789u, options.SessionId);
        Assert.Equal(KeyBytes, options.SessionKey);
        Assert.Equal(ViewerCliOptions.DefaultTitle, options.Title);
        Assert.Equal(ViewerCliOptions.DefaultFps, options.Fps);
        Assert.Equal(ViewerCliOptions.DefaultBitrateKbps, options.BitrateKbps);
        Assert.Equal(VideoCodecKind.H264, options.Codec);
        Assert.False(options.Fullscreen);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void TryParse_Help_Requested(string arg)
    {
        Assert.True(ViewerCliOptions.TryParse(new[] { arg }, out ViewerCliOptions? options, out string? error, out bool help));
        Assert.True(help);
        Assert.Null(options);
        Assert.Null(error);
    }

    [Fact]
    public void ToRedactedString_NeverContainsKeyMaterial()
    {
        Assert.True(ViewerCliOptions.TryParse(
            new[] { "--host", "10.0.0.2", "--port", "9000", "--session-id", "7", "--session-key", KeyHex, "--title", "My Desktop", "--codec", "hevc", "--fps", "90", "--bitrate-kbps", "9000", "--fullscreen" },
            out ViewerCliOptions? options, out _, out _));
        string redacted = options!.ToRedactedString();
        Assert.Contains("host=10.0.0.2", redacted);
        Assert.Contains("port=9000", redacted);
        Assert.Contains("sessionKey=<redacted:32bytes>", redacted);
        Assert.Contains("codec=hevc", redacted);
        Assert.Contains("fps=90", redacted);
        Assert.Contains("bitrateKbps=9000", redacted);
        Assert.Contains("fullscreen=True", redacted, StringComparison.OrdinalIgnoreCase);
        AssertNoKeyLeak(redacted);
        AssertNoKeyLeak(options.ToString());
        Assert.Equal(redacted, options.ToString());
    }

    [Theory]
    [InlineData("--session-key", "1234")]
    [InlineData("--session-key", "ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    [InlineData("--session-key", "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E")] // 63 chars
    [InlineData("--session-key", "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F00")] // 66 chars
    public void TryParse_InvalidKey_ErrorNeverEchoesKeyValue(string option, string badValue)
    {
        string[] args = { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", option, badValue };
        Assert.False(ViewerCliOptions.TryParse(args, out ViewerCliOptions? options, out string? error, out bool help));
        Assert.Null(options);
        Assert.False(help);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains("--session-key", error);
        Assert.DoesNotContain(badValue, error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(badValue.Substring(0, Math.Min(8, badValue.Length)), error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryParse_InvalidInlineKey_ErrorNeverEchoesKeyValue()
    {
        string bad = "DEADBEEFDEADBEEFDEADBEEF";
        Assert.False(ViewerCliOptions.TryParse(new[] { "--host", "h", "--port", "1", "--session-id", "1", "--session-key=" + bad }, out _, out string? error, out _));
        Assert.NotNull(error);
        Assert.DoesNotContain(bad, error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DEADBEEF", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--session-key", error);
    }

    [Theory]
    [InlineData("--unknown=" + KeyHex)]
    [InlineData("--session-key2=" + KeyHex)]
    [InlineData("--sessionkey=" + KeyHex)]
    public void TryParse_UnknownOptionWithSecretValue_RedactsValue(string badArg)
    {
        string[] args = { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key", KeyHex, badArg };
        Assert.False(ViewerCliOptions.TryParse(args, out _, out string? error, out _));
        Assert.NotNull(error);
        AssertNoKeyLeak(error);
        string name = badArg.Substring(0, badArg.IndexOf('='));
        Assert.Contains(name, error);
        Assert.Contains("<redacted>", error);
    }

    [Fact]
    public void TryParse_PositionalSecretArgument_IsRedacted()
    {
        // A bare hex key pasted as positional argument must never be echoed back.
        Assert.False(ViewerCliOptions.TryParse(new[] { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", KeyHex }, out _, out string? error, out _));
        Assert.NotNull(error);
        AssertNoKeyLeak(error);
        Assert.Contains("<argument>", error);
    }

    [Theory]
    [InlineData("--fps", "0")]
    [InlineData("--fps", "241")]
    [InlineData("--fps", "abc")]
    [InlineData("--bitrate-kbps", "499")]
    [InlineData("--bitrate-kbps", "100001")]
    [InlineData("--bitrate-kbps", "8M")]
    [InlineData("--port", "0")]
    [InlineData("--port", "65536")]
    [InlineData("--port", "abc")]
    [InlineData("--session-id", "-1")]
    [InlineData("--session-id", "xyz")]
    [InlineData("--codec", "vp9")]
    [InlineData("--host", "bad host")]
    [InlineData("--title", "bad\u0007title")]
    [InlineData("--fullscreen", "value")]
    public void TryParse_InvalidValues_ErrorsAreKeyFree(string option, string value)
    {
        string[] args = { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key", KeyHex, option, value };
        if (option == "--host" || option == "--port" || option == "--session-id" || option == "--fullscreen")
        {
            // These options already appeared above: use their first occurrence as the invalid one.
            args = new[] { option, value, "--port", "9000", "--session-id", "1", "--session-key", KeyHex };
        }
        bool ok = ViewerCliOptions.TryParse(args, out ViewerCliOptions? options, out string? error, out _);
        if (ok)
        {
            // "--fullscreen value" parses as --fullscreen flag followed by positional value? Positional args are rejected,
            // so only a well-formed value set could succeed; fail explicitly to keep the test honest.
            Assert.Fail($"Expected parse failure for {option} {value}, got options={options}");
        }
        Assert.Null(options);
        Assert.False(string.IsNullOrWhiteSpace(error));
        if (option == "--fullscreen")
        {
            // --fullscreen is a bare flag: the trailing value is rejected as a positional argument.
            Assert.Contains("Unknown argument", error);
            AssertNoKeyLeak(error);
            return;
        }
        Assert.Contains(option, error);
        AssertNoKeyLeak(error);
        if (value.Length >= 2)
            Assert.DoesNotContain(value, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryParse_FullscreenWithInlineValue_IsRejectedWithoutEchoingValue()
    {
        Assert.False(ViewerCliOptions.TryParse(
            new[] { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key", KeyHex, "--fullscreen=true" },
            out ViewerCliOptions? options, out string? error, out _));
        Assert.Null(options);
        Assert.NotNull(error);
        Assert.Contains("--fullscreen", error);
        Assert.DoesNotContain("true", error, StringComparison.OrdinalIgnoreCase);
        AssertNoKeyLeak(error);
    }

    [Fact]
    public void TryParse_MissingRequiredArguments_ReportFieldNamesWithoutSecrets()
    {
        Assert.False(ViewerCliOptions.TryParse(new[] { "--port", "9000", "--session-id", "1", "--session-key", KeyHex }, out _, out string? e1, out _));
        Assert.Contains("--host", e1);
        AssertNoKeyLeak(e1);

        Assert.False(ViewerCliOptions.TryParse(new[] { "--host", "127.0.0.1", "--session-id", "1", "--session-key", KeyHex }, out _, out string? e2, out _));
        Assert.Contains("--port", e2);
        AssertNoKeyLeak(e2);

        Assert.False(ViewerCliOptions.TryParse(new[] { "--host", "127.0.0.1", "--port", "9000", "--session-key", KeyHex }, out _, out string? e3, out _));
        Assert.Contains("--session-id", e3);
        AssertNoKeyLeak(e3);

        Assert.False(ViewerCliOptions.TryParse(new[] { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1" }, out _, out string? e4, out _));
        Assert.Contains("--session-key", e4);
        AssertNoKeyLeak(e4);

        Assert.False(ViewerCliOptions.TryParse(new[] { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key" }, out _, out string? e5, out _));
        Assert.Contains("--session-key", e5);
        AssertNoKeyLeak(e5);
    }

    [Fact]
    public void WriteUsage_ListsRequiredOptionsWithoutEchoingSecrets()
    {
        var writer = new System.IO.StringWriter();
        ViewerCliOptions.WriteUsage(writer);
        string usage = writer.ToString();
        Assert.Contains("--host", usage);
        Assert.Contains("--port", usage);
        Assert.Contains("--session-id", usage);
        Assert.Contains("--session-key", usage);
        Assert.Contains("--fullscreen", usage);
        Assert.Contains("never echoed", usage);
        AssertNoKeyLeak(usage);
    }

    [Fact]
    public void TryParse_AudioSwitch_DefaultsOn_SupportsOnOffAndInline_RejectsInvalidValuesWithoutLeak()
    {
        string[] minimal = { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key", KeyHex };

        Assert.True(ViewerCliOptions.TryParse(minimal, out ViewerCliOptions? defaults, out _, out _));
        Assert.True(defaults!.AudioEnabled);
        Assert.Contains("audio=on", defaults.ToRedactedString());

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--audio", "off" }).ToArray(), out ViewerCliOptions? off, out _, out _));
        Assert.False(off!.AudioEnabled);
        Assert.Contains("audio=off", off.ToRedactedString());

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--audio=off" }).ToArray(), out ViewerCliOptions? offInline, out _, out _));
        Assert.False(offInline!.AudioEnabled);

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--audio", "ON" }).ToArray(), out ViewerCliOptions? on, out _, out _));
        Assert.True(on!.AudioEnabled);

        var writer = new System.IO.StringWriter();
        ViewerCliOptions.WriteUsage(writer);
        Assert.Contains("--audio <on|off>", writer.ToString());

        // Invalid values must be rejected with a key-free error that does not echo the supplied value.
        string badValue = "speakers" + KeyHex.Substring(0, 12);
        Assert.False(ViewerCliOptions.TryParse(
            minimal.Concat(new[] { "--audio", badValue }).ToArray(),
            out ViewerCliOptions? invalid, out string? error, out bool help));
        Assert.Null(invalid);
        Assert.False(help);
        Assert.Contains("--audio", error);
        Assert.DoesNotContain(badValue, error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("speakers", error, StringComparison.OrdinalIgnoreCase);
        AssertNoKeyLeak(error);
    }

    [Fact]
    public void ViewerEndpoint_Resolve_LoopbackAndInvalidPort()
    {
        var endpoint = ViewerEndpoint.Resolve("127.0.0.1", 9555);
        Assert.Equal(System.Net.IPAddress.Loopback, endpoint.Address);
        Assert.Equal(9555, endpoint.Port);
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewerEndpoint.Resolve("127.0.0.1", 0));
        Assert.Throws<ArgumentException>(() => ViewerEndpoint.Resolve("  ", 9000));
    }

    // ------------------------------------------------------------------
    // ContentRect: aspect-preserving letterbox / pillarbox math
    // ------------------------------------------------------------------

    [Theory]
    // 16:9 content in 21:9 ultrawide output -> pillarbox 320px each side.
    [InlineData(1920, 1080, 2560, 1080, 320, 0, 1920, 1080)]
    // 16:9 content in 4:3 output -> letterbox 135px top/bottom.
    [InlineData(1920, 1080, 1440, 1080, 0, 135, 1440, 810)]
    // 16:9 content in matching 16:9 output -> fills whole output.
    [InlineData(1920, 1080, 1280, 720, 0, 0, 1280, 720)]
    [InlineData(1920, 1080, 2560, 1440, 0, 0, 2560, 1440)]
    // 16:9 content in square 1000x1000 output -> width bound, height 563 (562.5 rounds half up), y=218.
    [InlineData(1920, 1080, 1000, 1000, 0, 218, 1000, 563)]
    // 4:3 content (1440x1080) in 16:9 window -> pillarbox 240px each side.
    [InlineData(1440, 1080, 1920, 1080, 240, 0, 1440, 1080)]
    // 9:16 portrait content (1080x1920) in 16:9 landscape -> width 607.5 -> 608, centered x=656.
    [InlineData(1080, 1920, 1920, 1080, 656, 0, 608, 1080)]
    // 32:9 content in 16:9 output -> height 540, y=270.
    [InlineData(3840, 1080, 1920, 1080, 0, 270, 1920, 540)]
    public void ContentRect_Calculate_IsExactAndCentered(
        int sourceWidth, int sourceHeight, int outputWidth, int outputHeight,
        int expectedX, int expectedY, int expectedWidth, int expectedHeight)
    {
        var expected = new ContentRect(expectedX, expectedY, expectedWidth, expectedHeight);
        ContentRect actual = ContentRect.Calculate(sourceWidth, sourceHeight, outputWidth, outputHeight);
        Assert.Equal(expected, actual);
        Assert.Equal(expectedX, actual.X);
        Assert.Equal(expectedY, actual.Y);
        Assert.Equal(expectedWidth, actual.Width);
        Assert.Equal(expectedHeight, actual.Height);
        Assert.Equal(expectedX + expectedWidth, actual.Right);
        Assert.Equal(expectedY + expectedHeight, actual.Bottom);
        Assert.False(actual.IsEmpty);
        // Centered within 1 pixel on both axes.
        Assert.True(Math.Abs((outputWidth - actual.Width) - 2 * actual.X) <= 1);
        Assert.True(Math.Abs((outputHeight - actual.Height) - 2 * actual.Y) <= 1);
        // Fits within output.
        Assert.InRange(actual.X, 0, outputWidth);
        Assert.InRange(actual.Y, 0, outputHeight);
        Assert.InRange(actual.Right, 0, outputWidth);
        Assert.InRange(actual.Bottom, 0, outputHeight);
    }

    [Theory]
    [InlineData(0, 1080, 1920, 1080)]
    [InlineData(1920, 0, 1920, 1080)]
    [InlineData(1920, 1080, 0, 1080)]
    [InlineData(1920, 1080, 1920, 0)]
    [InlineData(-16, 1080, 1920, 1080)]
    [InlineData(1920, 1080, -1, 1080)]
    public void ContentRect_Calculate_InvalidDimensions_ReturnsEmpty(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight)
    {
        ContentRect rect = ContentRect.Calculate(sourceWidth, sourceHeight, outputWidth, outputHeight);
        Assert.True(rect.IsEmpty);
        Assert.Equal(ContentRect.Empty, rect);
        Assert.Equal(new ContentRect(0, 0, 0, 0), rect);
    }

    [Fact]
    public void ContentRect_Extremes_NeverCollapseToZeroOrOverflow()
    {
        ContentRect wide = ContentRect.Calculate(100000, 1, 100, 100);
        Assert.False(wide.IsEmpty);
        Assert.Equal(100, wide.Width);
        Assert.InRange(wide.Height, 1, 100);
        ContentRect tall = ContentRect.Calculate(1, 100000, 100, 100);
        Assert.False(tall.IsEmpty);
        Assert.Equal(100, tall.Height);
        Assert.InRange(tall.Width, 1, 100);
    }

    [Fact]
    public void ContentRect_EqualityAndFormatting_AreStable()
    {
        var a = new ContentRect(320, 0, 1920, 1080);
        var b = ContentRect.Calculate(1920, 1080, 2560, 1080);
        Assert.True(a == b);
        Assert.False(a != b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal("(320,0,1920x1080)", a.ToString());
        Assert.False(a == new ContentRect(321, 0, 1920, 1080));
        Assert.False(a.Equals((object?)null));
    }
}
