using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

[Trait("Category", "HardwareGpu")]
public sealed class NativeStreamHostTests
{
    private readonly ITestOutputHelper _output;

    public NativeStreamHostTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x4B, 0x45, 0x59, 0x2D, 0x30, 0x33, 0x21,
        0x5A, 0xA5, 0x3C, 0xC3, 0x69, 0x96, 0x0F, 0xF0, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF1, 0xDE,
    };

    private const uint SessionId = 0x45503033; // "EP03"

    private static string F(double value, string format = "F1") => value.ToString(format, CultureInfo.InvariantCulture);

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0)
            return 0;
        int rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Length) - 1;
        rank = Math.Clamp(rank, 0, sorted.Length - 1);
        return sorted[rank];
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds >= timeoutMs)
                throw new Xunit.Sdk.XunitException($"{message} (timed out after {timeoutMs} ms)");
            Thread.Sleep(1);
        }
    }

    private static List<int> H264NalTypes(byte[] annexB)
    {
        var types = new List<int>();
        for (int i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 1)
            {
                int payload = i + 3;
                if (payload < annexB.Length)
                    types.Add(annexB[payload] & 0x1F);
                i = payload;
            }
        }
        return types;
    }

    private static void AssertAnnexBKeyFrameHasSpsPpsIdr(byte[] data)
    {
        Assert.True(data.Length > 16);
        Assert.Equal(0, data[0]);
        Assert.Equal(0, data[1]);
        Assert.Equal(0, data[2]);
        Assert.Equal(1, data[3]);
        List<int> types = H264NalTypes(data);
        int sps = types.IndexOf(7);
        int pps = types.IndexOf(8);
        int idr = types.IndexOf(5);
        Assert.True(sps >= 0, $"SPS (type 7) missing; NAL types: {string.Join(',', types)}");
        Assert.True(pps > sps, $"PPS (type 8) must follow SPS; NAL types: {string.Join(',', types)}");
        Assert.True(idr > pps, $"IDR (type 5) must follow PPS; NAL types: {string.Join(',', types)}");
    }

    // ------------------------------------------------------------------
    // Test client over real UDP transport
    // ------------------------------------------------------------------

    private sealed class FrameRecord
    {
        public uint FrameId;
        public VideoFrameFlags Flags;
        public uint TimestampUs;
        public byte[] Data = Array.Empty<byte>();
        public long ReceivedTicks;
        public bool IsKeyFrame => (Flags & VideoFrameFlags.KeyFrame) != 0;
        public bool IsHevc => (Flags & VideoFrameFlags.Hevc) != 0;
    }

    private sealed class StreamTestClient : IDisposable
    {
        private readonly long _originTicks = Stopwatch.GetTimestamp();
        private readonly object _gate = new object();
        private readonly List<FrameRecord> _frames = new List<FrameRecord>();
        private readonly List<CursorPosMessage> _cursorPositions = new List<CursorPosMessage>();
        private readonly List<CursorShapeMessage> _cursorShapes = new List<CursorShapeMessage>();
        private readonly List<HelloAckMessage> _helloAcks = new List<HelloAckMessage>();
        private readonly List<PongMessage> _pongs = new List<PongMessage>();
        private long _framesDropped;
        private long _rejectedVideoShards;
        private long _rejectedControl;
        private long _fragmentMessages;
        private long _lastFrameTicks;
        private long _lastCursorShapeTicks;

        public StreamTestClient(int port, uint sessionId, byte[] key)
        {
            Reassembler = new VideoFrameReassembler(
                maxActiveFrames: 3,
                frameMaxAgeMs: 100,
                maxFrameBytes: VideoShardCodec.MaxFrameBytes);
            Reassembler.OnFrameCompleted = OnFrameCompleted;
            Reassembler.OnFrameDropped = (_, _) => Interlocked.Increment(ref _framesDropped);
            Controls = new ControlReassembler(maxInFlight: 8, maxAgeMs: 5000);
            Transport = UdpStreamTransport.CreateClient(new IPEndPoint(IPAddress.Loopback, port), sessionId, key);
            Transport.PacketHandler = OnPacket;
        }

        public UdpStreamTransport Transport { get; }
        public VideoFrameReassembler Reassembler { get; }
        public ControlReassembler Controls { get; }
        public ManualResetEventSlim HelloAckEvent { get; } = new ManualResetEventSlim(false);
        public ManualResetEventSlim PongEvent { get; } = new ManualResetEventSlim(false);
        public ManualResetEventSlim CursorPosEvent { get; } = new ManualResetEventSlim(false);
        public ManualResetEventSlim CursorShapeEvent { get; } = new ManualResetEventSlim(false);
        public ManualResetEventSlim FrameEvent { get; } = new ManualResetEventSlim(false);

        public long LastHelloAckTicks { get; private set; }
        public HelloAckMessage? LastHelloAck { get; private set; }
        public long LastPongTicks { get; private set; }
        public PongMessage? LastPong { get; private set; }
        public long FramesDropped => Interlocked.Read(ref _framesDropped);
        public long RejectedVideoShards => Interlocked.Read(ref _rejectedVideoShards);
        public long RejectedControl => Interlocked.Read(ref _rejectedControl);
        public long FragmentMessagesReceived => Interlocked.Read(ref _fragmentMessages);
        public long LastCursorShapeTicks => Interlocked.Read(ref _lastCursorShapeTicks);

        public int FrameCount
        {
            get { lock (_gate) return _frames.Count; }
        }

        public int CursorPosCount
        {
            get { lock (_gate) return _cursorPositions.Count; }
        }

        public int CursorShapeCount
        {
            get { lock (_gate) return _cursorShapes.Count; }
        }

        public int HelloAckCount
        {
            get { lock (_gate) return _helloAcks.Count; }
        }

        public int PongCount
        {
            get { lock (_gate) return _pongs.Count; }
        }

        public FrameRecord[] GetFrames()
        {
            lock (_gate) return _frames.ToArray();
        }

        public CursorShapeMessage[] GetCursorShapes()
        {
            lock (_gate) return _cursorShapes.ToArray();
        }

        public CursorPosMessage[] GetCursorPositions()
        {
            lock (_gate) return _cursorPositions.ToArray();
        }

        public HelloAckMessage[] GetHelloAcks()
        {
            lock (_gate) return _helloAcks.ToArray();
        }

        public PongMessage[] GetPongs()
        {
            lock (_gate) return _pongs.ToArray();
        }

        private long NowMs()
        {
            long delta = Stopwatch.GetTimestamp() - _originTicks;
            if (delta <= 0)
                return 0;
            long frequency = Stopwatch.Frequency;
            return (delta / frequency) * 1000L + ((delta % frequency) * 1000L) / frequency;
        }

        private void OnFrameCompleted(ReassembledVideoFrame frame)
        {
            long receivedTicks = Stopwatch.GetTimestamp();
            var record = new FrameRecord
            {
                FrameId = frame.FrameId,
                Flags = frame.Flags,
                TimestampUs = frame.CodecTimestampUs,
                Data = frame.ToArray(),
                ReceivedTicks = receivedTicks,
            };
            lock (_gate)
            {
                _frames.Add(record);
                Interlocked.Exchange(ref _lastFrameTicks, receivedTicks);
            }
            FrameEvent.Set();
        }

        private void OnPacket(in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port)
        {
            if (header.Channel == StreamChannel.Control)
            {
                if (!ControlCodec.TryDeserialize(payload, out ControlMessage? message) || message is null)
                {
                    Interlocked.Increment(ref _rejectedControl);
                    return;
                }
                switch (message)
                {
                    case HelloAckMessage ack:
                    {
                        long ticks = Stopwatch.GetTimestamp();
                        lock (_gate)
                        {
                            _helloAcks.Add(ack);
                            LastHelloAck = ack;
                            LastHelloAckTicks = ticks;
                        }
                        HelloAckEvent.Set();
                        break;
                    }
                    case PongMessage pong:
                    {
                        long ticks = Stopwatch.GetTimestamp();
                        lock (_gate)
                        {
                            _pongs.Add(pong);
                            LastPong = pong;
                            LastPongTicks = ticks;
                        }
                        PongEvent.Set();
                        break;
                    }
                    case CursorPosMessage position:
                        lock (_gate) _cursorPositions.Add(position);
                        CursorPosEvent.Set();
                        break;
                    case CursorShapeMessage shape:
                    {
                        long ticks = Stopwatch.GetTimestamp();
                        lock (_gate)
                        {
                            _cursorShapes.Add(shape);
                            Interlocked.Exchange(ref _lastCursorShapeTicks, ticks);
                        }
                        CursorShapeEvent.Set();
                        break;
                    }
                    case FragmentMessage fragment:
                        Interlocked.Increment(ref _fragmentMessages);
                        if (Controls.TryAdd(fragment, NowMs(), out ControlMessage? assembled))
                        {
                            if (assembled is CursorShapeMessage assembledShape)
                            {
                                long ticks = Stopwatch.GetTimestamp();
                                lock (_gate)
                                {
                                    _cursorShapes.Add(assembledShape);
                                    Interlocked.Exchange(ref _lastCursorShapeTicks, ticks);
                                }
                                CursorShapeEvent.Set();
                            }
                        }
                        break;
                    default:
                        break;
                }
            }
            else if (header.Channel == StreamChannel.Video)
            {
                if (!VideoShardCodec.TryRead(payload, out VideoShardHeader shardHeader, out ReadOnlySpan<byte> shardData))
                {
                    Interlocked.Increment(ref _rejectedVideoShards);
                    return;
                }
                if (!Reassembler.AddShard(in shardHeader, shardData, NowMs()))
                    Interlocked.Increment(ref _rejectedVideoShards);
            }
        }

        public void Dispose()
        {
            Transport.Dispose();
            Reassembler.Dispose();
            Controls.Clear();
            HelloAckEvent.Dispose();
            PongEvent.Dispose();
            CursorPosEvent.Dispose();
            CursorShapeEvent.Dispose();
            FrameEvent.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Mock input injector
    // ------------------------------------------------------------------

    private struct RecordedInput
    {
        public InputEvent Event;
        public long Ticks;
    }

    private sealed class MockHostInputInjector : IHostInputInjector
    {
        private readonly object _gate = new object();
        private readonly List<RecordedInput> _recorded = new List<RecordedInput>();
        private readonly HashSet<ushort> _heldKeys = new HashSet<ushort>();
        private byte _heldMouseButtons;
        private long _injectCalls;
        private long _releaseAllCalls;

        public long InjectCalls
        {
            get { lock (_gate) return _injectCalls; }
        }

        public long ReleaseAllCalls
        {
            get { lock (_gate) return _releaseAllCalls; }
        }

        public int RecordedCount
        {
            get { lock (_gate) return _recorded.Count; }
        }

        public int HeldInputCount
        {
            get
            {
                lock (_gate)
                {
                    int count = _heldKeys.Count;
                    for (int b = 0; b < 5; b++)
                    {
                        if ((_heldMouseButtons & (1 << b)) != 0)
                            count++;
                    }
                    return count;
                }
            }
        }

        public bool Inject(ReadOnlySpan<InputEvent> events)
        {
            lock (_gate)
            {
                _injectCalls++;
                long now = Stopwatch.GetTimestamp();
                for (int i = 0; i < events.Length; i++)
                {
                    InputEvent ev = events[i];
                    _recorded.Add(new RecordedInput { Event = ev, Ticks = now });
                    ApplyLocked(in ev);
                }
                return true;
            }
        }

        private void ApplyLocked(in InputEvent ev)
        {
            switch (ev.Type)
            {
                case InputEventType.Key:
                {
                    ushort packed = InputKeyCode.Pack(ev.ScanCode, ev.Extended);
                    if (ev.Down)
                        _heldKeys.Add(packed);
                    else
                        _heldKeys.Remove(packed);
                    break;
                }
                case InputEventType.MouseButton:
                {
                    byte bit = (byte)(1 << ev.Button);
                    if (ev.Down)
                        _heldMouseButtons |= bit;
                    else
                        _heldMouseButtons &= (byte)~bit;
                    break;
                }
                case InputEventType.ReleaseAll:
                    _heldKeys.Clear();
                    _heldMouseButtons = 0;
                    break;
            }
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                _releaseAllCalls++;
                _heldKeys.Clear();
                _heldMouseButtons = 0;
            }
        }

        public RecordedInput GetRecorded(int index)
        {
            lock (_gate) return _recorded[index];
        }

        public RecordedInput[] SnapshotRecorded()
        {
            lock (_gate) return _recorded.ToArray();
        }

        public RecordedInput[] SnapshotRange(int index, int count)
        {
            lock (_gate) return _recorded.GetRange(index, count).ToArray();
        }

        public void ResetRecorded()
        {
            lock (_gate) _recorded.Clear();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _heldKeys.Clear();
                _heldMouseButtons = 0;
            }
        }
    }

    private static HelloMessage BuildHello(ushort protocolVersion = NativeStreamHost.ProtocolVersion) => new HelloMessage
    {
        ProtocolVersion = protocolVersion,
        Capabilities = 0,
        Width = 1920,
        Height = 1080,
        Fps = 60,
        TargetBitrateKbps = 8000,
    };

    private static void SendHello(StreamTestClient client, HelloMessage hello)
    {
        Assert.True(client.Transport.Send(StreamChannel.Control, hello.Serialize()));
    }

    // ------------------------------------------------------------------
    // Tests
    // ------------------------------------------------------------------

    [Fact]
    public void Hello_InvalidVersionRejected_ThenValidHandshakeReportsCapabilities_AndRealGpuFramesStreamByteExact()
    {
        using var source = new OffscreenCaptureSource(new OffscreenPatternOptions
        {
            Width = 1920,
            Height = 1080,
            Fps = 60,
            Bitrate = 8_000_000,
            Codec = VideoCodecKind.H264,
        });
        using var host = new NativeStreamHost(source, new MockHostInputInjector(), udpPort: 0);
        var originals = new ConcurrentDictionary<uint, (byte[] Data, bool IsKey, bool IsHevc, uint TimestampUs)>();
        host.FrameEncodedObserver = (ReadOnlySpan<byte> data, bool isKeyFrame, bool isHevc, uint timestampUs, uint frameId, double encodeLatencyMs) =>
        {
            originals[frameId] = (data.ToArray(), isKeyFrame, isHevc, timestampUs);
        };
        host.RegisterSession(SessionId, SessionKey, new HostSessionOptions());
        host.Start();

        using var client = new StreamTestClient(host.Port, SessionId, SessionKey);

        // 1) Unsupported protocol version must be rejected with a HelloAck status and no activation.
        client.HelloAckEvent.Reset();
        long invalidSendTicks = Stopwatch.GetTimestamp();
        SendHello(client, BuildHello(protocolVersion: 2));
        Assert.True(client.HelloAckEvent.Wait(3000), "No HelloAck for unsupported protocol version.");
        HelloAckMessage invalidAck = client.LastHelloAck!;
        Assert.Equal((byte)HelloAckStatus.UnsupportedProtocolVersion, invalidAck.Status);
        Assert.Equal((ushort)NativeStreamHost.ProtocolVersion, invalidAck.ProtocolVersion);
        Assert.Equal(0, host.ActiveSessionCount);
        Assert.Equal(0, host.HellosAccepted);
        Assert.Equal(1, host.HellosReceived);

        // 2) Valid handshake: measure handshake latency and verify actual host capabilities/params.
        client.HelloAckEvent.Reset();
        long helloSendTicks = Stopwatch.GetTimestamp();
        HelloMessage hello = BuildHello();
        hello = new HelloMessage
        {
            ProtocolVersion = hello.ProtocolVersion,
            Capabilities = 0x0000_00FF,
            Width = hello.Width,
            Height = hello.Height,
            Fps = hello.Fps,
            TargetBitrateKbps = hello.TargetBitrateKbps,
        };
        SendHello(client, hello);
        Assert.True(client.HelloAckEvent.Wait(3000), "No HelloAck for valid Hello.");
        long helloAckTicks = client.LastHelloAckTicks;
        double handshakeUs = (helloAckTicks - helloSendTicks) * 1_000_000.0 / Stopwatch.Frequency;
        HelloAckMessage ack = client.LastHelloAck!;
        Assert.Equal((byte)HelloAckStatus.Ok, ack.Status);
        Assert.Equal((ushort)1, ack.ProtocolVersion);
        Assert.Equal((ushort)1920, ack.Width);
        Assert.Equal((ushort)1080, ack.Height);
        Assert.Equal((byte)60, ack.Fps);
        Assert.Equal(8000u, ack.TargetBitrateKbps);
        Assert.Equal(1, host.ActiveSessionCount);
        Assert.Equal(1, host.HellosAccepted);

        NativeHostCapabilities caps = (NativeHostCapabilities)ack.Capabilities;
        Assert.True(caps.HasFlag(NativeHostCapabilities.CodecH264), $"capabilities 0x{ack.Capabilities:X8} missing CodecH264");
        Assert.False(caps.HasFlag(NativeHostCapabilities.CodecHevc));
        Assert.True(caps.HasFlag(NativeHostCapabilities.HardwareEncode));
        Assert.True(caps.HasFlag(NativeHostCapabilities.GpuSurfaceZeroCopy));
        Assert.True(caps.HasFlag(NativeHostCapabilities.CursorShape));
        Assert.True(caps.HasFlag(NativeHostCapabilities.CursorPosition));
        Assert.True(caps.HasFlag(NativeHostCapabilities.InputKeyboardScanCode));
        Assert.True(caps.HasFlag(NativeHostCapabilities.InputMouseAbsolute));
        Assert.True(caps.HasFlag(NativeHostCapabilities.InputMouseRelative));
        Assert.True(caps.HasFlag(NativeHostCapabilities.InputMouseButtons));
        Assert.True(caps.HasFlag(NativeHostCapabilities.InputMouseWheel));
        Assert.True(caps.HasFlag(NativeHostCapabilities.InputLeaseAllRelease));
        Assert.True(caps.HasFlag(NativeHostCapabilities.ControlFragmentation));
        Assert.True(caps.HasFlag(NativeHostCapabilities.VideoFecXor));

        // 3) Ping/Pong round-trip latency (real UDP loopback, measured in microseconds).
        const int pingWarmup = 5;
        const int pingSamples = 30;
        var pingRttUs = new double[pingSamples];
        ulong lastServerTs = 0;
        for (int i = 0; i < pingWarmup + pingSamples; i++)
        {
            client.PongEvent.Reset();
            ulong clientTs = (ulong)(i + 1) * 1000UL + 0x1122334455667788UL;
            byte[] ping = new PingMessage { ClientTimestampUs = clientTs }.Serialize();
            long sendTicks = Stopwatch.GetTimestamp();
            Assert.True(client.Transport.Send(StreamChannel.Control, ping));
            Assert.True(client.PongEvent.Wait(3000), $"Pong {i} timed out.");
            long pongTicks = client.LastPongTicks;
            PongMessage pong = client.LastPong!;
            Assert.Equal(clientTs, pong.ClientTimestampUs);
            Assert.True(pong.ServerTimestampUs > 0);
            Assert.True(pong.ServerTimestampUs >= lastServerTs, "ServerTimestampUs must advance monotonically.");
            lastServerTs = pong.ServerTimestampUs;
            if (i >= pingWarmup)
                pingRttUs[i - pingWarmup] = (pongTicks - sendTicks) * 1_000_000.0 / Stopwatch.Frequency;
        }
        double[] sortedPing = pingRttUs.OrderBy(v => v).ToArray();
        double pingP50 = Percentile(sortedPing, 50);
        double pingP99 = Percentile(sortedPing, 99);
        Assert.True(host.PingsReceived == pingWarmup + pingSamples);
        Assert.True(host.PongsSent == pingWarmup + pingSamples);
        Assert.True(pingP99 < 10_000.0, $"Ping/Pong P99 RTT {F(pingP99)} us exceeds 10 ms.");
        ulong hostTsAfterPing = host.ServerTimestampUs;
        Assert.True(lastServerTs <= hostTsAfterPing, "Pong server timestamp cannot be ahead of host clock.");

        // 4) Real GPU H.264 hardware encode -> FEC shards -> UDP -> VideoFrameReassembler.
        const int targetFrames = 40;
        WaitUntil(() => client.FrameCount >= targetFrames, 8000,
            $"Expected at least {targetFrames} reassembled GPU frames, got {client.FrameCount}.");
        FrameRecord[] frames = client.GetFrames();
        Assert.True(frames.Length >= targetFrames, $"frames={frames.Length}");

        // First frame delivered to the client must be the initial SPS/PPS + IDR keyframe.
        Assert.True(frames[0].IsKeyFrame, "The first frame after Hello must be a keyframe (initial IDR).");
        Assert.False(frames[0].IsHevc);
        AssertAnnexBKeyFrameHasSpsPpsIdr(frames[0].Data);

        int byteExact = 0;
        foreach (FrameRecord frame in frames)
        {
            Assert.True(originals.TryGetValue(frame.FrameId, out var original), $"Observer did not see frame {frame.FrameId}.");
            Assert.Equal(original.TimestampUs, frame.TimestampUs);
            Assert.Equal(original.IsKey, frame.IsKeyFrame);
            Assert.Equal(original.IsHevc, frame.IsHevc);
            Assert.True(original.Data.AsSpan().SequenceEqual(frame.Data),
                $"Frame {frame.FrameId} bytes differ from encoder output ({original.Data.Length} vs {frame.Data.Length}).");
            byteExact++;
        }
        Assert.Equal(frames.Length, byteExact);
        Assert.Equal(0, client.FramesDropped);
        Assert.Equal(0, client.RejectedVideoShards);
        Assert.Equal(0, client.Reassembler.DroppedFrames);
        Assert.Equal(0, client.Reassembler.RejectedShards);
        Assert.Equal(0, client.RejectedControl);
        Assert.True(host.VideoShardsEmitted > 0);
        Assert.True(host.VideoShardsSent > 0);
        Assert.True(host.FramesEncoded >= frames.Length);

        double framesSpanMs = (frames[^1].ReceivedTicks - frames[0].ReceivedTicks) * 1000.0 / Stopwatch.Frequency;
        double helloToFramesMs = (frames[^1].ReceivedTicks - helloAckTicks) * 1000.0 / Stopwatch.Frequency;
        double effectiveFps = framesSpanMs > 0 ? (frames.Length - 1) * 1000.0 / framesSpanMs : 0;
        Assert.True(effectiveFps > 30.0, $"Effective video reassembly rate {F(effectiveFps)} fps is unexpectedly low.");

        string frameSummary = $"frames={frames.Length} byteExact={byteExact} keyFrames={frames.Count(f => f.IsKeyFrame)} " +
                              $"shardsEmitted={host.VideoShardsEmitted} shardsSent={host.VideoShardsSent} " +
                              $"recovered={client.Reassembler.RecoveredShards} dropped={client.FramesDropped} rejectedShards={client.RejectedVideoShards} " +
                              $"spanMs={F(framesSpanMs)} helloToLastFrameMs={F(helloToFramesMs)} fps={F(effectiveFps)}";
        _output.WriteLine($"GPU='{host.GpuName}' encoder='{host.EncoderName}' hardware={host.IsHardwareEncoder} usesGpuSurface={host.UsesGpuSurface}");
        _output.WriteLine($"Handshake: {F(handshakeUs)} us; Ping/Pong RTT: min={F(sortedPing[0])} p50={F(pingP50)} p99={F(pingP99)} max={F(sortedPing[^1])} us");
        _output.WriteLine("Video over UDP+FEC: " + frameSummary);

        Metrics.Record("host.gpu", host.GpuName);
        Metrics.Record("host.encoder", host.EncoderName);
        Metrics.Record("host.hardware", host.IsHardwareEncoder ? "true" : "false");
        Metrics.Record("host.usesGpuSurface", host.UsesGpuSurface ? "true" : "false");
        Metrics.Record("host.handshakeUs", F(handshakeUs));
        Metrics.Record("host.pingPongRttP50Us", F(pingP50));
        Metrics.Record("host.pingPongRttP99Us", F(pingP99));
        Metrics.Record("host.pingPongRttMinUs", F(sortedPing[0]));
        Metrics.Record("host.pingPongRttMaxUs", F(sortedPing[^1]));
        Metrics.Record("host.videoFramesReassembled", frames.Length.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("host.videoByteExact", byteExact.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("host.videoShardsEmitted", host.VideoShardsEmitted.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("host.videoShardsSent", host.VideoShardsSent.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("host.videoFirstFrameKeyFrame", frames[0].IsKeyFrame ? "true" : "false");
        Metrics.Record("host.video40FramesSpanMs", F(framesSpanMs));
        Metrics.Record("host.videoHelloTo40thFrameMs", F(helloToFramesMs));
        Metrics.Record("host.videoEffectiveFps", F(effectiveFps));
    }

    [Fact]
    public void CachedCursorOnHello_KeyframeRequest_BitrateFeedback_AndLargeCursorFragmentation_WorkOverUdp()
    {
        using var source = new OffscreenCaptureSource(new OffscreenPatternOptions
        {
            Width = 1920,
            Height = 1080,
            Fps = 60,
            Bitrate = 8_000_000,
            Codec = VideoCodecKind.H264,
        });
        using var host = new NativeStreamHost(source, new MockHostInputInjector(), udpPort: 0);
        host.RegisterSession(SessionId, SessionKey, new HostSessionOptions());

        // Emit cursor updates before any client Hello: they must be cached and delivered on activation.
        var cachedPos = new CursorPosMessage { X = 640, Y = 360, Visible = true };
        source.EmitCursorPosition(cachedPos);
        var cachedShape = new CursorShapeMessage
        {
            CursorHash = 0x0BADF00D,
            Width = 32,
            Height = 32,
            HotspotX = 4,
            HotspotY = 5,
            Format = CursorFormat.Mono,
            Visible = true,
            PixelData = Enumerable.Range(0, 256).Select(i => (byte)(i * 3 + 1)).ToArray(),
        };
        source.EmitCursorShape(cachedShape);
        Assert.NotNull(host.LastCursorShape);

        host.Start();
        using var client = new StreamTestClient(host.Port, SessionId, SessionKey);
        client.HelloAckEvent.Reset();
        SendHello(client, BuildHello());
        Assert.True(client.HelloAckEvent.Wait(3000), "No HelloAck.");
        Assert.Equal((byte)HelloAckStatus.Ok, client.LastHelloAck!.Status);

        // Cached cursor position and shape must be pushed immediately after HelloAck.
        WaitUntil(() => client.CursorPosCount >= 1 && client.CursorShapeCount >= 1, 3000,
            "Cached cursor position/shape were not delivered on Hello.");
        CursorPosMessage gotPos = client.GetCursorPositions()[0];
        Assert.Equal(cachedPos.X, gotPos.X);
        Assert.Equal(cachedPos.Y, gotPos.Y);
        Assert.Equal(cachedPos.Visible, gotPos.Visible);
        CursorShapeMessage gotCachedShape = client.GetCursorShapes()[0];
        Assert.Equal(cachedShape.CursorHash, gotCachedShape.CursorHash);
        Assert.Equal(cachedShape.Width, gotCachedShape.Width);
        Assert.Equal(cachedShape.Height, gotCachedShape.Height);
        Assert.Equal(cachedShape.Format, gotCachedShape.Format);
        Assert.Equal(cachedShape.PixelData, gotCachedShape.PixelData);
        Assert.Equal(0, client.FragmentMessagesReceived);

        // Large 32-bpp color cursor shape (> packet payload) must use ControlFragmentation + ControlReassembler.
        var bigPixels = new byte[120 * 120 * 4];
        new Random(20261218).NextBytes(bigPixels);
        var bigShape = new CursorShapeMessage
        {
            CursorHash = 0x12345678,
            Width = 120,
            Height = 120,
            HotspotX = -5,
            HotspotY = 17,
            Format = CursorFormat.Color,
            Visible = true,
            PixelData = bigPixels,
        };
        int encodedBytes = bigShape.EncodedSize;
        int expectedFragments = (encodedBytes + ControlFragmentation.MaxFragmentChunkBytes - 1) / ControlFragmentation.MaxFragmentChunkBytes;
        Assert.True(expectedFragments >= 40);
        source.EmitCursorShape(bigShape);
        WaitUntil(() => client.CursorShapeCount >= 2, 3000, "Fragmented large cursor shape was not reassembled.");
        CursorShapeMessage gotBig = client.GetCursorShapes()[1];
        Assert.Equal(bigShape.CursorHash, gotBig.CursorHash);
        Assert.Equal(bigShape.Width, gotBig.Width);
        Assert.Equal(bigShape.Height, gotBig.Height);
        Assert.Equal(bigShape.HotspotX, gotBig.HotspotX);
        Assert.Equal(bigShape.HotspotY, gotBig.HotspotY);
        Assert.Equal(bigShape.Format, gotBig.Format);
        Assert.Equal(bigShape.Visible, gotBig.Visible);
        Assert.True(bigPixels.AsSpan().SequenceEqual(gotBig.PixelData), "Reassembled large cursor pixels differ.");
        Assert.Equal(expectedFragments, client.FragmentMessagesReceived);
        Assert.Equal(0, client.RejectedControl);
        Assert.Equal(0, client.Controls.InFlightCount);

        // KeyframeRequest triggers a new IDR from the encoder.
        WaitUntil(() => client.FrameCount >= 5, 4000, "Not enough frames before KeyframeRequest.");
        FrameRecord[] beforeRequest = client.GetFrames();
        uint lastFrameIdBefore = beforeRequest[^1].FrameId;
        client.FrameEvent.Reset();
        long requestTicks = Stopwatch.GetTimestamp();
        byte[] request = new KeyframeRequestMessage { Reason = KeyframeRequestReason.ClientRequest }.Serialize();
        Assert.True(client.Transport.Send(StreamChannel.Control, request));
        WaitUntil(() =>
        {
            FrameRecord[] frames = client.GetFrames();
            for (int i = frames.Length - 1; i >= 0; i--)
            {
                if (frames[i].FrameId > lastFrameIdBefore && frames[i].IsKeyFrame)
                    return true;
            }
            return false;
        }, 3000, "KeyframeRequest did not produce a new IDR.");
        FrameRecord requestedKeyFrame = client.GetFrames().Last(f => f.FrameId > lastFrameIdBefore && f.IsKeyFrame);
        double keyframeMs = (requestedKeyFrame.ReceivedTicks - requestTicks) * 1000.0 / Stopwatch.Frequency;
        AssertAnnexBKeyFrameHasSpsPpsIdr(requestedKeyFrame.Data);
        Assert.True(host.KeyframeRequests >= 1);
        Assert.Equal((int)KeyframeRequestReason.ClientRequest, host.LastKeyframeRequestReason);
        Assert.True(source.Capturer.Encoder.KeyframeRequestsApplied >= 2);

        // BitrateFeedback: clamped to [500 kbps, 100 Mbps] then applied asynchronously by the
        // capture/encode loop (never synchronously on the UDP receive thread).
        Assert.True(host.TargetBitrateKbps == 8000);
        long fb1 = host.BitrateFeedbacks;
        long app1 = host.BitrateApplications;
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new BitrateFeedbackMessage { TargetBitrateKbps = 6000, LossPerMyriad = 25, RttUs = 120 }.Serialize()));
        WaitUntil(() => host.BitrateFeedbacks > fb1, 2000, "BitrateFeedback not processed.");
        Assert.Equal(6000, host.LastBitrateRequestKbps);
        WaitUntil(() => host.BitrateApplications > app1, 2000, "BitrateFeedback was not applied by the capture loop.");
        Assert.True(host.LastBitrateApplied);
        Assert.Equal(6000, host.TargetBitrateKbps);
        Assert.Equal(6_000_000, source.Capturer.Encoder.TargetBitrate);

        long fb2 = host.BitrateFeedbacks;
        long app2 = host.BitrateApplications;
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new BitrateFeedbackMessage { TargetBitrateKbps = 1, LossPerMyriad = 0, RttUs = 0 }.Serialize()));
        WaitUntil(() => host.BitrateFeedbacks > fb2, 2000, "Low clamped BitrateFeedback not processed.");
        Assert.Equal(NativeStreamHost.MinBitrateKbps, host.LastBitrateRequestKbps);
        WaitUntil(() => host.BitrateApplications > app2, 2000, "Low clamped BitrateFeedback was not applied.");
        bool lowApplied = host.LastBitrateApplied;

        long fb3 = host.BitrateFeedbacks;
        long app3 = host.BitrateApplications;
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new BitrateFeedbackMessage { TargetBitrateKbps = 999_999, LossPerMyriad = 0, RttUs = 0 }.Serialize()));
        WaitUntil(() => host.BitrateFeedbacks > fb3, 2000, "High clamped BitrateFeedback not processed.");
        Assert.Equal(NativeStreamHost.MaxBitrateKbps, host.LastBitrateRequestKbps);
        WaitUntil(() => host.BitrateApplications > app3, 2000, "High clamped BitrateFeedback was not applied.");
        bool highApplied = host.LastBitrateApplied;

        // Return to a normal rate so later tests see a clean 8 Mbps default.
        long fb4 = host.BitrateFeedbacks;
        long app4 = host.BitrateApplications;
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new BitrateFeedbackMessage { TargetBitrateKbps = 8000, LossPerMyriad = 0, RttUs = 0 }.Serialize()));
        WaitUntil(() => host.BitrateFeedbacks > fb4, 2000, "Restore BitrateFeedback not processed.");
        Assert.Equal(8000, host.LastBitrateRequestKbps);
        WaitUntil(() => host.BitrateApplications > app4, 2000, "Restore BitrateFeedback was not applied.");
        Assert.True(host.LastBitrateApplied);
        Assert.Equal(8_000_000, source.Capturer.Encoder.TargetBitrate);

        _output.WriteLine($"KeyframeRequest->IDR: {F(keyframeMs)} ms; fragments: {expectedFragments} ({encodedBytes} bytes shape); " +
                          $"bitrate 6Mbps applied={true}, clampLow={NativeStreamHost.MinBitrateKbps} applied={lowApplied}, clampHigh={NativeStreamHost.MaxBitrateKbps} applied={highApplied}");
        Metrics.Record("host.keyframeRequestToIdrMs", F(keyframeMs));
        Metrics.Record("host.cursorShapeEncodedBytes", encodedBytes.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("host.cursorFragmentCount", expectedFragments.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("host.cursorReassembledExact", "true");
        Metrics.Record("host.bitrateFeedback6000Applied", "true");
        Metrics.Record("host.bitrateClampLowApplied", lowApplied ? "true" : "false");
        Metrics.Record("host.bitrateClampHighApplied", highApplied ? "true" : "false");
    }

    private static InputPacket MakeRelativePacket(uint seq, short dx, short dy) => new InputPacket
    {
        InputSeq = seq,
        HeldMouseButtons = 0,
        HeldScanCodes = Array.Empty<ushort>(),
        Events = new[] { InputEvent.MouseMoveRel(dx, dy) },
    };

    [Fact]
    public void InputChannel_InOrderDelivery_Latency_LeaseTimeoutReleaseAll_AndUnregisterRelease()
    {
        using var source = new OffscreenCaptureSource(new OffscreenPatternOptions
        {
            Width = 640,
            Height = 360,
            Fps = 60,
            Bitrate = 2_000_000,
            Codec = VideoCodecKind.H264,
        });
        var mock = new MockHostInputInjector();
        using var host = new NativeStreamHost(source, mock, udpPort: 0, new NativeStreamHostOptions { LeaseCheckIntervalMs = 10 });
        host.RegisterSession(SessionId, SessionKey, new HostSessionOptions { LeaseTimeoutMs = 150 });
        host.Start();

        using var client = new StreamTestClient(host.Port, SessionId, SessionKey);
        client.HelloAckEvent.Reset();
        SendHello(client, BuildHello());
        Assert.True(client.HelloAckEvent.Wait(3000), "No HelloAck.");
        Assert.Equal((byte)HelloAckStatus.Ok, client.LastHelloAck!.Status);

        // 1) End-to-end latency of Ch1 input packets (client send -> host injector call).
        const int warmup = 5;
        const int measured = 40;
        var latenciesUs = new double[measured];
        uint seq = 1;
        for (int i = 0; i < warmup + measured; i++)
        {
            byte[] payload = InputProtocol.Serialize(MakeRelativePacket(seq++, (short)(i + 1), (short)(-i)));
            int before = mock.RecordedCount;
            long sendTicks = Stopwatch.GetTimestamp();
            Assert.True(client.Transport.Send(StreamChannel.Input, payload));
            WaitUntil(() => mock.RecordedCount > before, 2000, $"Input packet {i} was not injected.");
            if (i >= warmup)
            {
                RecordedInput recorded = mock.GetRecorded(before);
                latenciesUs[i - warmup] = (recorded.Ticks - sendTicks) * 1_000_000.0 / Stopwatch.Frequency;
            }
        }
        double[] sortedLatency = latenciesUs.OrderBy(v => v).ToArray();
        double inputP50 = Percentile(sortedLatency, 50);
        double inputP99 = Percentile(sortedLatency, 99);
        Assert.True(inputP99 < 10_000.0, $"Ch1 input P99 latency {F(inputP99)} us exceeds 10 ms.");
        Assert.Equal(warmup + measured, host.InputPacketsAccepted);
        Assert.Equal(0, host.InputPacketsRejected);
        Assert.Equal(0, host.InjectorFailures);
        Assert.Equal(warmup + measured, mock.InjectCalls);
        mock.ResetRecorded();

        // 2) Exact ordered delivery of every InputEvent type in one packet.
        InputEvent[] expected =
        {
            InputEvent.Key(0x1E, false, down: true),
            InputEvent.Key(0x1E, false, down: false),
            InputEvent.MouseMoveRel(123, -45),
            InputEvent.MouseMoveRel(-7, 8),
            InputEvent.MouseButton(MouseButton.X1, down: true),
            InputEvent.MouseButton(MouseButton.X1, down: false),
            InputEvent.MouseButton(MouseButton.X2, down: true),
            InputEvent.MouseButton(MouseButton.X2, down: false),
            InputEvent.MouseWheel(0, 120),
            InputEvent.MouseWheel(-120, 0),
            InputEvent.MouseMoveAbs(32768, 16384, 0),
            InputEvent.Key(0x1D, true, down: true),
            InputEvent.MouseButton(MouseButton.Left, down: true),
        };
        ushort[] heldSnapshot = { InputKeyCode.Pack(0x1D, true) };
        var exactPacket = new InputPacket
        {
            InputSeq = seq++,
            HeldMouseButtons = (byte)MouseButtonMask.Left,
            HeldScanCodes = heldSnapshot,
            Events = expected,
        };
        long injectCallsBefore = mock.InjectCalls;
        int recordedBefore = mock.RecordedCount;
        Assert.True(client.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(exactPacket)));
        WaitUntil(() => mock.RecordedCount >= recordedBefore + expected.Length, 2000,
            "Exact input sequence was not injected.");
        RecordedInput[] got = mock.SnapshotRange(recordedBefore, expected.Length);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], got[i].Event);
        Assert.Equal(injectCallsBefore + 1, mock.InjectCalls); // one batched Inject call per packet
        Assert.Equal(2, mock.HeldInputCount); // 0x1D extended key + Left button

        // 3) Stop heartbeats for longer than the 150 ms lease: reconciler must release every held key/button.
        int leaseStartIndex = mock.RecordedCount;
        long leaseStartTicks = Stopwatch.GetTimestamp();
        WaitUntil(() => host.LeaseReleases >= 1 && host.LeaseAllReleases >= 1 && mock.HeldInputCount == 0,
            3000, "Lease timeout did not release all held keys/buttons.");
        double leaseReleaseMs = (Stopwatch.GetTimestamp() - leaseStartTicks) * 1000.0 / Stopwatch.Frequency;
        RecordedInput[] releaseEvents = mock.SnapshotRange(leaseStartIndex, mock.RecordedCount - leaseStartIndex);
        Assert.Contains(releaseEvents, r => r.Event.Equals(InputEvent.Key(0x1D, true, down: false)));
        Assert.Contains(releaseEvents, r => r.Event.Equals(InputEvent.MouseButton(MouseButton.Left, down: false)));
        Assert.Equal(0, mock.HeldInputCount);
        Assert.True(leaseReleaseMs >= 100.0, $"Lease released too early ({F(leaseReleaseMs)} ms).");
        Assert.True(leaseReleaseMs < 1500.0, $"Lease release took too long ({F(leaseReleaseMs)} ms).");

        // 4) A held key is released when the session is unregistered and further input is rejected.
        var unregisterPacket = new InputPacket
        {
            InputSeq = seq++,
            HeldMouseButtons = 0,
            HeldScanCodes = new[] { InputKeyCode.Pack(0x2C, false) },
            Events = new[] { InputEvent.Key(0x2C, false, down: true) },
        };
        int beforeKeyDown = mock.RecordedCount;
        Assert.True(client.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(unregisterPacket)));
        WaitUntil(() => mock.RecordedCount >= beforeKeyDown + 1, 2000, "Key down before unregister was not injected.");
        Assert.Equal(1, mock.HeldInputCount);

        Assert.True(host.UnregisterSession(SessionId));
        Assert.Equal(0, mock.HeldInputCount);
        RecordedInput[] afterUnregister = mock.SnapshotRange(beforeKeyDown, mock.RecordedCount - beforeKeyDown);
        Assert.Contains(afterUnregister, r => r.Event.Equals(InputEvent.Key(0x2C, false, down: false)));
        Assert.False(host.UnregisterSession(SessionId));

        long rejectedBefore = host.Transport.RejectedPackets;
        Assert.True(client.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(MakeRelativePacket(seq++, 1, 1))));
        WaitUntil(() => host.Transport.RejectedPackets > rejectedBefore, 2000, "Input for unregistered session was not rejected.");

        _output.WriteLine($"Ch1 input latency: min={F(sortedLatency[0])} p50={F(inputP50)} p99={F(inputP99)} max={F(sortedLatency[^1])} us");
        _output.WriteLine($"Lease timeout release: configured=150 ms observed={F(leaseReleaseMs)} ms, eventsInjected={host.InputEventsInjected}");
        Metrics.Record("host.inputLatencyP50Us", F(inputP50));
        Metrics.Record("host.inputLatencyP99Us", F(inputP99));
        Metrics.Record("host.inputLatencyMinUs", F(sortedLatency[0]));
        Metrics.Record("host.inputLatencyMaxUs", F(sortedLatency[^1]));
        Metrics.Record("host.inputLeaseTimeoutMs", "150");
        Metrics.Record("host.inputLeaseReleaseObservedMs", F(leaseReleaseMs));
        Metrics.Record("host.inputEventsInjected", host.InputEventsInjected.ToString(CultureInfo.InvariantCulture));

        int recordedBeforeDispose = mock.RecordedCount;
        host.Dispose();
        Assert.True(host.IsDisposed);
        Assert.Equal(0, mock.HeldInputCount);
        Assert.Equal(recordedBeforeDispose, mock.RecordedCount);
        Assert.False(host.Transport.SendToSession(SessionId, StreamChannel.Control, new byte[] { 1 }));
    }

    [Fact]
    public async Task Cli_OffscreenTest_PrintsReadyJson_HandshakesStreamsAndStopsCleanlyOnStdinStop()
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

        string keyHex = Convert.ToHexString(SessionKey);
        var startInfo = new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--port 0 --session-id {SessionId} --session-key {keyHex} --display 0 --fps 30 --bitrate-kbps 4000 --codec h264 --offscreen-test",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using Process? process = Process.Start(startInfo);
        Assert.NotNull(process);
        try
        {
            using var readCts = new CancellationTokenSource(8000);
            string? json = await process!.StandardOutput.ReadLineAsync().WaitAsync(readCts.Token);
            Assert.False(string.IsNullOrEmpty(json), "Ready line was empty.");
            using JsonDocument document = JsonDocument.Parse(json!);
            JsonElement root = document.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            int port = root.GetProperty("port").GetInt32();
            Assert.True(port > 0);
            Assert.Equal(SessionId, root.GetProperty("sessionId").GetUInt32());
            Assert.Equal("h264", root.GetProperty("codec").GetString());

            using var client = new StreamTestClient(port, SessionId, SessionKey);
            client.HelloAckEvent.Reset();
            SendHello(client, BuildHello());
            Assert.True(client.HelloAckEvent.Wait(4000), "No HelloAck from CLI host.");
            Assert.Equal((byte)HelloAckStatus.Ok, client.LastHelloAck!.Status);
            Assert.Equal((ushort)1920, client.LastHelloAck.Width);
            Assert.Equal((ushort)1080, client.LastHelloAck.Height);
            Assert.Equal((byte)30, client.LastHelloAck.Fps);
            Assert.Equal(4000u, client.LastHelloAck.TargetBitrateKbps);
            WaitUntil(() => client.FrameCount >= 3, 6000, "CLI host did not stream 3 video frames.");
            Assert.True(client.GetFrames()[0].IsKeyFrame);
            AssertAnnexBKeyFrameHasSpsPpsIdr(client.GetFrames()[0].Data);

            await process.StandardInput.WriteLineAsync("stop");
            await process.StandardInput.FlushAsync();
            using var exitCts = new CancellationTokenSource(6000);
            await process.WaitForExitAsync(exitCts.Token);
            Assert.Equal(0, process.ExitCode);
            string stderr = await process.StandardError.ReadToEndAsync();
            Assert.Equal(string.Empty, stderr);
            _output.WriteLine($"CLI ready JSON: {json}; frames={client.FrameCount}; exitCode={process.ExitCode}");
            Metrics.Record("host.cliReadyJson", json!);
            Metrics.Record("host.cliExitCode", process.ExitCode.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            if (process is not null && !process.HasExited)
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // Best effort cleanup for a failed test.
                }
            }
        }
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

    [Fact]
    public void MultiSessionInput_SingleOwnership_UnregisterAndLeaseOfA_NeverReleaseHeldKeysOfB()
    {
        using var source = new OffscreenCaptureSource(new OffscreenPatternOptions
        {
            Width = 640,
            Height = 360,
            Fps = 60,
            Bitrate = 2_000_000,
            Codec = VideoCodecKind.H264,
        });
        var mock = new MockHostInputInjector();
        using var host = new NativeStreamHost(source, mock, udpPort: 0,
            new NativeStreamHostOptions { LeaseCheckIntervalMs = 10 });
        const uint sessionA = 0x41414141u;
        const uint sessionB = 0x42424242u;
        var keyA = new byte[32];
        var keyB = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            keyA[i] = (byte)(0x11 + i);
            keyB[i] = (byte)(0x80 + i);
        }
        host.RegisterSession(sessionA, keyA, new HostSessionOptions { LeaseTimeoutMs = 120 });
        host.RegisterSession(sessionB, keyB, new HostSessionOptions { LeaseTimeoutMs = 5000 });
        host.Start();

        using var clientA = new StreamTestClient(host.Port, sessionA, keyA);
        using var clientB = new StreamTestClient(host.Port, sessionB, keyB);
        clientA.HelloAckEvent.Reset();
        SendHello(clientA, BuildHello());
        Assert.True(clientA.HelloAckEvent.Wait(3000), "No HelloAck for A.");
        Assert.Equal((byte)HelloAckStatus.Ok, clientA.LastHelloAck!.Status);
        clientB.HelloAckEvent.Reset();
        SendHello(clientB, BuildHello());
        Assert.True(clientB.HelloAckEvent.Wait(3000), "No HelloAck for B.");
        Assert.Equal((byte)HelloAckStatus.Ok, clientB.LastHelloAck!.Status);
        Assert.Equal(2, host.ActiveSessionCount);

        uint seqA = 1;
        uint seqB = 1;
        var aDown = new InputPacket
        {
            InputSeq = seqA++,
            HeldScanCodes = new[] { InputKeyCode.Pack(0x1E, false) },
            Events = new[] { InputEvent.Key(0x1E, false, down: true) },
        };
        Assert.True(clientA.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(aDown)));
        WaitUntil(() => host.InputPacketsAccepted >= 1 && mock.HeldInputCount == 1, 2000,
            "A's initial input was not accepted/injected.");
        Assert.Equal(sessionA, host.InputOwnerSessionId);

        // While A actively owns the input channel, B's Ch1 packet is rejected and cannot disturb
        // A's held key (no state overwrite, no release).
        long rejectedBefore = host.InputPacketsRejected;
        int recordedBeforeB = mock.RecordedCount;
        var bDown = new InputPacket
        {
            InputSeq = seqB++,
            HeldScanCodes = new[] { InputKeyCode.Pack(0x1F, false) },
            Events = new[] { InputEvent.Key(0x1F, false, down: true) },
        };
        Assert.True(clientB.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(bDown)));
        WaitUntil(() => host.InputPacketsRejected > rejectedBefore, 2000,
            "Non-owner B input packet was not rejected.");
        Assert.Equal(1, mock.HeldInputCount);
        Assert.DoesNotContain(mock.SnapshotRecorded(), r =>
            r.Event.Type == InputEventType.Key && r.Event.ScanCode == 0x1F);
        Assert.Equal(recordedBeforeB, mock.RecordedCount);

        // A's lease expires: only A (the owner) is released and ownership is cleared.
        WaitUntil(() => host.LeaseReleases >= 1 && host.InputOwnerSessionId is null && mock.HeldInputCount == 0,
            3000, "A's lease expiry did not release A's held key and clear ownership.");
        Assert.Contains(mock.SnapshotRecorded(), r =>
            r.Event.Equals(InputEvent.Key(0x1E, false, down: false)));

        // B now claims ownership. A's lease stays expired and its watchdog keeps ticking, which
        // must never release B's held keys (the old global HeldInputCount > 0 bug).
        var bDown2 = new InputPacket
        {
            InputSeq = seqB++,
            HeldScanCodes = new[] { InputKeyCode.Pack(0x1F, false) },
            Events = new[] { InputEvent.Key(0x1F, false, down: true) },
        };
        Assert.True(clientB.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(bDown2)));
        WaitUntil(() => mock.HeldInputCount == 1 && host.InputOwnerSessionId == sessionB, 2000,
            "B could not claim ownership after A's lease expired.");
        long releaseAllBaseline = mock.ReleaseAllCalls;
        Thread.Sleep(350);
        Assert.Equal(1, mock.HeldInputCount);
        Assert.Equal(releaseAllBaseline, mock.ReleaseAllCalls);

        var bDown3 = new InputPacket
        {
            InputSeq = seqB++,
            HeldScanCodes = new[] { InputKeyCode.Pack(0x1F, false), InputKeyCode.Pack(0x20, false) },
            Events = new[] { InputEvent.Key(0x20, false, down: true) },
        };
        Assert.True(clientB.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(bDown3)));
        WaitUntil(() => mock.HeldInputCount == 2, 2000, "B's second held key was not injected.");
        int recordedBeforeUnregisterA = mock.RecordedCount;

        // Unregistering non-owner A must not touch B's held keys or call ReleaseAll.
        Assert.True(host.UnregisterSession(sessionA));
        Assert.Equal(2, mock.HeldInputCount);
        Assert.Equal(releaseAllBaseline, mock.ReleaseAllCalls);
        Assert.Equal(recordedBeforeUnregisterA, mock.RecordedCount);
        Assert.Equal(sessionB, host.InputOwnerSessionId);

        // B keeps working after A is gone.
        var bUp = new InputPacket
        {
            InputSeq = seqB++,
            HeldScanCodes = new[] { InputKeyCode.Pack(0x20, false) },
            Events = new[] { InputEvent.Key(0x1F, false, down: false) },
        };
        Assert.True(clientB.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(bUp)));
        WaitUntil(() => mock.HeldInputCount == 1, 2000, "B's input stopped working after A unregistered.");
    }

    [Fact]
    public async Task ConcurrentUnregisterAndSameIdReregister_WithHighFrequencyCh1_NeverLeaksHeldInput_AndNewKeyCanHello()
    {
        using var source = new OffscreenCaptureSource(new OffscreenPatternOptions
        {
            Width = 640,
            Height = 360,
            Fps = 60,
            Bitrate = 2_000_000,
            Codec = VideoCodecKind.H264,
        });
        var mock = new MockHostInputInjector();
        using var host = new NativeStreamHost(source, mock, udpPort: 0,
            new NativeStreamHostOptions { LeaseCheckIntervalMs = 10 });
        const uint sessionId = 0x53545253u;
        static byte[] MakeKey(int iteration)
        {
            var key = new byte[32];
            for (int i = 0; i < key.Length; i++)
                key[i] = (byte)(iteration * 37 + i * 11 + 5);
            return key;
        }

        host.Start();
        byte[] key = MakeKey(1);
        host.RegisterSession(sessionId, key, new HostSessionOptions { LeaseTimeoutMs = 5000 });
        const int iterations = 10;
        for (int iteration = 1; iteration <= iterations; iteration++)
        {
            using var client = new StreamTestClient(host.Port, sessionId, key);
            client.HelloAckEvent.Reset();
            SendHello(client, BuildHello());
            Assert.True(client.HelloAckEvent.Wait(3000), $"Iteration {iteration}: no HelloAck for new key.");
            Assert.Equal((byte)HelloAckStatus.Ok, client.LastHelloAck!.Status);

            long acceptedBefore = host.InputPacketsAccepted;
            int stop = 0;
            Task sender = Task.Run(() =>
            {
                uint seq = 1;
                const ushort scan = 0x1E;
                while (Volatile.Read(ref stop) == 0)
                {
                    var down = new InputPacket
                    {
                        InputSeq = seq++,
                        HeldScanCodes = new[] { InputKeyCode.Pack(scan, false) },
                        Events = new[] { InputEvent.Key(scan, false, down: true) },
                    };
                    client.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(down));
                    client.Transport.Send(StreamChannel.Input,
                        InputProtocol.Serialize(MakeRelativePacket(seq++, 3, -2)));
                    var up = new InputPacket
                    {
                        InputSeq = seq++,
                        HeldScanCodes = Array.Empty<ushort>(),
                        Events = new[] { InputEvent.Key(scan, false, down: false) },
                    };
                    client.Transport.Send(StreamChannel.Input, InputProtocol.Serialize(up));
                }
            });

            WaitUntil(() => host.InputPacketsAccepted > acceptedBefore, 2000,
                $"Iteration {iteration}: high-frequency Ch1 input was never accepted.");

            bool removed = host.UnregisterSession(sessionId);
            Assert.True(removed, $"Iteration {iteration}: UnregisterSession returned false.");
            Assert.Equal(0, mock.HeldInputCount);
            Assert.Null(host.InputOwnerSessionId);
            int recordedAfterUnregister = mock.RecordedCount;

            Volatile.Write(ref stop, 1);
            await sender.WaitAsync(TimeSpan.FromSeconds(3));
            Thread.Sleep(15);

            // No in-flight Ch1 packet may inject into the closed session or leak after unregister.
            Assert.Equal(0, mock.HeldInputCount);
            Assert.Equal(recordedAfterUnregister, mock.RecordedCount);
            Assert.Null(host.InputOwnerSessionId);

            key = MakeKey(iteration + 1);
            host.RegisterSession(sessionId, key, new HostSessionOptions { LeaseTimeoutMs = 5000 });
        }

        // The final re-registered key works normally end to end.
        using var finalClient = new StreamTestClient(host.Port, sessionId, key);
        finalClient.HelloAckEvent.Reset();
        SendHello(finalClient, BuildHello());
        Assert.True(finalClient.HelloAckEvent.Wait(3000), "No HelloAck from final re-registered key.");
        Assert.Equal((byte)HelloAckStatus.Ok, finalClient.LastHelloAck!.Status);
        long finalAccepted = host.InputPacketsAccepted;
        Assert.True(finalClient.Transport.Send(StreamChannel.Input,
            InputProtocol.Serialize(MakeRelativePacket(1, 5, 6))));
        WaitUntil(() => host.InputPacketsAccepted > finalAccepted, 2000, "Final new key input was rejected.");
    }

    [Fact]
    public void UnactivatedSession_KeyframeRequestAndBitrateFeedback_AreRejectedUntilHello()
    {
        using var source = new OffscreenCaptureSource(new OffscreenPatternOptions
        {
            Width = 640,
            Height = 360,
            Fps = 30,
            Bitrate = 2_000_000,
            Codec = VideoCodecKind.H264,
        });
        using var host = new NativeStreamHost(source, new MockHostInputInjector(), udpPort: 0,
            new NativeStreamHostOptions { LeaseCheckIntervalMs = 10 });
        const uint sessionId = 0x554E4143u;
        var key = new byte[32];
        for (int i = 0; i < 32; i++)
            key[i] = (byte)(0xC3 + i);
        host.RegisterSession(sessionId, key, new HostSessionOptions());
        host.Start();

        using var client = new StreamTestClient(host.Port, sessionId, key);
        client.PongEvent.Reset();
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new KeyframeRequestMessage { Reason = KeyframeRequestReason.ClientRequest }.Serialize()));
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new BitrateFeedbackMessage { TargetBitrateKbps = 6000, LossPerMyriad = 0, RttUs = 0 }.Serialize()));
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new PingMessage { ClientTimestampUs = 123456789UL }.Serialize()));
        Assert.True(client.PongEvent.Wait(3000), "Pong timeout.");
        Assert.Equal(0, host.ActiveSessionCount);
        Assert.Equal(0, host.KeyframeRequests);
        Assert.Equal(-1, host.LastKeyframeRequestReason);
        Assert.Equal(0, host.BitrateFeedbacks);
        Assert.Equal(0, host.BitrateApplications);
        Assert.Equal(2000, host.TargetBitrateKbps);
        Assert.Equal(2_000_000, source.Capturer.Encoder.TargetBitrate);
        Thread.Sleep(80);
        Assert.Equal(2_000_000, source.Capturer.Encoder.TargetBitrate);

        // Once activated by Hello, the same controls are honored.
        client.HelloAckEvent.Reset();
        SendHello(client, BuildHello());
        Assert.True(client.HelloAckEvent.Wait(3000), "No HelloAck.");
        Assert.Equal((byte)HelloAckStatus.Ok, client.LastHelloAck!.Status);

        Assert.True(client.Transport.Send(StreamChannel.Control,
            new KeyframeRequestMessage { Reason = KeyframeRequestReason.ClientRequest }.Serialize()));
        WaitUntil(() => host.KeyframeRequests >= 1 && host.LastKeyframeRequestReason == (int)KeyframeRequestReason.ClientRequest,
            2000, "Activated session's KeyframeRequest was not accepted.");

        long appBefore = host.BitrateApplications;
        Assert.True(client.Transport.Send(StreamChannel.Control,
            new BitrateFeedbackMessage { TargetBitrateKbps = 6000, LossPerMyriad = 0, RttUs = 0 }.Serialize()));
        WaitUntil(() => host.BitrateFeedbacks >= 1 && host.LastBitrateRequestKbps == 6000, 2000,
            "Activated session's BitrateFeedback was not accepted.");
        WaitUntil(() => host.BitrateApplications > appBefore, 2000,
            "Activated session's BitrateFeedback was not applied.");
        Assert.True(host.LastBitrateApplied);
        Assert.Equal(6000, host.TargetBitrateKbps);
        Assert.Equal(6_000_000, source.Capturer.Encoder.TargetBitrate);
    }

    [Fact]
    public async Task Cli_SessionKeyEqualsSyntax_Works_AndParseErrorsNeverEchoSessionKey()
    {
        string hostExe = ResolveHostExe();
        string keyHex = Convert.ToHexString(SessionKey);
        string keyPrefix = keyHex.Substring(0, 16);

        // 1) --session-key=<64hex> must be accepted and start the host normally.
        var validInfo = new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--port 0 --session-id {SessionId} --session-key={keyHex} --fps 30 --bitrate-kbps 4000 --offscreen-test",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using (Process? valid = Process.Start(validInfo))
        {
            Assert.NotNull(valid);
            try
            {
                using var readCts = new CancellationTokenSource(8000);
                string? json = await valid!.StandardOutput.ReadLineAsync().WaitAsync(readCts.Token);
                Assert.False(string.IsNullOrEmpty(json), "Ready line was empty for --session-key=<hex>.");
                using JsonDocument doc = JsonDocument.Parse(json!);
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(SessionId, doc.RootElement.GetProperty("sessionId").GetUInt32());
                await valid.StandardInput.WriteLineAsync("stop");
                await valid.StandardInput.FlushAsync();
                using var exitCts = new CancellationTokenSource(6000);
                await valid.WaitForExitAsync(exitCts.Token);
                Assert.Equal(0, valid.ExitCode);
                string err = await valid.StandardError.ReadToEndAsync();
                Assert.Equal(string.Empty, err);
            }
            finally
            {
                if (!valid!.HasExited)
                {
                    try { valid.Kill(true); } catch { }
                }
            }
        }

        // 2) Parse errors must exit with 2 and never echo the key (or any key prefix) to stdout/stderr.
        (string Args, string Description)[] negativeCases =
        {
            ($"--session-id {SessionId} --session-key={keyHex}AB", "invalid length after equals"),
            ($"--session-id {SessionId} --session-key={keyHex.Substring(0, 63)}Z", "non-hex character"),
            ($"--session-id {SessionId} --session-key={keyHex} --bogus={keyHex}", "unknown option carrying key value"),
            ($"--session-id {SessionId} --session-ke {keyHex}", "misspelled option with key as value"),
            ($"--session-id {SessionId} --session-key {keyHex}AB", "invalid length separate value"),
            ($"--session-id {SessionId} --fps={keyHex}", "invalid numeric value"),
            ($"--session-id {SessionId} --session-key", "missing value"),
            ($"--session-id {SessionId} --session-key= --fps 30", "empty key value"),
        };
        foreach ((string args, string description) in negativeCases)
        {
            var info = new ProcessStartInfo
            {
                FileName = hostExe,
                Arguments = args,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process? process = Process.Start(info);
            Assert.NotNull(process);
            try
            {
                using var cts = new CancellationTokenSource(8000);
                var wait = process!.WaitForExitAsync(cts.Token);
                string stdout = await process.StandardOutput.ReadToEndAsync();
                string stderr = await process.StandardError.ReadToEndAsync();
                await wait;
                Assert.Equal(2, process.ExitCode);
                string combined = stdout + "\n" + stderr;
                Assert.DoesNotContain(keyHex, combined, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(keyHex.Substring(0, 63), combined, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(keyPrefix, combined, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("error:", stderr, StringComparison.Ordinal);
                Assert.NotEmpty(stderr);
                Assert.Equal(string.Empty, stdout);
            }
            finally
            {
                if (!process!.HasExited)
                {
                    try { process.Kill(true); } catch { }
                }
            }
        }
    }
}
