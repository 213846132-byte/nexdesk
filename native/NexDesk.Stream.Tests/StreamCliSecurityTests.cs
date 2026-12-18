using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Xunit;
using HostCodec = NexDesk.Stream.Host.VideoCodecKind;

namespace NexDesk.Stream.Tests;

/// <summary>
/// WP-08 CLI security wiring tests: --session-key-env (read + immediate environment wipe +
/// redaction), --allow-input false (read-only watching without Ch1 injection) in both the real
/// Host CLI and an in-process NativeStreamHost with a GPU-free stub capture source.
/// </summary>
public sealed class StreamCliSecurityTests
{
    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x57, 0x50, 0x30, 0x38, 0x21, 0x13, 0x57,
        0x9B, 0xDF, 0x24, 0x68, 0xAC, 0xF0, 0x0F, 0x1E, 0x2D, 0x3C, 0x4B, 0x5A, 0x69, 0x78, 0x87, 0x96,
    };

    private const uint SessionId = 0x57503038; // "WP08"
    private static readonly string KeyHex = Convert.ToHexString(SessionKey);
    private static readonly byte[] KeyBytes = SessionKey;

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
    public void ViewerCli_SessionKeyEnv_ReadsAndErasesEnvironment_AndNeverLeaksOnErrors()
    {
        string envName = "NEXDESK_TEST_VIEWER_KEY_" + Guid.NewGuid().ToString("N");
        string[] args =
        {
            "--host", "127.0.0.1", "--port", "9000", "--session-id", "7",
            "--session-key-env", envName, "--encryption", "gcm",
        };

        try
        {
            Environment.SetEnvironmentVariable(envName, KeyHex);
            Assert.True(ViewerCliOptions.TryParse(args, out ViewerCliOptions? options, out string? error, out bool help));
            Assert.False(help);
            Assert.Null(error);
            Assert.Equal(KeyBytes, options!.SessionKey);
            Assert.Equal(SessionSecurityMode.Aes256Gcm, options.SecurityMode);
            Assert.Null(Environment.GetEnvironmentVariable(envName)); // erased immediately after read
            AssertNoKeyLeak(options.ToRedactedString());

            // Inline --session-key-env=<ENV> form.
            Environment.SetEnvironmentVariable(envName, KeyHex.ToLowerInvariant());
            Assert.True(ViewerCliOptions.TryParse(
                new[] { "--host", "127.0.0.1", "--port", "9000", "--session-id", "7", "--session-key-env=" + envName },
                out ViewerCliOptions? inline, out _, out _));
            Assert.Equal(KeyBytes, inline!.SessionKey);
            Assert.Null(Environment.GetEnvironmentVariable(envName));

            // Invalid key from the environment: key material is erased and never echoed.
            string badKey = KeyHex.Substring(0, 63) + "Z";
            Environment.SetEnvironmentVariable(envName, badKey);
            Assert.False(ViewerCliOptions.TryParse(args, out ViewerCliOptions? invalid, out string? badError, out _));
            Assert.Null(invalid);
            Assert.Contains("--session-key-env", badError);
            Assert.DoesNotContain(badKey, badError, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ZZZZZZZZ", badError, StringComparison.OrdinalIgnoreCase);
            Assert.Null(Environment.GetEnvironmentVariable(envName));

            // Missing variable: clear key-free error naming the option.
            Assert.False(ViewerCliOptions.TryParse(args, out _, out string? missingError, out _));
            Assert.Contains("--session-key-env", missingError);
            AssertNoKeyLeak(missingError);

            // A key accidentally supplied as the variable name must not be echoed either.
            Assert.False(ViewerCliOptions.TryParse(
                new[] { "--host", "127.0.0.1", "--port", "9000", "--session-id", "7", "--session-key-env", KeyHex },
                out _, out string? misplacedError, out _));
            Assert.Contains("--session-key-env", misplacedError);
            AssertNoKeyLeak(misplacedError);

            // Both key sources at once are rejected without echoing either value.
            Environment.SetEnvironmentVariable(envName, KeyHex);
            Assert.False(ViewerCliOptions.TryParse(
                new[] { "--host", "127.0.0.1", "--port", "9000", "--session-id", "7", "--session-key", KeyHex, "--session-key-env", envName },
                out _, out string? duplicateError, out _));
            Assert.Contains("--session-key", duplicateError);
            AssertNoKeyLeak(duplicateError);
            Assert.Null(Environment.GetEnvironmentVariable(envName));

            var writer = new StringWriter();
            ViewerCliOptions.WriteUsage(writer);
            Assert.Contains("--session-key-env <ENV>", writer.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    [Trait("Category", "HardwareGpu")]
    public async Task HostCli_SessionKeyEnv_StartsEncryptedHost_AndMissingOrInvalidEnvNeverEchoesKey()
    {
        string hostExe = ResolveHostExe();
        string envName = "NEXDESK_TEST_HOST_KEY_" + Guid.NewGuid().ToString("N");
        var startInfo = new ProcessStartInfo
        {
            FileName = hostExe,
            // The key is deliberately absent from the command line.
            Arguments = $"--port 0 --session-id {SessionId} --session-key-env {envName} --fps 30 --bitrate-kbps 2000 --codec h264 --encryption gcm --audio off --allow-input false --offscreen-test",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment[envName] = KeyHex;

        using Process? process = Process.Start(startInfo);
        Assert.NotNull(process);
        try
        {
            using var readCts = new CancellationTokenSource(15000);
            string? json = await process!.StandardOutput.ReadLineAsync().WaitAsync(readCts.Token);
            Assert.False(string.IsNullOrEmpty(json), "Host CLI ready line was empty for --session-key-env.");
            using JsonDocument document = JsonDocument.Parse(json!);
            JsonElement root = document.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            int port = root.GetProperty("port").GetInt32();
            Assert.True(port > 0);
            Assert.Equal(SessionId, root.GetProperty("sessionId").GetUInt32());
            Assert.Equal("gcm", root.GetProperty("encryption").GetString());
            Assert.Equal("off", root.GetProperty("audio").GetString());
            Assert.False(root.GetProperty("allowInput").GetBoolean());
            Assert.Contains(root.GetProperty("codec").GetString(), new[] { "h264", "hevc" });

            // The environment-delivered key completes an AES-256-GCM session and streams frames.
            int frames = 0;
            using var client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, port), SessionId, KeyBytes,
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
            Assert.True(client.IsEncrypted);
            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref frames) < 2 && watch.ElapsedMilliseconds < 6000)
                await Task.Delay(20);
            Assert.True(Volatile.Read(ref frames) >= 2, $"Expected frames over the --session-key-env host, got {Volatile.Read(ref frames)}.");

            await process.StandardInput.WriteLineAsync("stop");
            await process.StandardInput.FlushAsync();
            using var exitCts = new CancellationTokenSource(6000);
            await process.WaitForExitAsync(exitCts.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(string.Empty, await process.StandardError.ReadToEndAsync());
        }
        finally
        {
            try
            {
                if (!process!.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort teardown.
            }
        }

        // Missing variable and invalid value both exit with code 2 and never echo key material.
        foreach ((string? envValue, string label) in new (string?, string)[]
        {
            (null, "missing"),
            (KeyHex.Substring(0, 63) + "Z", "invalid"),
        })
        {
            var info = new ProcessStartInfo
            {
                FileName = hostExe,
                Arguments = $"--port 0 --session-id {SessionId} --session-key-env {envName} --offscreen-test",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (envValue is null)
                info.Environment.Remove(envName);
            else
                info.Environment[envName] = envValue;
            using Process? failed = Process.Start(info);
            Assert.NotNull(failed);
            string stdout = await failed!.StandardOutput.ReadToEndAsync();
            string stderr = await failed.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(8000);
            await failed.WaitForExitAsync(cts.Token);
            Assert.Equal(2, failed.ExitCode);
            Assert.Equal(string.Empty, stdout);
            Assert.Contains("--session-key-env", stderr);
            AssertNoKeyLeak(stderr);
            AssertNoKeyLeak(stdout);
            Assert.False(string.IsNullOrEmpty(label));
        }
    }

    [Fact]
    public async Task HostCli_AllowInput_RejectsInvalidValue_AndInProcessAllowInputFalseDropsInjectedInput()
    {
        // 1) CLI rejects a malformed boolean without leaking the command-line key.
        string hostExe = ResolveHostExe();
        var badInfo = new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--port 0 --session-id {SessionId} --session-key {KeyHex} --allow-input maybe",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using (Process? bad = Process.Start(badInfo))
        {
            Assert.NotNull(bad);
            string stdout = await bad!.StandardOutput.ReadToEndAsync();
            string stderr = await bad.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(8000);
            await bad.WaitForExitAsync(cts.Token);
            Assert.Equal(2, bad.ExitCode);
            Assert.Equal(string.Empty, stdout);
            Assert.Contains("--allow-input", stderr);
            AssertNoKeyLeak(stderr);
        }

        // 2) In-process host with AllowInput=false drops every Ch1 input packet before injection.
        using var source = new StubCaptureSource();
        var injector = new CountingInjector();
        using var host = new NativeStreamHost(source, injector, udpPort: 0);
        host.RegisterSession(SessionId, SessionKey, new HostSessionOptions
        {
            AllowInput = false,
            SecurityMode = SessionSecurityMode.Aes256Gcm,
        });
        host.Start();

        using var client = new NativeStreamViewerClient(
            new IPEndPoint(IPAddress.Loopback, host.Port), SessionId, SessionKey,
            new ViewerClientOptions
            {
                Width = 640,
                Height = 360,
                Fps = 30,
                TargetBitrateKbps = 2000,
                HelloIntervalMs = 100,
                HelloTimeoutMs = 5000,
                PingIntervalMs = 5000,
                SecurityMode = SessionSecurityMode.Aes256Gcm,
                EnableAbr = false,
            });
        await client.ConnectAsync();
        Assert.True(client.Connected);

        using (var sender = new ViewerInputSender(client, startHeartbeat: false))
        {
            // Repeated key presses guarantee a datagram even if one UDP packet is dropped.
            for (int i = 0; i < 5; i++)
            {
                Assert.True(sender.SendKey(0x11, false, down: i % 2 == 0));
            }
            var watch = Stopwatch.StartNew();
            while (host.InputPacketsRejected < 1 && watch.ElapsedMilliseconds < 3000)
                await Task.Delay(10);
        }

        Assert.True(host.InputPacketsRejected >= 1, "Host did not reject Ch1 input when AllowInput=false.");
        Assert.Equal(0, host.InputPacketsAccepted);
        Assert.Equal(0, host.InputEventsInjected);
        Assert.Equal(0, injector.EventsSeen);
        Assert.Equal(0, injector.InjectCalls);
        Assert.Equal(0, host.LeaseReleases);
    }

    [Fact]
    public void ViewerCli_AllowInputOption_DefaultsTrue_SupportsBooleanAndReadOnlyAlias_RejectsInvalidValues()
    {
        string[] minimal = { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key", KeyHex };

        Assert.True(ViewerCliOptions.TryParse(minimal, out ViewerCliOptions? defaults, out string? defaultError, out _));
        Assert.Null(defaultError);
        Assert.True(defaults!.AllowInput);
        Assert.Contains("allowInput=true", defaults.ToRedactedString());

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--allow-input", "false" }).ToArray(), out ViewerCliOptions? off, out _, out _));
        Assert.False(off!.AllowInput);
        Assert.Contains("allowInput=false", off.ToRedactedString());

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--allow-input=true" }).ToArray(), out ViewerCliOptions? onInline, out _, out _));
        Assert.True(onInline!.AllowInput);

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--allow-input", "TRUE" }).ToArray(), out ViewerCliOptions? upper, out _, out _));
        Assert.True(upper!.AllowInput);

        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--read-only" }).ToArray(), out ViewerCliOptions? readOnly, out _, out _));
        Assert.False(readOnly!.AllowInput);
        Assert.Contains("allowInput=false", readOnly.ToRedactedString());

        string badValue = "maybe" + KeyHex.Substring(0, 8);
        Assert.False(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--allow-input", badValue }).ToArray(),
            out ViewerCliOptions? invalid, out string? error, out _));
        Assert.Null(invalid);
        Assert.Contains("--allow-input", error);
        Assert.DoesNotContain(badValue, error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("maybe", error, StringComparison.OrdinalIgnoreCase);
        AssertNoKeyLeak(error);

        Assert.False(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--read-only=true" }).ToArray(),
            out _, out string? aliasError, out _));
        Assert.Contains("--read-only", aliasError);
        Assert.DoesNotContain("true", aliasError, StringComparison.OrdinalIgnoreCase);

        var writer = new StringWriter();
        ViewerCliOptions.WriteUsage(writer);
        Assert.Contains("--allow-input <true|false>", writer.ToString());
        Assert.Contains("--read-only", writer.ToString());
    }

    [Fact]
    public void ReadOnlyViewerWindow_InitializesWithoutHookRawInputOrTakeoverAndDisablesHudToggles()
    {
        string[] minimal = { "--host", "127.0.0.1", "--port", "9000", "--session-id", "1", "--session-key", KeyHex };
        Assert.True(ViewerCliOptions.TryParse(minimal.Concat(new[] { "--read-only" }).ToArray(),
            out ViewerCliOptions? readOnlyOptions, out string? readOnlyError, out _));
        Assert.Null(readOnlyError);
        Assert.True(ViewerCliOptions.TryParse(minimal, out ViewerCliOptions? interactiveOptions, out _, out _));

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using (var window = new NativeViewerWindow(readOnlyOptions!))
                {
                    Assert.False(window.AllowInput);
                    Assert.True(window.IsReadOnly);
                    // Run the real input-subsystem initializer: read-only mode must not create the
                    // hook / RawInput controller / mouse lock arbiter.
                    window.InitializeInputSubsystem();
                    Assert.False(window.IsKeyboardMouseTakeoverEnabled);
                    Assert.False(window.IsKeyboardMouseTakeoverActive);
                    Assert.False(window.KeyboardHookInstalled);
                    Assert.False(window.RawInputRegistered);
                    Assert.False(window.IsMouseLocked);
                    Assert.Contains("只读观看", window.HookStatusText);

                    // Attempts to enable takeover / mouse lock must stay disabled in read-only mode.
                    window.SetKeyboardMouseTakeover(true);
                    window.ToggleKeyboardMouseTakeover();
                    window.ToggleGameMouseLock();
                    window.IsAutoMouseLockEnabled = true;
                    Assert.False(window.IsKeyboardMouseTakeoverEnabled);
                    Assert.False(window.IsKeyboardMouseTakeoverActive);
                    Assert.False(window.IsMouseLocked);
                    Assert.False(window.KeyboardHookInstalled);
                    Assert.False(window.RawInputRegistered);
                    Assert.Contains("只读观看", window.HookStatusText);

                    using (var hud = new ViewerHudForm(window))
                    {
                        Assert.False(hud.TakeoverButtonEnabled);
                        Assert.False(hud.MouseLockButtonEnabled);
                        Assert.Contains("只读观看", hud.HookLabelText);
                    }
                }

                using (var interactive = new NativeViewerWindow(interactiveOptions!))
                {
                    Assert.True(interactive.AllowInput);
                    Assert.False(interactive.IsReadOnly);
                    Assert.True(interactive.IsKeyboardMouseTakeoverEnabled);
                    using var hud = new ViewerHudForm(interactive);
                    Assert.True(hud.TakeoverButtonEnabled);
                    Assert.True(hud.MouseLockButtonEnabled);
                    Assert.DoesNotContain("只读观看", hud.HookLabelText);
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "read-only viewer test STA thread timed out");
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private sealed class StubCaptureSource : IVideoCaptureSource
    {
        private int _disposed;

        public int Width => 640;
        public int Height => 360;
        public int Fps => 30;
        public HostCodec RequestedCodec => HostCodec.H264;
        public HostCodec ActualCodec => HostCodec.H264;
        public bool IsHardware => false;
        public bool UsesGpuSurface => false;
        public string GpuName => "Stub";
        public string EncoderName => "Stub";
        public int TargetBitrate => 2_000_000;

        public EncodedFrameHandler? FrameEncoded { get; set; }
        public Action<CursorPosMessage>? OnCursorPosition { get; set; }
        public Action<CursorShapeMessage>? OnCursorShape { get; set; }
        public Action? OnCaptureIteration { get; set; }

        public void RequestKeyframe() { }
        public bool TrySetBitrate(int bitsPerSecond) => true;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                FrameEncoded = null;
                OnCursorPosition = null;
                OnCursorShape = null;
                OnCaptureIteration = null;
            }
        }
    }

    private sealed class CountingInjector : IHostInputInjector
    {
        private int _injectCalls;
        private int _eventsSeen;

        public int InjectCalls => Volatile.Read(ref _injectCalls);
        public int EventsSeen => Volatile.Read(ref _eventsSeen);
        public int HeldInputCount => 0;

        public bool Inject(ReadOnlySpan<InputEvent> events)
        {
            Interlocked.Increment(ref _injectCalls);
            Interlocked.Add(ref _eventsSeen, events.Length);
            return true;
        }

        public void ReleaseAll() { }
        public void Dispose() { }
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
