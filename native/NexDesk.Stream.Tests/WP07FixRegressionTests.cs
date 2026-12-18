using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Xunit;
using Xunit.Abstractions;
using HostVideoCodec = NexDesk.Stream.Host.VideoCodecKind;

namespace NexDesk.Stream.Tests;

/// <summary>
/// WP-07-FIX regressions: AES-256-GCM nonce-reuse defenses, GCM-budget control fragmentation,
/// ABR concurrency/ordering + idle + negotiation-bound fixes, bare-HMAC downgrade hardening and
/// host audio capability/oversize-frame safety.
/// </summary>
public sealed class WP07FixRegressionTests
{
    private readonly ITestOutputHelper _output;

    public WP07FixRegressionTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x46, 0x49, 0x58, 0x37, 0x21, 0x5A, 0xA5,
        0x3C, 0x96, 0x69, 0xF0, 0x0F, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF1, 0xDE, 0x42, 0x24, 0x11,
    };

    private const uint SessionId = 0x46584937; // "FXI7"

    private static readonly byte[] HostKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x46, 0x49, 0x58, 0x48, 0x37, 0x21, 0x5A,
        0xA5, 0x3C, 0x96, 0x69, 0xF0, 0x0F, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF1, 0xDE, 0x42, 0x25,
    };

    private static IPEndPoint Loopback(int port) => new IPEndPoint(IPAddress.Loopback, port);

    private static byte[] MakePayload(int length, int seed)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)((i * 37 + seed * 29 + 7) & 0xFF);
        return bytes;
    }

    private static byte[] RotateKey(ReadOnlySpan<byte> key, byte delta = 0x5A)
    {
        var rotated = key.ToArray();
        rotated[0] ^= delta;
        rotated[rotated.Length - 1] ^= (byte)(delta + 1);
        return rotated;
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds >= timeoutMs)
                throw new Xunit.Sdk.XunitException($"{message} (timed out after {timeoutMs} ms)");
            Thread.Sleep(2);
        }
    }

    // ------------------------------------------------------------------
    // Test doubles (no GPU / sound card / desktop dependency)
    // ------------------------------------------------------------------

    private sealed class NullInjector : IHostInputInjector
    {
        public bool Inject(ReadOnlySpan<InputEvent> events) => true;
        public void ReleaseAll() { }
        public int HeldInputCount => 0;
        public void Dispose() { }
    }

    private sealed class FakeVideoCaptureSource : IVideoCaptureSource
    {
        private int _targetBitrate;

        public FakeVideoCaptureSource(int targetBitrateBps = 8_000_000) => _targetBitrate = targetBitrateBps;

        public int Width => 640;
        public int Height => 360;
        public int Fps => 60;
        public HostVideoCodec RequestedCodec => HostVideoCodec.H264;
        public HostVideoCodec ActualCodec => HostVideoCodec.H264;
        public bool IsHardware => false;
        public bool UsesGpuSurface => false;
        public string GpuName => "FakeGpu";
        public string EncoderName => "FakeEncoder";
        public int TargetBitrate => Volatile.Read(ref _targetBitrate);
        public EncodedFrameHandler? FrameEncoded { get; set; }
        public Action<CursorPosMessage>? OnCursorPosition { get; set; }
        public Action<CursorShapeMessage>? OnCursorShape { get; set; }
        public Action? OnCaptureIteration { get; set; }
        public long KeyframeRequests;

        public void EmitCursorShape(CursorShapeMessage shape) => OnCursorShape?.Invoke(shape);
        public void RequestKeyframe() => Interlocked.Increment(ref KeyframeRequests);
        public bool TrySetBitrate(int bitsPerSecond)
        {
            Volatile.Write(ref _targetBitrate, bitsPerSecond);
            return true;
        }

        public Task RunAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class FakeAudioCaptureSource : IAudioCaptureSource
    {
        public FakeAudioCaptureSource(AudioCodec codec) => Codec = codec;
        public AudioCodec Codec { get; }
        public AudioFrameCapturedHandler? AudioFrameCaptured { get; set; }
        public void Start() { }
        public void Stop() { }

        public void Emit(ReadOnlySpan<byte> payload, AudioCodec? codec = null, uint sampleRate = 48000, byte channels = 2, byte frameDurationMs = 5)
            => AudioFrameCaptured?.Invoke(payload, codec ?? Codec, sampleRate, channels, frameDurationMs);

        public void Dispose() => AudioFrameCaptured = null;
    }

    private sealed class RawSessionClient : IDisposable
    {
        private readonly object _gate = new object();
        private long _audioPackets;
        private long _pongs;

        public RawSessionClient(int hostPort, uint sessionId, byte[] key, SessionSecurityMode mode = SessionSecurityMode.HmacAuthOnly)
        {
            Transport = UdpStreamTransport.CreateClient(Loopback(hostPort), sessionId, key, mode);
            Transport.PacketHandler = OnPacket;
        }

        public UdpStreamTransport Transport { get; }
        public HelloAckMessage? HelloAck { get; private set; }
        public ManualResetEventSlim HelloAckEvent { get; } = new ManualResetEventSlim(false);
        public long AudioPackets => Interlocked.Read(ref _audioPackets);
        public long Pongs => Interlocked.Read(ref _pongs);

        public bool SendHello()
        {
            var hello = new HelloMessage
            {
                ProtocolVersion = NativeStreamHost.ProtocolVersion,
                Width = 640,
                Height = 360,
                Fps = 60,
                TargetBitrateKbps = 8000,
            };
            return Transport.Send(StreamChannel.Control, hello.Serialize());
        }

        private void OnPacket(in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port)
        {
            if (header.Channel == StreamChannel.Audio)
            {
                Interlocked.Increment(ref _audioPackets);
                return;
            }
            if (header.Channel == StreamChannel.Control
                && ControlCodec.TryDeserialize(payload, out ControlMessage? message))
            {
                if (message is HelloAckMessage ack)
                {
                    lock (_gate)
                        HelloAck = ack;
                    HelloAckEvent.Set();
                }
                else if (message is PongMessage)
                {
                    Interlocked.Increment(ref _pongs);
                }
            }
        }

        public void Dispose()
        {
            Transport.Dispose();
            HelloAckEvent.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Blocker 1: AES-256-GCM nonce protection
    // ------------------------------------------------------------------

    [Fact]
    public void Gcm_PacketAuthContext_RejectsDuplicateAndRegressingSequences()
    {
        byte[] payload = MakePayload(96, 1);
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        using var ctx = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false);
        var header = new PacketHeader { Channel = StreamChannel.Control, SessionId = SessionId, Sequence = 10, TimestampUs = 1 };

        Assert.Equal(PacketCodec.HeaderSize + payload.Length + PacketAuthContext.GcmTagSize, ctx.WritePacket(packet, in header, payload));
        PacketHeader duplicate = header with { Sequence = 10 };
        PacketHeader regressed = header with { Sequence = 9 };
        Assert.Throws<InvalidOperationException>(() => ctx.WritePacket(packet, in duplicate, payload));
        Assert.Throws<InvalidOperationException>(() => ctx.WritePacket(packet, in regressed, payload));

        PacketHeader next = header with { Sequence = 11 };
        Assert.True(ctx.WritePacket(packet, in next, payload) > 0);

        // uint.MaxValue is the final legal sequence for this direction; anything after it is rejected.
        PacketHeader max = header with { Sequence = uint.MaxValue };
        Assert.True(ctx.WritePacket(packet, in max, payload) > 0);
        PacketHeader belowMax = header with { Sequence = uint.MaxValue - 1 };
        PacketHeader zero = header with { Sequence = 0 };
        Assert.Throws<InvalidOperationException>(() => ctx.WritePacket(packet, in belowMax, payload));
        Assert.Throws<InvalidOperationException>(() => ctx.WritePacket(packet, in zero, payload));
    }

    [Fact]
    public void Gcm_TransportSequenceWrap_AllowsUintMax_ThenRefusesToSend()
    {
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(Loopback(0));
        receiver.ReceiveTimeout = 2000;
        int receiverPort = ((IPEndPoint)receiver.LocalEndPoint!).Port;

        using var client = UdpStreamTransport.CreateClient(Loopback(receiverPort), SessionId, SessionKey, SessionSecurityMode.Aes256Gcm);
        byte[] payload = MakePayload(64, 2);
        client.SetClientOutgoingSequenceForTest((long)uint.MaxValue - 1);

        Assert.True(client.Send(StreamChannel.Control, payload));
        byte[] buffer = new byte[2048];
        EndPoint from = Loopback(0);
        int received = receiver.ReceiveFrom(buffer, ref from);
        Assert.True(PacketCodec.TryParseHeader(buffer.AsSpan(0, received), out PacketHeader header));
        Assert.Equal(uint.MaxValue, header.Sequence);
        Assert.True((header.Flags & PacketFlags.Encrypted) != 0);

        // The next send would wrap to sequence 0 and reuse a nonce: refused, nothing hits the wire.
        Assert.False(client.Send(StreamChannel.Control, payload));
        Assert.False(client.Send(StreamChannel.Control, payload));
        receiver.ReceiveTimeout = 200;
        Assert.Throws<SocketException>(() => receiver.ReceiveFrom(buffer, ref from));
    }

    [Fact]
    public void Gcm_HostTransport_RegisterSession_TombstonesKey_AllowsFreshKey()
    {
        using var host = UdpStreamTransport.CreateHost(0);
        host.RegisterSession(SessionId, SessionKey, SessionSecurityMode.Aes256Gcm);

        // Registering the same (SessionId, Key) again must be refused.
        Assert.Throws<InvalidOperationException>(() =>
            host.RegisterSession(SessionId, SessionKey, SessionSecurityMode.Aes256Gcm));

        // Even after UnregisterSession the tombstone survives for the lifetime of this transport.
        Assert.True(host.UnregisterSession(SessionId));
        Assert.Throws<InvalidOperationException>(() =>
            host.RegisterSession(SessionId, SessionKey, SessionSecurityMode.Aes256Gcm));

        // A fresh key for the same session id is accepted and works end to end.
        byte[] freshKey = RotateKey(SessionKey);
        host.RegisterSession(SessionId, freshKey, SessionSecurityMode.Aes256Gcm);
        int received = 0;
        byte[] expected = MakePayload(80, 3);
        byte[] actual = Array.Empty<byte>();
        host.PacketHandler = (in PacketHeader h, ReadOnlySpan<byte> p, IPAddress a, int port) =>
        {
            actual = p.ToArray();
            Interlocked.Increment(ref received);
        };
        using var client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), SessionId, freshKey, SessionSecurityMode.Aes256Gcm);
        Assert.True(client.Send(StreamChannel.Control, expected));
        WaitUntil(() => Volatile.Read(ref received) == 1, 3000, "Fresh-key GCM session did not deliver its packet.");
        Assert.Equal(expected, actual);
        Assert.Equal(1, host.AcceptedPackets);

        // A third fresh rotation is also accepted on the same transport/session id.
        byte[] thirdKey = RotateKey(SessionKey, 0x33);
        host.RegisterSession(SessionId, thirdKey, SessionSecurityMode.Aes256Gcm);
        Assert.Throws<InvalidOperationException>(() =>
            host.RegisterSession(SessionId, freshKey, SessionSecurityMode.Aes256Gcm));
    }

    [Fact]
    public void Gcm_HostTransport_SessionOutgoingSequenceWrap_RefusesNonceReuse()
    {
        using var raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        raw.Bind(Loopback(0));
        raw.ReceiveTimeout = 2000;
        int rawPort = ((IPEndPoint)raw.LocalEndPoint!).Port;

        using var host = UdpStreamTransport.CreateHost(0);
        host.RegisterSession(SessionId, SessionKey, SessionSecurityMode.Aes256Gcm);
        int accepted = 0;
        host.PacketHandler = (in PacketHeader h, ReadOnlySpan<byte> p, IPAddress a, int port) => Interlocked.Increment(ref accepted);

        // The raw socket itself sends one genuine client packet so the host learns this endpoint.
        using (var senderCtx = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false))
        {
            byte[] seed = new byte[PacketCodec.MaxPacketSize];
            var seedHeader = new PacketHeader { Channel = StreamChannel.Control, SessionId = SessionId, Sequence = 1, TimestampUs = 1 };
            int seedLength = senderCtx.WritePacket(seed, in seedHeader, MakePayload(16, 4));
            raw.SendTo(seed, 0, seedLength, SocketFlags.None, Loopback(host.LocalPort));
        }
        WaitUntil(() => host.AcceptedPackets == 1, 3000, "Host did not learn the GCM client endpoint.");

        host.SetSessionOutgoingSequenceForTest(SessionId, (long)uint.MaxValue - 1);
        Assert.True(host.SendToSession(SessionId, StreamChannel.Control, MakePayload(32, 5)));
        byte[] buffer = new byte[2048];
        EndPoint from = Loopback(rawPort);
        int received = raw.ReceiveFrom(buffer, ref from);
        Assert.True(PacketCodec.TryParseHeader(buffer.AsSpan(0, received), out PacketHeader header));
        Assert.Equal(uint.MaxValue, header.Sequence);

        Assert.False(host.SendToSession(SessionId, StreamChannel.Control, MakePayload(32, 5)));
        raw.ReceiveTimeout = 200;
        Assert.Throws<SocketException>(() => raw.ReceiveFrom(buffer, ref from));
    }

    [Fact]
    public void Gcm_NativeStreamHost_RegisterSession_RejectsSameKey_AllowsFreshKeyCommunication()
    {
        using var source = new FakeVideoCaptureSource();
        using var host = new NativeStreamHost(source, new NullInjector(), udpPort: 0);
        var options = new HostSessionOptions { SecurityMode = SessionSecurityMode.Aes256Gcm };
        host.RegisterSession(SessionId, HostKey, options);

        Assert.Throws<InvalidOperationException>(() => host.RegisterSession(SessionId, HostKey, options));

        byte[] freshKey = RotateKey(HostKey);
        host.RegisterSession(SessionId, freshKey, options);
        using var client = new NativeStreamViewerClient(
            Loopback(host.Port), SessionId, freshKey,
            new ViewerClientOptions
            {
                Width = 640,
                Height = 360,
                Fps = 60,
                TargetBitrateKbps = 8000,
                SecurityMode = SessionSecurityMode.Aes256Gcm,
                EnableAbr = false,
                PingIntervalMs = 600000,
            });
        client.Connect(TimeSpan.FromSeconds(5));
        Assert.True(client.Connected);
        Assert.True(client.IsEncrypted);
        Assert.Equal(1, host.ActiveSessionCount);
    }

    // ------------------------------------------------------------------
    // Major 2: control fragmentation threshold at the GCM plaintext limit
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(SessionSecurityMode.HmacAuthOnly)]
    [InlineData(SessionSecurityMode.Aes256Gcm)]
    public void ControlFragmentation_GcmBoundary_1384To1400_FragmentAndReassembleExactly(SessionSecurityMode mode)
    {
        var shape1384 = MakeCursorShape(1384 - 19, 11);
        var shape1385 = MakeCursorShape(1385 - 19, 12);
        var shape1387 = MakeCursorShape(19 * 18 * 4, 13); // 19x18 32-bpp color cursor
        var shape1400 = MakeCursorShape(1400 - 19, 14);
        Assert.Equal(1384, shape1384.EncodedSize);
        Assert.Equal(1385, shape1385.EncodedSize);
        Assert.Equal(1387, shape1387.EncodedSize);
        Assert.Equal(1400, shape1400.EncodedSize);

        Assert.False(ControlFragmentation.RequiresFragmentation(shape1384));
        Assert.True(ControlFragmentation.RequiresFragmentation(shape1385));
        Assert.True(ControlFragmentation.RequiresFragmentation(shape1387));
        Assert.True(ControlFragmentation.RequiresFragmentation(shape1400));
        Assert.Equal(350115, ControlFragmentation.MaxFragmentTotalBytes);

        using var source = new FakeVideoCaptureSource();
        using var host = new NativeStreamHost(source, new NullInjector(), udpPort: 0);
        byte[] key = mode == SessionSecurityMode.Aes256Gcm ? HostKey : HostKey.AsSpan(0, 16).ToArray();
        host.RegisterSession(SessionId, key, new HostSessionOptions { SecurityMode = mode });

        var received = new List<CursorShapeMessage>();
        var gate = new object();
        using var client = new NativeStreamViewerClient(
            Loopback(host.Port), SessionId, key,
            new ViewerClientOptions
            {
                Width = 640,
                Height = 360,
                Fps = 60,
                TargetBitrateKbps = 8000,
                SecurityMode = mode,
                EnableAbr = false,
                PingIntervalMs = 600000,
            });
        client.OnCursorShape = shape =>
        {
            lock (gate)
                received.Add(shape);
        };
        client.Connect(TimeSpan.FromSeconds(5));
        Assert.True(client.Connected);

        var cases = new (CursorShapeMessage Shape, bool ExpectFragments)[]
        {
            (shape1384, false),
            (shape1385, true),
            (shape1387, true),
            (shape1400, true),
        };
        foreach ((CursorShapeMessage shape, bool expectFragments) in cases)
        {
            int before;
            lock (gate)
                before = received.Count;
            long fragmentsBefore = client.FragmentMessagesReceived;
            source.EmitCursorShape(shape);
            WaitUntil(() =>
            {
                lock (gate)
                    return received.Count > before;
            }, 3000, $"{mode} cursor shape ({shape.EncodedSize} B) was not reassembled.");
            long fragmentsAfter = client.FragmentMessagesReceived;
            Assert.Equal(expectFragments, fragmentsAfter > fragmentsBefore);
            CursorShapeMessage got;
            lock (gate)
                got = received[before];
            Assert.Equal(shape.EncodedSize, got.EncodedSize);
            Assert.Equal(shape.CursorHash, got.CursorHash);
            Assert.Equal(shape.Width, got.Width);
            Assert.Equal(shape.Height, got.Height);
            Assert.Equal(shape.Format, got.Format);
            Assert.Equal(shape.Visible, got.Visible);
            Assert.Equal(shape.PixelData, got.PixelData);
        }
        Assert.Equal(0, host.Transport.HandlerErrors);
        Assert.Equal(0, client.RejectedControlMessages);
    }

    private static CursorShapeMessage MakeCursorShape(int pixelBytes, int seed)
    {
        return new CursorShapeMessage
        {
            CursorHash = unchecked((uint)(0xC0DE0000 + seed)),
            Width = 19,
            Height = 18,
            HotspotX = 3,
            HotspotY = -2,
            Format = CursorFormat.Color,
            Visible = true,
            PixelData = MakePayload(pixelBytes, seed),
        };
    }

    // ------------------------------------------------------------------
    // Major 3 + 4 + Minor 7: ABR ordering, concurrency, bitrate bounds, idle guards
    // ------------------------------------------------------------------

    private static AbrSample Sample(long nowMs, long rttUs, long completed, long dropped, long shards, long recovered, long underruns)
        => new AbrSample
        {
            NowMs = nowMs,
            RttUs = rttUs,
            CompletedFrames = completed,
            DroppedFrames = dropped,
            TotalVideoShards = shards,
            RecoveredFecShards = recovered,
            AudioUnderruns = underruns,
        };

    [Fact]
    public void Abr_StaleNowMs_AndRegressedCounters_AreIgnoredNotAmplified()
    {
        var options = new AdaptiveBitrateOptions { MinBitrateKbps = 1000, MaxBitrateKbps = 20000 };
        var controller = new AdaptiveBitrateController(8000, options);

        // Baseline (previous = completed 100, dropped 1, shards 1000, rtt 20 ms).
        AbrDecision baseline = controller.Observe(Sample(1000, 20_000, 100, 1, 1000, 0, 0));
        Assert.Equal(8000, baseline.TargetBitrateKbps);

        // A genuinely newer sample with one real dropped frame triggers a single decrease.
        AbrDecision realDrop = controller.Observe(Sample(1100, 20_000, 110, 2, 1100, 0, 0));
        Assert.True(realDrop.Congested);
        Assert.Equal(AbrAction.Decrease, realDrop.Action);
        Assert.Equal(5760, realDrop.TargetBitrateKbps);
        Assert.Equal(1, realDrop.WindowDroppedFrames);

        // Older NowMs must be ignored completely, even with dramatic drop counts.
        AbrDecision stale = controller.Observe(Sample(1050, 20_000, 110, 99, 1100, 0, 0));
        Assert.False(stale.Congested);
        Assert.Equal(AbrAction.None, stale.Action);
        Assert.False(stale.ShouldSendFeedback);
        Assert.Equal(5760, stale.TargetBitrateKbps);
        Assert.Equal(0, stale.WindowDroppedFrames);

        // Newer NowMs but regressed cumulative counters: deltas must be zero, never amplified.
        AbrDecision regressed = controller.Observe(Sample(1200, 20_000, 110, 1, 1100, 0, 0));
        Assert.False(regressed.Congested);
        Assert.Equal(AbrAction.None, regressed.Action);
        Assert.Equal(0, regressed.WindowDroppedFrames);
        Assert.Equal(0, regressed.WindowCompletedFrames);
        Assert.Equal(0, regressed.WindowTotalShards);
        Assert.Equal(5760, regressed.TargetBitrateKbps);

        // The regressed sample was ignored, so the previous cumulative dropped baseline is still 2:
        // dropped=2 again is not a new loss; dropped=3 counts exactly one new drop.
        AbrDecision sameTotal = controller.Observe(Sample(1300, 20_000, 110, 2, 1100, 0, 0));
        Assert.Equal(0, sameTotal.WindowDroppedFrames);
        Assert.False(sameTotal.Congested);
        AbrDecision next = controller.Observe(Sample(1400, 20_000, 110, 3, 1100, 0, 0));
        Assert.Equal(1, next.WindowDroppedFrames);
        Assert.True(next.Congested);
    }

    [Fact]
    public async Task Abr_ConcurrentOutOfOrderSamples_AreSerialized_NoFalseDropsOrFalseDecreases()
    {
        var options = new AdaptiveBitrateOptions
        {
            MinBitrateKbps = 1000,
            MaxBitrateKbps = 20000,
            DecreaseCooldownMs = 100_000, // isolate drop accounting from repeated backoff
            StableHoldMs = 1_000_000,     // no upward probes during this drop-accounting stress
        };
        var controller = new AdaptiveBitrateController(8000, options);

        // Baseline: cumulative dropped=1, completed=100, shards=1000 at t=0.
        controller.Observe(Sample(0, 20_000, 100, 1, 1000, 0, 0));

        int congestedObservations = 0;
        int decreases = 0;
        var tasks = new List<Task>();
        for (int worker = 0; worker < 8; worker++)
        {
            int localWorker = worker;
            tasks.Add(Task.Run(() =>
            {
                var rng = new Random(20261219 + localWorker * 97);
                var samples = new List<AbrSample>(2500);
                for (int i = 0; i < 2500; i++)
                {
                    long t = 1000 + i * 4 + localWorker;
                    // Exactly one real drop occurs at t >= 10000: cumulative dropped steps 1 -> 2 and stays.
                    long dropped = t >= 10000 ? 2 : 1;
                    long completed = 100 + t / 10;
                    long shards = 1000 + t;
                    samples.Add(Sample(t, 20_000, completed, dropped, shards, 0, 0));
                }
                // Shuffle deliberately so stale snapshots arrive after newer ones.
                for (int i = samples.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (samples[i], samples[j]) = (samples[j], samples[i]);
                }
                foreach (AbrSample sample in samples)
                {
                    AbrDecision d = controller.Observe(in sample);
                    if (d.WindowDroppedFrames > 0 || d.Congested)
                        Interlocked.Increment(ref congestedObservations);
                    if (d.Action == AbrAction.Decrease)
                        Interlocked.Increment(ref decreases);
                }
            }));
        }
        await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref congestedObservations));
        Assert.Equal(1, Volatile.Read(ref decreases));
        Assert.Equal(5760, controller.TargetBitrateKbps); // floor(8000 * 0.72), decreased exactly once
    }

    [Fact]
    public void Abr_SixtySecondsIdle_NoFramesOrZeroRtt_NoFeedbackAndTargetUnchanged()
    {
        // Case 1: zero video frames/shards for 60 s (even with a healthy RTT).
        var noFrames = new AdaptiveBitrateController(8000, new AdaptiveBitrateOptions { MinBitrateKbps = 1000, MaxBitrateKbps = 20000 });
        int feedback = 0;
        for (long t = 0; t <= 60_000; t += 100)
        {
            AbrDecision d = noFrames.Observe(Sample(t, 20_000, 0, 0, 0, 0, 0));
            if (d.ShouldSendFeedback)
                feedback++;
            if (d.Action != AbrAction.None)
                feedback++;
            Assert.Equal(8000, d.TargetBitrateKbps);
        }
        Assert.Equal(0, feedback);
        Assert.Equal(8000, noFrames.TargetBitrateKbps);
        Assert.Equal(8000, noFrames.LastSuggestedBitrateKbps);

        // Case 2: media activity every tick but RTT is stuck at 0 (no valid RTT baseline).
        var zeroRtt = new AdaptiveBitrateController(8000, new AdaptiveBitrateOptions { MinBitrateKbps = 1000, MaxBitrateKbps = 20000 });
        feedback = 0;
        long completed = 0;
        long shards = 0;
        for (long t = 0; t <= 60_000; t += 100)
        {
            completed += 6;
            shards += 100;
            AbrDecision d = zeroRtt.Observe(Sample(t, 0, completed, 0, shards, 0, 0));
            if (d.ShouldSendFeedback)
                feedback++;
            if (d.Action != AbrAction.None)
                feedback++;
            Assert.Equal(8000, d.TargetBitrateKbps);
        }
        Assert.Equal(0, feedback);
        Assert.Equal(8000, zeroRtt.TargetBitrateKbps);
        Assert.Equal(8000, zeroRtt.LastSuggestedBitrateKbps);
    }

    [Theory]
    [InlineData(500_000, 500)]
    [InlineData(20_000_000, 20000)]
    [InlineData(50_000_000, 50000)]
    public void Viewer_NegotiatedBitrate500To50000_IsPreservedByAbrBounds(int sourceBps, int expectedKbps)
    {
        using var source = new FakeVideoCaptureSource(sourceBps);
        using var host = new NativeStreamHost(source, new NullInjector(), udpPort: 0);
        host.RegisterSession(SessionId, HostKey, new HostSessionOptions());
        using var client = new NativeStreamViewerClient(
            Loopback(host.Port), SessionId, HostKey,
            new ViewerClientOptions
            {
                Width = 640,
                Height = 360,
                Fps = 60,
                TargetBitrateKbps = 8000,
                EnableAbr = true,
                MinBitrateKbps = 1000,
                MaxBitrateKbps = 20000,
                AbrIntervalMs = 600000,
                PingIntervalMs = 600000,
            });
        client.Connect(TimeSpan.FromSeconds(5));
        Assert.True(client.Connected);
        Assert.Equal((uint)expectedKbps, client.NegotiatedBitrateKbps);
        Assert.Equal(expectedKbps, client.CurrentTargetBitrateKbps);
        Assert.Equal(expectedKbps, client.GetStats().CurrentTargetBitrateKbps);

        FieldInfo abrField = typeof(NativeStreamViewerClient).GetField("_abr", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var abr = (AdaptiveBitrateController)abrField.GetValue(client)!;
        Assert.Equal(Math.Min(1000, expectedKbps), abr.Options.MinBitrateKbps);
        Assert.Equal(Math.Max(20000, expectedKbps), abr.Options.MaxBitrateKbps);
        Assert.Equal(expectedKbps, abr.TargetBitrateKbps);
    }

    [Fact]
    public void Viewer_ConcurrentSampleAdaptiveBitrate_CleanTelemetry_NoDecreaseOrDeadlock()
    {
        using var source = new FakeVideoCaptureSource();
        using var host = new NativeStreamHost(source, new NullInjector(), udpPort: 0);
        host.RegisterSession(SessionId, HostKey, new HostSessionOptions());
        using var client = new NativeStreamViewerClient(
            Loopback(host.Port), SessionId, HostKey,
            new ViewerClientOptions
            {
                Width = 640,
                Height = 360,
                Fps = 60,
                TargetBitrateKbps = 8000,
                EnableAbr = true,
                MinBitrateKbps = 1000,
                MaxBitrateKbps = 20000,
                AbrIntervalMs = 600000,
                PingIntervalMs = 600000,
            });
        client.Connect(TimeSpan.FromSeconds(5));
        Assert.True(client.Connected);

        // Seed clean cumulative telemetry (no drops, healthy RTT) via the same fields the receive thread owns.
        SetPrivateField(client, "_lastRttUs", 15_000L);
        SetPrivateField(client, "_completedFrames", 500L);
        SetPrivateField(client, "_totalVideoShards", 5000L);
        SetPrivateField(client, "_droppedFrames", 0L);

        MethodInfo sampleMethod = typeof(NativeStreamViewerClient).GetMethod("SampleAdaptiveBitrate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var errors = new List<Exception>();
        var threads = new List<Thread>();
        for (int i = 0; i < 8; i++)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    for (int j = 0; j < 250; j++)
                        sampleMethod.Invoke(client, null);
                }
                catch (Exception ex)
                {
                    lock (errors)
                        errors.Add(ex);
                }
            })
            {
                IsBackground = true,
                Name = $"AbrStress-{i}",
            };
            thread.Start();
            threads.Add(thread);
        }
        foreach (Thread thread in threads)
            Assert.True(thread.Join(15_000), "Concurrent SampleAdaptiveBitrate calls deadlocked.");

        Assert.Empty(errors);
        Assert.True(client.CurrentTargetBitrateKbps >= 8000, $"Clean concurrent samples decreased bitrate to {client.CurrentTargetBitrateKbps} kbps.");
        Assert.True(client.CurrentTargetBitrateKbps <= 20000);
        Assert.True(client.GetStats().CurrentTargetBitrateKbps >= 8000);
    }

    private static void SetPrivateField(object target, string name, object value)
    {
        FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field {name} not found on {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    // ------------------------------------------------------------------
    // Minor 6: bare HMAC paths reject the Encrypted flag
    // ------------------------------------------------------------------

    [Fact]
    public void BareHmac_RejectsEncryptedFlag_OnWriteAndVerify()
    {
        byte[] payload = MakePayload(64, 21);
        var header = new PacketHeader
        {
            Channel = StreamChannel.Control,
            Flags = PacketFlags.Encrypted,
            SessionId = SessionId,
            Sequence = 1,
            TimestampUs = 1234,
        };
        byte[] packet = new byte[PacketCodec.MaxPacketSize];

        // Raw key writer refuses to create an Encrypted-flagged HMAC packet.
        Assert.Throws<ArgumentException>(() => PacketCodec.WritePacket(packet, in header, payload, SessionKey));

        // Forge a structurally valid packet whose HMAC is correct but that carries PacketFlags.Encrypted.
        WriteForgedHmacPacket(packet, in header, payload, SessionKey, includeEncryptedFlag: true);
        int length = PacketCodec.HeaderSize + payload.Length;
        byte[] forged = packet.AsSpan(0, length).ToArray();

        // Raw key verification (both overloads) and PacketAuthContext must reject the hybrid packet.
        Assert.False(PacketCodec.TryVerify(forged.AsSpan().ToArray(), SessionKey, out _));
        Assert.False(PacketCodec.TryVerify(forged.AsSpan().ToArray(), SessionKey, out _, out _));
        using (var hmacContext = new PacketAuthContext(SessionKey))
        {
            Assert.False(hmacContext.TryVerify(forged.AsSpan().ToArray(), out _, out _));
            Assert.False(hmacContext.TryVerify((ReadOnlySpan<byte>)forged, out _, out _));
        }

        // Control: the identical packet without the Encrypted flag verifies.
        WriteForgedHmacPacket(packet, in header, payload, SessionKey, includeEncryptedFlag: false);
        byte[] honest = packet.AsSpan(0, length).ToArray();
        Assert.True(PacketCodec.TryVerify(honest.AsSpan(), SessionKey, out PacketHeader verified, out ReadOnlySpan<byte> verifiedPayload));
        Assert.Equal(StreamChannel.Control, verified.Channel);
        Assert.Equal(SessionId, verified.SessionId);
        Assert.Equal(payload, verifiedPayload.ToArray());
    }

    private static void WriteForgedHmacPacket(Span<byte> packet, in PacketHeader header, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> key, bool includeEncryptedFlag)
    {
        packet[0] = PacketCodec.Magic0;
        packet[1] = PacketCodec.Magic1;
        packet[2] = PacketCodec.CurrentVersion;
        packet[3] = (byte)header.Channel;
        packet[4] = includeEncryptedFlag ? PacketFlags.Encrypted : (byte)0;
        packet[5] = header.Reserved;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.Slice(6, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(8, 4), header.SessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(12, 4), header.Sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(16, 4), header.TimestampUs);
        payload.CopyTo(packet.Slice(PacketCodec.HeaderSize));
        Span<byte> tag = stackalloc byte[PacketHeader.AuthTagSize];
        PacketCodec.ComputeAuthTag(packet.Slice(0, PacketHeader.MacPrefixSize), payload, key, tag);
        tag.CopyTo(packet.Slice(PacketHeader.MacPrefixSize, PacketHeader.AuthTagSize));
    }

    // ------------------------------------------------------------------
    // Minor 8 + 9: audio capability precision, codec-consistent broadcast, safe capture callback
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(AudioCodec.Pcm16)]
    [InlineData(AudioCodec.ImaAdpcm)]
    public void Host_AudioCapabilities_AdvertiseOnlyTheActualCaptureCodec(AudioCodec codec)
    {
        using var video = new FakeVideoCaptureSource();
        using var audio = new FakeAudioCaptureSource(codec);
        using var host = new NativeStreamHost(video, new NullInjector(), udpPort: 0, options: null, audioCaptureSource: audio);
        host.RegisterSession(SessionId, HostKey, new HostSessionOptions { AudioCodec = codec });

        using var raw = new RawSessionClient(host.Port, SessionId, HostKey);
        Assert.True(raw.SendHello());
        Assert.True(raw.HelloAckEvent.Wait(3000), "No HelloAck from host with audio.");
        var caps = (NativeHostCapabilities)raw.HelloAck!.Capabilities;
        Assert.Equal(codec == AudioCodec.Pcm16, caps.HasFlag(NativeHostCapabilities.AudioPcm16));
        Assert.Equal(codec == AudioCodec.ImaAdpcm, caps.HasFlag(NativeHostCapabilities.AudioImaAdpcm));
    }

    [Fact]
    public void Host_AudioBroadcast_OnlyDeliversToSessionsWithMatchingNegotiatedCodec()
    {
        using var video = new FakeVideoCaptureSource();
        using var audio = new FakeAudioCaptureSource(AudioCodec.Pcm16);
        using var host = new NativeStreamHost(video, new NullInjector(), udpPort: 0, options: null, audioCaptureSource: audio);

        uint sessionA = SessionId;
        uint sessionB = SessionId + 1;
        byte[] keyA = HostKey;
        byte[] keyB = RotateKey(HostKey, 0x77);
        host.RegisterSession(sessionA, keyA, new HostSessionOptions { AudioCodec = AudioCodec.Pcm16 });
        host.RegisterSession(sessionB, keyB, new HostSessionOptions { AudioCodec = AudioCodec.ImaAdpcm });

        using var clientA = new RawSessionClient(host.Port, sessionA, keyA);
        using var clientB = new RawSessionClient(host.Port, sessionB, keyB);
        Assert.True(clientA.SendHello());
        Assert.True(clientB.SendHello());
        Assert.True(clientA.HelloAckEvent.Wait(3000), "No HelloAck for PCM16 session.");
        Assert.True(clientB.HelloAckEvent.Wait(3000), "No HelloAck for mismatch-codec session.");
        Assert.Equal(2, host.ActiveSessionCount);

        byte[] pcmFrame = MakePayload(960, 31); // 5 ms 48 kHz stereo PCM16
        audio.Emit(pcmFrame, AudioCodec.Pcm16, 48000, 2, 5);
        WaitUntil(() => clientA.AudioPackets >= 1, 3000, "PCM16 session did not receive the Ch3 audio frame.");
        Thread.Sleep(80);
        Assert.Equal(1, clientA.AudioPackets);
        Assert.Equal(0, clientB.AudioPackets);
        Assert.Equal(1, host.AudioFramesSent);
        Assert.Equal(0, host.AudioFramesDropped);
    }

    [Fact]
    public void Host_OversizeAudioFrame_IsDroppedWithoutThrowing_AndValidGcmLimitFrameSends()
    {
        using var video = new FakeVideoCaptureSource();
        using var audio = new FakeAudioCaptureSource(AudioCodec.Pcm16);
        using var host = new NativeStreamHost(video, new NullInjector(), udpPort: 0, options: null, audioCaptureSource: audio);
        host.RegisterSession(SessionId, HostKey, new HostSessionOptions
        {
            AudioCodec = AudioCodec.Pcm16,
            SecurityMode = SessionSecurityMode.Aes256Gcm,
        });

        using var client = new RawSessionClient(host.Port, SessionId, HostKey, SessionSecurityMode.Aes256Gcm);
        Assert.True(client.SendHello());
        Assert.True(client.HelloAckEvent.Wait(3000), "No HelloAck for GCM audio session.");
        Assert.Equal(1, host.ActiveSessionCount);

        Assert.Equal(1373, NativeStreamHost.MaxAudioCapturePayloadBytes);
        Assert.Equal(1373, PacketCodec.MaxEncryptedPayloadLength - AudioPacket.HeaderSize);

        // 1374..1389-byte frames used to overflow the GCM plaintext budget inside BroadcastAudio
        // and escape into the capture callback. They must now be dropped cleanly without throwing.
        foreach (int oversize in new[] { 1374, AudioPacket.MaxPayloadBytes, 4096 })
        {
            long droppedBefore = host.AudioFramesDropped;
            Exception? escaped = Record.Exception(() => audio.Emit(MakePayload(oversize, 41), AudioCodec.Pcm16, 48000, 2, 5));
            Assert.Null(escaped);
            Assert.Equal(droppedBefore + 1, host.AudioFramesDropped);
            Assert.Equal(0, host.AudioFramesSent);
        }

        // Exactly 1373 payload bytes serialize to 1384 wire bytes (the GCM plaintext maximum) and send.
        long capturedBefore = host.AudioFramesCaptured;
        long droppedBeforeValid = host.AudioFramesDropped;
        byte[] maxValid = MakePayload(NativeStreamHost.MaxAudioCapturePayloadBytes, 42);
        Assert.Null(Record.Exception(() => audio.Emit(maxValid, AudioCodec.Pcm16, 48000, 2, 5)));
        Assert.Equal(capturedBefore + 1, host.AudioFramesCaptured);
        Assert.Equal(droppedBeforeValid, host.AudioFramesDropped);
        Assert.Equal(1, host.AudioFramesSent);
        Assert.Equal(AudioCodec.Pcm16, host.CapturedAudioCodec);
        WaitUntil(() => client.AudioPackets >= 1, 3000, "GCM session did not receive the 1373-byte audio payload frame.");
        Assert.Equal(1, client.AudioPackets);
    }
}
