using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Viewer;
using Xunit;

namespace NexDesk.Stream.Tests;

/// <summary>
/// WP-07 CLI wiring tests: ViewerCliOptions --encryption parsing / redaction and the real
/// NexDesk.Stream.Host CLI --encryption gcm path (AES-256-GCM handshake, encrypted frames, mode
/// downgrade timeout, clean stop and invalid-value rejection).
/// </summary>
public sealed class EncryptionCliTests
{
    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x43, 0x4C, 0x49, 0x2D, 0x30, 0x37, 0x21,
        0x13, 0x57, 0x9B, 0xDF, 0x24, 0x68, 0xAC, 0xF0, 0x0F, 0x1E, 0x2D, 0x3C, 0x4B, 0x5A, 0x69, 0x78,
    };

    private const uint SessionId = 0x434C4937; // "CLI7"
    private static readonly string KeyHex = Convert.ToHexString(SessionKey);

    [Fact]
    public void ViewerCli_EncryptionOption_DefaultsHmac_ParsesGcm_AndRedactsInvalidValues()
    {
        string[] minimal = { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key", KeyHex };
        Assert.True(ViewerCliOptions.TryParse(minimal, out ViewerCliOptions? defaults, out string? error, out _));
        Assert.Null(error);
        Assert.Equal(SessionSecurityMode.HmacAuthOnly, defaults!.SecurityMode);
        Assert.Contains("encryption=hmac", defaults.ToRedactedString());

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--encryption", "gcm" }).ToArray(), out ViewerCliOptions? gcm, out _, out _));
        Assert.Equal(SessionSecurityMode.Aes256Gcm, gcm!.SecurityMode);
        Assert.Contains("encryption=gcm", gcm.ToRedactedString());
        Assert.DoesNotContain(KeyHex, gcm.ToRedactedString(), StringComparison.OrdinalIgnoreCase);

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--encryption=aes-256-gcm" }).ToArray(), out ViewerCliOptions? gcmInline, out _, out _));
        Assert.Equal(SessionSecurityMode.Aes256Gcm, gcmInline!.SecurityMode);
        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--encryption", "HMAC" }).ToArray(), out ViewerCliOptions? hmacUpper, out _, out _));
        Assert.Equal(SessionSecurityMode.HmacAuthOnly, hmacUpper!.SecurityMode);

        string badValue = "rot13-" + KeyHex.Substring(0, 10);
        Assert.False(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--encryption", badValue }).ToArray(), out ViewerCliOptions? invalid, out string? badError, out bool help));
        Assert.Null(invalid);
        Assert.False(help);
        Assert.Contains("--encryption", badError);
        Assert.DoesNotContain(badValue, badError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rot13", badError, StringComparison.OrdinalIgnoreCase);

        var writer = new StringWriter();
        ViewerCliOptions.WriteUsage(writer);
        Assert.Contains("--encryption <gcm|hmac>", writer.ToString());
    }

    [Fact]
    [Trait("Category", "HardwareGpu")]
    public async Task HostCli_EncryptionGcm_HandshakeEncryptedFrames_RejectsHmacDowngrade_StopsCleanly()
    {
        string hostExe = ResolveHostExe();
        var startInfo = new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--port 0 --session-id {SessionId} --session-key {KeyHex} --fps 30 --bitrate-kbps 2000 --codec h264 --encryption gcm --audio off --offscreen-test",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using Process? process = Process.Start(startInfo);
        Assert.NotNull(process);
        NativeStreamViewerClient? client = null;
        NativeStreamViewerClient? wrongModeClient = null;
        try
        {
            using var readCts = new CancellationTokenSource(15000);
            string? json = await process!.StandardOutput.ReadLineAsync().WaitAsync(readCts.Token);
            Assert.False(string.IsNullOrEmpty(json), "Host CLI ready line was empty.");
            using JsonDocument document = JsonDocument.Parse(json!);
            JsonElement root = document.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            int port = root.GetProperty("port").GetInt32();
            Assert.True(port > 0);
            Assert.Equal(SessionId, root.GetProperty("sessionId").GetUInt32());
            Assert.Equal("gcm", root.GetProperty("encryption").GetString());

            // A legacy HMAC-only viewer cannot handshake with the GCM host (strict downgrade defense).
            wrongModeClient = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, port), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = 640,
                    Height = 360,
                    Fps = 30,
                    TargetBitrateKbps = 2000,
                    HelloIntervalMs = 100,
                    HelloTimeoutMs = 700,
                    PingIntervalMs = 5000,
                });
            Assert.Equal(SessionSecurityMode.HmacAuthOnly, wrongModeClient.SecurityMode);
            await Assert.ThrowsAnyAsync<TimeoutException>(() => wrongModeClient!.ConnectAsync());
            wrongModeClient.Dispose();
            wrongModeClient = null;

            // A GCM viewer completes Hello/HelloAck, receives encrypted video frames and exposes the lock state.
            int frames = 0;
            client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, port), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = 640,
                    Height = 360,
                    Fps = 30,
                    TargetBitrateKbps = 2000,
                    HelloIntervalMs = 100,
                    HelloTimeoutMs = 5000,
                    PingIntervalMs = 100,
                    SecurityMode = SessionSecurityMode.Aes256Gcm,
                    EnableAbr = false,
                });
            client.OnVideoFrame = (ReadOnlySpan<byte> data, bool isKey, bool isHevc, uint ts, uint frameId) =>
                Interlocked.Increment(ref frames);
            await client.ConnectAsync();
            Assert.True(client.Connected);
            Assert.True(client.IsEncrypted);
            Assert.True(client.GetStats().IsEncrypted);
            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref frames) < 4 && watch.ElapsedMilliseconds < 6000)
                await Task.Delay(20);
            Assert.True(Volatile.Read(ref frames) >= 4, $"Expected 4 encrypted frames from CLI host, got {Volatile.Read(ref frames)}.");
            Assert.True(client.GetStats().CompletedFrames >= 4);
            Assert.True(client.PongsReceived >= 1, "Expected encrypted Pong round trip.");

            client.Dispose();
            client = null;
            process.StandardInput.WriteLine("stop");
            process.StandardInput.Close();
            using var exitCts = new CancellationTokenSource(5000);
            await process.WaitForExitAsync(exitCts.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            try { client?.Dispose(); } catch { }
            try { wrongModeClient?.Dispose(); } catch { }
            try
            {
                if (process is not null && !process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                }
            }
            catch
            {
                // Best-effort teardown.
            }
        }
    }

    [Fact]
    public void HostCli_InvalidEncryptionValue_ExitsWithCode2_AndNamesOption()
    {
        string hostExe = ResolveHostExe();
        var startInfo = new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--port 0 --session-id {SessionId} --session-key {KeyHex} --encryption rot13",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process? process = Process.Start(startInfo);
        Assert.NotNull(process);
        string stderr = process!.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(5000), "Host CLI did not exit on invalid --encryption.");
        Assert.Equal(2, process.ExitCode);
        Assert.Contains("--encryption", stderr);
        Assert.DoesNotContain("rot13", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(KeyHex, stderr, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveHostExe()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string[] parts = baseDir.Split(Path.DirectorySeparatorChar);
        int binIndex = Array.LastIndexOf(parts, "bin");
        string config = binIndex >= 0 && binIndex + 1 < parts.Length ? parts[binIndex + 1] : "Release";
        string hostExe = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..",
            "NexDesk.Stream.Host", "bin", config, "net6.0-windows", "NexDesk.Stream.Host.exe"));
        if (!File.Exists(hostExe))
            hostExe = Path.Combine(baseDir, "NexDesk.Stream.Host.exe");
        Assert.True(File.Exists(hostExe), $"Host CLI executable not found at {hostExe}");
        return hostExe;
    }
}
