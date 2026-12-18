using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Xunit;
using Xunit.Abstractions;
using HostCodec = NexDesk.Stream.Host.VideoCodecKind;

namespace NexDesk.Stream.Tests;

public sealed class EndToEndInputPipelineTests
{
    private readonly ITestOutputHelper _output;

    public EndToEndInputPipelineTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x4B, 0x45, 0x59, 0x2D, 0x30, 0x35, 0x21,
        0x5A, 0xA5, 0x3C, 0xC3, 0x69, 0x96, 0x0F, 0xF0, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A, 0xF1, 0xDE,
    };

    private const uint SessionId = 0x56503035; // "VP05"

    private static string F(double value, string format = "F3") => value.ToString(format, CultureInfo.InvariantCulture);

    private static double Percentile(List<double> sorted, double percentile)
    {
        if (sorted.Count == 0)
            return 0;
        int rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1;
        rank = Math.Clamp(rank, 0, sorted.Count - 1);
        return sorted[rank];
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        long start = Stopwatch.GetTimestamp();
        long timeoutTicks = (long)timeoutMs * Stopwatch.Frequency / 1000;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() - start >= timeoutTicks)
                return false;
            Thread.SpinWait(20);
        }
        return true;
    }

    // =====================================================================
    // ViewerInputSender unit tests (encoded payloads decoded back)
    // =====================================================================

    private sealed class PacketCollector
    {
        private readonly object _gate = new();
        private readonly List<InputPacket> _packets = new();

        public bool Send(ReadOnlySpan<byte> payload)
        {
            Assert.True(InputProtocol.TryDeserialize(payload, out InputPacket? packet), "ViewerInputSender emitted an invalid Ch1 payload.");
            lock (_gate)
                _packets.Add(packet!);
            return true;
        }

        public InputPacket[] Snapshot()
        {
            lock (_gate)
                return _packets.ToArray();
        }

        public int Count { get { lock (_gate) return _packets.Count; } }
    }

    [Fact]
    public void Sender_KeyMouseButtonWheel_SendImmediatelyWithAuthoritativeHeldSnapshot()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);

        Assert.True(sender.SendKey(0x11, false, down: true));      // W down
        Assert.True(sender.SendKey(0x11, false, down: true));      // OS auto-repeat
        Assert.True(sender.SendKey(0x11, false, down: false));     // W up
        Assert.True(sender.SendMouseButton(MouseButton.X1, true));
        Assert.True(sender.SendMouseButton(MouseButton.X2, true));
        Assert.True(sender.SendMouseButton(MouseButton.X1, false));
        Assert.True(sender.SendMouseButton(MouseButton.X2, false));
        Assert.True(sender.SendMouseWheel(-120, 240));

        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(8, packets.Length);
        for (int i = 0; i < packets.Length; i++)
            Assert.Equal((uint)(i + 1), packets[i].InputSeq); // strict monotonic 1..8

        Assert.Equal(InputEventType.Key, packets[0].Events[0].Type);
        Assert.Equal((ushort)0x11, packets[0].Events[0].ScanCode);
        Assert.True(packets[0].Events[0].Down);
        Assert.False(packets[0].Events[0].Repeat);
        Assert.Equal(new ushort[] { 0x11 }, packets[0].HeldScanCodes);

        // Repeat detection: second down while held carries Repeat = true and keeps one snapshot entry.
        Assert.True(packets[1].Events[0].Down);
        Assert.True(packets[1].Events[0].Repeat);
        Assert.Equal(new ushort[] { 0x11 }, packets[1].HeldScanCodes);

        Assert.False(packets[2].Events[0].Down);
        Assert.Empty(packets[2].HeldScanCodes);

        // Held mouse-button bitmap follows down/up exactly.
        Assert.Equal((byte)MouseButtonMask.X1, packets[3].HeldMouseButtons);
        Assert.Equal((byte)(MouseButtonMask.X1 | MouseButtonMask.X2), packets[4].HeldMouseButtons);
        Assert.Equal((byte)MouseButtonMask.X2, packets[5].HeldMouseButtons);
        Assert.Equal((byte)0, packets[6].HeldMouseButtons);
        Assert.Equal((byte)MouseButton.X1, packets[3].Events[0].Button);
        Assert.Equal((byte)MouseButton.X2, packets[4].Events[0].Button);

        Assert.Equal(InputEventType.MouseWheel, packets[7].Events[0].Type);
        Assert.Equal((short)-120, packets[7].Events[0].DeltaX);
        Assert.Equal((short)240, packets[7].Events[0].DeltaY);

        Assert.Equal(0, sender.HeldKeyCount);
        Assert.Equal((byte)0, sender.HeldMouseButtons);
        Assert.Equal((uint)8, sender.InputSeq);
    }

    [Fact]
    public void Sender_ExtendedKeySnapshot_PacksExtendedFlagInHeldScanCodes()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);

        Assert.True(sender.SendKey(0x48, true, down: true)); // Up arrow, extended
        Assert.True(sender.SendKey(0x1D, false, down: true)); // Left Ctrl, non-extended, same scan code
        Assert.True(sender.IsKeyHeld(0x48, true));
        Assert.False(sender.IsKeyHeld(0x48, false));

        InputPacket second = collector.Snapshot()[1];
        Assert.Equal(new[] { InputKeyCode.Pack(0x48, true), InputKeyCode.Pack(0x1D, false) }, second.HeldScanCodes);
        Assert.Equal((ushort)0x8048, second.HeldScanCodes[0]);

        Assert.True(sender.SendKey(0x48, true, down: false));
        Assert.Equal(new[] { InputKeyCode.Pack(0x1D, false) }, collector.Snapshot()[2].HeldScanCodes);
        Assert.Equal(1, sender.HeldKeyCount);
    }

    [Fact]
    public void Sender_HeldState_CapsAtSixteenKeys()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);
        for (ushort i = 0; i < 20; i++)
            Assert.True(sender.SendKey((ushort)(0x10 + i), false, down: true));

        Assert.Equal(InputProtocol.MaxHeldKeys, sender.HeldKeyCount);
        InputPacket last = collector.Snapshot()[^1];
        Assert.Equal(InputProtocol.MaxHeldKeys, last.HeldScanCodes.Length);
    }

    [Fact]
    public void Sender_ReleaseAll_SendsDuplicatePacketsWithIncreasingSeq_AndClearsHeldState()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 5000);

        Assert.True(sender.SendKey(0x1E, false, down: true));
        Assert.True(sender.SendKey(0x48, true, down: true));
        Assert.True(sender.SendMouseButton(MouseButton.Left, true));
        Assert.True(sender.SendMouseButton(MouseButton.X2, true));
        // Create a pending coalesced move that ReleaseAll must drop.
        Assert.True(sender.SendMouseMoveRel(5, 5));
        Assert.True(sender.SendMouseMoveRel(6, 6));
        Assert.True(sender.HasPendingMove);
        int before = collector.Count;

        int sent = sender.ReleaseAll(sendDuplicate: true);
        Assert.Equal(2, sent);
        Assert.Equal(0, sender.HeldKeyCount);
        Assert.Equal((byte)0, sender.HeldMouseButtons);
        Assert.False(sender.HasPendingMove);

        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(before + 2, packets.Length);
        InputPacket first = packets[^2];
        InputPacket second = packets[^1];
        Assert.Equal(first.InputSeq + 1, second.InputSeq);
        foreach (InputPacket p in new[] { first, second })
        {
            Assert.Empty(p.HeldScanCodes);
            Assert.Equal((byte)0, p.HeldMouseButtons);
            Assert.Single(p.Events);
            Assert.Equal(InputEventType.ReleaseAll, p.Events[0].Type);
        }

        // Single-copy variant emits exactly one ReleaseAll packet.
        Assert.Equal(1, sender.ReleaseAll(sendDuplicate: false));
        InputPacket single = collector.Snapshot()[^1];
        Assert.Equal(second.InputSeq + 1, single.InputSeq);
        Assert.Equal(InputEventType.ReleaseAll, single.Events[0].Type);
        Assert.Equal(3, sender.ReleaseAllPackets);
    }

    [Fact]
    public void Sender_MouseMoveRel_FirstIsImmediate_ThenCoalescesAccumulatedDeltasViaFlushTimer()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 200.0);

        Assert.True(sender.SendMouseMoveRel(1, 2));
        Assert.Equal(1, collector.Count); // 0 ms immediate first move
        InputEvent first = collector.Snapshot()[0].Events[0];
        Assert.Equal(InputEventType.MouseMoveRel, first.Type);
        Assert.Equal((short)1, first.Dx);
        Assert.Equal((short)2, first.Dy);

        // Multiple moves inside the window are accumulated into one pending sample.
        Assert.True(sender.SendMouseMoveRel(3, 4));
        Assert.True(sender.SendMouseMoveRel(5, 6));
        Assert.True(sender.SendMouseMoveRel(-2, 1));
        Assert.True(sender.HasPendingMove);
        Assert.Equal(1, collector.Count);

        Assert.True(WaitUntil(() => collector.Count >= 2, 2000), "Coalesced move was not flushed by the timer.");
        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(2, packets.Length);
        InputEvent merged = packets[1].Events[0];
        Assert.Equal(InputEventType.MouseMoveRel, merged.Type);
        Assert.Equal((short)6, merged.Dx);  // 3 + 5 - 2
        Assert.Equal((short)11, merged.Dy); // 4 + 6 + 1
        Assert.Equal((uint)2, packets[1].InputSeq);
        Assert.True(sender.CoalescedMoveEvents >= 2);
        Assert.Equal(2, sender.MovePacketsSent);

        // Nothing else is emitted after the pending move flushed.
        Thread.Sleep(40);
        Assert.Equal(2, collector.Count);
    }

    [Fact]
    public void Sender_MouseMoveAbs_FirstIsImmediate_ThenLatestAbsolutePositionWins()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 200.0);

        Assert.True(sender.SendMouseMoveAbs(100, 200, 0));
        Assert.Equal(1, collector.Count);
        InputEvent first = collector.Snapshot()[0].Events[0];
        Assert.Equal(InputEventType.MouseMoveAbs, first.Type);
        Assert.Equal((ushort)100, first.NormX);
        Assert.Equal((ushort)200, first.NormY);

        Assert.True(sender.SendMouseMoveAbs(110, 210, 0));
        Assert.True(sender.SendMouseMoveAbs(120, 220, 0));
        Assert.True(sender.SendMouseMoveAbs(130, 230, 0));
        Assert.Equal(1, collector.Count);
        Assert.True(sender.HasPendingMove);

        Assert.True(WaitUntil(() => collector.Count >= 2, 2000), "Coalesced absolute move was not flushed.");
        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(2, packets.Length);
        InputEvent merged = packets[1].Events[0];
        Assert.Equal(InputEventType.MouseMoveAbs, merged.Type);
        Assert.Equal((ushort)130, merged.NormX); // latest position wins
        Assert.Equal((ushort)230, merged.NormY);
    }

    [Fact]
    public void Sender_ImmediateEvent_FlushesPendingMoveFirstToPreserveOrdering()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 5000.0);

        Assert.True(sender.SendMouseMoveRel(10, 10)); // immediate
        Assert.True(sender.SendMouseMoveRel(5, -5));  // pending
        Assert.True(sender.HasPendingMove);
        Assert.True(sender.SendMouseButton(MouseButton.Left, true)); // must flush move first, then click

        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(3, packets.Length);
        Assert.Equal(InputEventType.MouseMoveRel, packets[1].Events[0].Type);
        Assert.Equal((short)5, packets[1].Events[0].Dx);
        Assert.Equal((short)-5, packets[1].Events[0].Dy);
        Assert.Equal(InputEventType.MouseButton, packets[2].Events[0].Type);
        Assert.True(packets[2].Events[0].Down);
        Assert.Equal((byte)MouseButtonMask.Left, packets[2].HeldMouseButtons);
        Assert.False(sender.HasPendingMove);
    }

    [Fact]
    public void Sender_RelativeAccumulationOverflow_FlushesBeforeWrapping()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 5000.0);

        Assert.True(sender.SendMouseMoveRel(1, 0)); // immediate -> packet 1
        Assert.True(sender.SendMouseMoveRel(short.MaxValue - 10, 0)); // pending
        Assert.True(sender.SendMouseMoveRel(100, 0)); // overflow: flush pending, queue 100

        InputPacket[] afterOverflow = collector.Snapshot();
        Assert.Equal(2, afterOverflow.Length);
        Assert.Equal((short)(short.MaxValue - 10), afterOverflow[1].Events[0].Dx);
        Assert.Equal(1, sender.MoveOverflowFlushes);
        Assert.True(sender.HasPendingMove);

        Assert.True(sender.FlushPendingMove());
        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(3, packets.Length);
        Assert.Equal((short)100, packets[2].Events[0].Dx);
        Assert.Equal((short)0, packets[2].Events[0].Dy);
        Assert.Equal((uint)3, packets[2].InputSeq);
    }

    [Fact]
    public void Sender_HeartbeatTimer_FiresPeriodicallyWithHeldSnapshot_AndStopsOnDispose()
    {
        var collector = new PacketCollector();
        var sender = new ViewerInputSender(collector.Send, startHeartbeat: true, heartbeatIntervalMs: 25, moveCoalesceWindowMs: 0);
        try
        {
            Assert.True(sender.SendKey(0x2C, false, down: true)); // Z held; lease must keep it alive
            Assert.True(WaitUntil(() => collector.Snapshot().Count(p => p.Events.Length == 1 && p.Events[0].Type == InputEventType.InputHeartbeat) >= 3, 3000),
                "Expected at least three heartbeat packets.");

            InputPacket[] heartbeats = collector.Snapshot().Where(p => p.Events.Length == 1 && p.Events[0].Type == InputEventType.InputHeartbeat).ToArray();
            foreach (InputPacket hb in heartbeats)
                Assert.Contains(InputKeyCode.Pack(0x2C, false), hb.HeldScanCodes);
            Assert.True(sender.HeartbeatsAttempted >= 3);
        }
        finally
        {
            sender.Dispose();
        }

        int countAfterDispose = collector.Count;
        Thread.Sleep(120);
        Assert.Equal(countAfterDispose, collector.Count);
        Assert.False(sender.SendKey(0x1E, false, down: true));
        Assert.False(sender.SendHeartbeat());
    }

    [Fact]
    public void Sender_ThrowingSendDelegate_IsCountedAsFailure_AndTimerCallbacksNeverCrashProcess()
    {
        var sender = new ViewerInputSender(_ => throw new InvalidOperationException("simulated transport failure"),
            startHeartbeat: true, heartbeatIntervalMs: 15, moveCoalesceWindowMs: 0);
        try
        {
            Assert.False(sender.SendKey(0x1E, false, down: true));
            Assert.False(sender.SendMouseMoveRel(1, 1));
            Assert.False(sender.SendHeartbeat());
            Assert.True(sender.PacketsFailed >= 3, $"Expected failed packet counter to track throwing delegate; failed={sender.PacketsFailed}.");

            long failedBeforeTimer = sender.PacketsFailed;
            Assert.True(WaitUntil(() => sender.PacketsFailed >= failedBeforeTimer + 3, 3000),
                $"Heartbeat timer did not keep running after send exceptions; failed={sender.PacketsFailed}.");
            Assert.Equal(0, sender.PacketsSent);
            Assert.Equal(sender.PacketsAttempted - sender.PacketsSent, sender.PacketsFailed);
        }
        finally
        {
            sender.Dispose();
        }

        long failedAtDispose = sender.PacketsFailed;
        Thread.Sleep(80);
        Assert.Equal(failedAtDispose, sender.PacketsFailed);
    }

    [Fact]
    public async Task Sender_ConcurrentProducers_ProduceStrictlyOrderedUniqueSequences()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);

        const int threads = 4;
        const int pairsPerThread = 40;
        var tasks = new Task[threads];
        for (int t = 0; t < threads; t++)
        {
            ushort scan = (ushort)(0x10 + t);
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < pairsPerThread; i++)
                {
                    sender.SendKey(scan, false, down: true);
                    sender.SendKey(scan, false, down: false);
                    sender.SendMouseButton((MouseButton)(i % 5), i % 2 == 0);
                }
            });
        }
        await Task.WhenAll(tasks);

        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(threads * pairsPerThread * 3, packets.Length);
        for (int i = 0; i < packets.Length; i++)
        {
            Assert.Equal((uint)(i + 1), packets[i].InputSeq);
            Assert.InRange(packets[i].HeldScanCodes.Length, 0, InputProtocol.MaxHeldKeys);
        }
        Assert.Equal(packets.Length, (int)sender.PacketsSent);
        Assert.Equal(0L, sender.PacketsAttempted - sender.PacketsSent);
    }

    // =====================================================================
    // End-to-end: ViewerInputSender -> NativeStreamViewerClient -> UDP ->
    // NativeStreamHost -> InputStateReconciler -> mock IHostInputInjector
    // =====================================================================

    private sealed class IdleCaptureSource : IVideoCaptureSource
    {
        public int Width => 320;
        public int Height => 180;
        public int Fps => 30;
        public HostCodec RequestedCodec => HostCodec.H264;
        public HostCodec ActualCodec => HostCodec.H264;
        public bool IsHardware => false;
        public bool UsesGpuSurface => false;
        public string GpuName => "Test";
        public string EncoderName => "Test";
        public int TargetBitrate => 2_000_000;

        public EncodedFrameHandler? FrameEncoded { get; set; }
        public Action<CursorPosMessage>? OnCursorPosition { get; set; }
        public Action<CursorShapeMessage>? OnCursorShape { get; set; }
        public Action? OnCaptureIteration { get; set; }

        public void RequestKeyframe() { }
        public bool TrySetBitrate(int bitsPerSecond) => true;
        public Task RunAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
        public void Dispose() { }
    }

    private sealed class RecordingTimedInjector : IHostInputInjector
    {
        private readonly object _gate = new();
        private readonly List<InputEvent> _events = new();
        private readonly List<long> _eventTicks = new();
        private readonly HashSet<ushort> _heldKeys = new();
        private readonly Dictionary<int, long> _markerArrivals = new();
        private byte _heldMouseButtons;
        private int _releaseAllEvents;
        private int _heartbeatEvents;

        public bool Inject(ReadOnlySpan<InputEvent> events)
        {
            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                for (int i = 0; i < events.Length; i++)
                {
                    InputEvent ev = events[i];
                    _events.Add(ev);
                    _eventTicks.Add(now);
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
                        case InputEventType.MouseMoveRel:
                            // Latency markers use Dx = 1..200, unique per iteration.
                            if (ev.Dx >= 1 && ev.Dx <= 200 && !_markerArrivals.ContainsKey(ev.Dx))
                                _markerArrivals[ev.Dx] = now;
                            break;
                        case InputEventType.ReleaseAll:
                            _releaseAllEvents++;
                            _heldKeys.Clear();
                            _heldMouseButtons = 0;
                            break;
                        case InputEventType.InputHeartbeat:
                            _heartbeatEvents++;
                            break;
                    }
                }
            }
            return true;
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                _heldKeys.Clear();
                _heldMouseButtons = 0;
            }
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

        public byte HeldMouseButtons
        {
            get { lock (_gate) return _heldMouseButtons; }
        }

        public int ReleaseAllEventCount
        {
            get { lock (_gate) return _releaseAllEvents; }
        }

        public int HeartbeatEventCount
        {
            get { lock (_gate) return _heartbeatEvents; }
        }

        public int EventCount
        {
            get { lock (_gate) return _events.Count; }
        }

        public bool TryGetMarkerArrival(int dx, out long ticks)
        {
            lock (_gate)
                return _markerArrivals.TryGetValue(dx, out ticks);
        }

        public bool TryGetMarkerTick(int index, out long ticks)
        {
            lock (_gate)
            {
                if (index < 0 || index >= _eventTicks.Count)
                {
                    ticks = 0;
                    return false;
                }
                ticks = _eventTicks[index];
                return true;
            }
        }

        /// <summary>All dispatched events except InputHeartbeat, in injector order.</summary>
        public InputEvent[] NonHeartbeatEvents()
        {
            lock (_gate)
                return _events.Where(e => e.Type != InputEventType.InputHeartbeat).ToArray();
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

    [Fact]
    public void EndToEnd_ViewerInputSender_ToRealHost_MockInjector_200MovesAndAllInputTypes_100PercentExact_ZeroSticky()
    {
        var injector = new RecordingTimedInjector();
        var source = new IdleCaptureSource();
        NativeStreamHost? host = null;
        NativeStreamViewerClient? client = null;
        ViewerInputSender? sender = null;
        try
        {
            host = new NativeStreamHost(source, injector, udpPort: 0);
            host.RegisterSession(SessionId, SessionKey, new HostSessionOptions { LeaseTimeoutMs = 3000 });
            host.Start();

            client = new NativeStreamViewerClient(
                new IPEndPoint(IPAddress.Loopback, host.Port), SessionId, SessionKey,
                new ViewerClientOptions
                {
                    Width = 320,
                    Height = 180,
                    Fps = 30,
                    TargetBitrateKbps = 2000,
                    PingIntervalMs = 100,
                });
            client.Connect(TimeSpan.FromSeconds(10));
            Assert.True(client.Connected);

            // Heartbeat at 10 ms (production default is 500 ms) so the host lease is actively refreshed
            // during the measurement; coalescing window 0 so each measured packet is sent immediately.
            sender = new ViewerInputSender(client, startHeartbeat: true, heartbeatIntervalMs: 10, moveCoalesceWindowMs: 0.0);

            // ---- 200 relative-move packets with per-packet end-to-end latency -------------------
            const int moves = 200;
            var latenciesUs = new List<double>(moves);
            for (int i = 0; i < moves; i++)
            {
                int marker = i + 1;
                short dx = (short)marker;
                short dy = (short)(-marker * 2);
                long sendTicks = Stopwatch.GetTimestamp();
                Assert.True(sender.SendMouseMoveRel(dx, dy));
                Assert.True(WaitUntil(() => injector.TryGetMarkerArrival(marker, out _), 3000), $"Marker {marker} was not injected by the host.");
                Assert.True(injector.TryGetMarkerArrival(marker, out long injectTicks));
                double latencyUs = (injectTicks - sendTicks) * 1_000_000.0 / Stopwatch.Frequency;
                Assert.True(latencyUs >= 0, $"Negative latency {latencyUs} us for marker {marker}.");
                latenciesUs.Add(latencyUs);
            }

            // verify marker payloads were delivered byte-exact and 100% present.
            InputEvent[] firstMoves = injector.NonHeartbeatEvents().Where(e => e.Type == InputEventType.MouseMoveRel && e.Dx >= 1 && e.Dx <= 200).ToArray();
            Assert.Equal(moves, firstMoves.Length);
            for (int i = 0; i < moves; i++)
            {
                int marker = i + 1;
                InputEvent ev = firstMoves.Single(e => e.Dx == (short)marker);
                Assert.Equal((short)(-marker * 2), ev.Dy);
            }

            // ---- keyboard (normal + extended), five mouse buttons, both wheel axes ---------------
            // W down, UpArrow (extended) down
            Assert.True(sender.SendKey(0x11, false, down: true));
            Assert.True(sender.SendKey(0x48, true, down: true));
            Assert.True(WaitUntil(() => injector.NonHeartbeatEvents().Length >= moves + 2, 3000));
            InputEvent[] evs = injector.NonHeartbeatEvents();
            Assert.Equal(InputEventType.Key, evs[moves].Type);
            Assert.Equal((ushort)0x11, evs[moves].ScanCode);
            Assert.False(evs[moves].Extended);
            Assert.True(evs[moves].Down);
            Assert.Equal((ushort)0x48, evs[moves + 1].ScanCode);
            Assert.True(evs[moves + 1].Extended);
            Assert.True(evs[moves + 1].Down);

            // All five mouse buttons down/up, leaving Left held for the sticky-key test.
            (MouseButton Button, bool Down)[] buttonSeq =
            {
                (MouseButton.X1, true), (MouseButton.X1, false),
                (MouseButton.X2, true), (MouseButton.X2, false),
                (MouseButton.Right, true), (MouseButton.Right, false),
                (MouseButton.Middle, true), (MouseButton.Middle, false),
                (MouseButton.Left, true),
            };
            foreach ((MouseButton button, bool down) in buttonSeq)
                Assert.True(sender.SendMouseButton(button, down));
            Assert.True(WaitUntil(() => injector.NonHeartbeatEvents().Length >= moves + 2 + buttonSeq.Length, 3000));
            evs = injector.NonHeartbeatEvents();
            for (int i = 0; i < buttonSeq.Length; i++)
            {
                InputEvent ev = evs[moves + 2 + i];
                Assert.Equal(InputEventType.MouseButton, ev.Type);
                Assert.Equal((byte)buttonSeq[i].Button, ev.Button);
                Assert.Equal(buttonSeq[i].Down, ev.Down);
            }

            // Horizontal wheel left (-120) and vertical wheel up (+120).
            Assert.True(sender.SendMouseWheel(-120, 0));
            Assert.True(sender.SendMouseWheel(0, 120));
            Assert.True(WaitUntil(() => injector.NonHeartbeatEvents().Length >= moves + 2 + buttonSeq.Length + 2, 3000));
            evs = injector.NonHeartbeatEvents();
            InputEvent hWheel = evs[moves + 2 + buttonSeq.Length];
            InputEvent vWheel = evs[moves + 2 + buttonSeq.Length + 1];
            Assert.Equal(InputEventType.MouseWheel, hWheel.Type);
            Assert.Equal((short)-120, hWheel.DeltaX);
            Assert.Equal((short)0, hWheel.DeltaY);
            Assert.Equal(InputEventType.MouseWheel, vWheel.Type);
            Assert.Equal((short)0, vWheel.DeltaX);
            Assert.Equal((short)120, vWheel.DeltaY);

            // ---- pre-focus-loss held state ------------------------------------------------------
            Assert.Equal(2, sender.HeldKeyCount); // W + UpArrow
            Assert.Equal((byte)MouseButtonMask.Left, sender.HeldMouseButtons);
            Assert.Equal(3, injector.HeldInputCount);
            Assert.True(WaitUntil(() => injector.HeartbeatEventCount >= 1, 1000), "Expected at least one InputHeartbeat forwarded to the injector.");

            // ---- focus loss: duplicate ReleaseAll clears local held state + injector, zero sticky -
            uint seqBeforeRelease = sender.InputSeq;
            int sentReleasePackets = sender.ReleaseAll(sendDuplicate: true);
            Assert.Equal(2, sentReleasePackets);
            Assert.Equal(seqBeforeRelease + 2, sender.InputSeq);
            Assert.Equal(0, sender.HeldKeyCount);
            Assert.Equal((byte)0, sender.HeldMouseButtons);
            Assert.True(WaitUntil(() => injector.ReleaseAllEventCount >= 2, 3000), $"Expected 2 ReleaseAll events, got {injector.ReleaseAllEventCount}.");
            Assert.Equal(0, injector.HeldInputCount);
            Assert.Equal((byte)0, injector.HeldMouseButtons);

            // Stop timers for stable counters, then verify every packet sent was accepted and injected.
            sender.Dispose();
            Assert.True(WaitUntil(() => host.InputPacketsAccepted >= sender.PacketsAttempted, 3000),
                $"Host accepted {host.InputPacketsAccepted} of {sender.PacketsAttempted} packets.");
            Thread.Sleep(20);
            Assert.Equal(sender.PacketsAttempted, host.InputPacketsAccepted);
            Assert.Equal(0, (int)host.InputPacketsRejected);
            Assert.Equal(0, (int)host.InjectorFailures);
            Assert.Equal(0, (int)host.LeaseReleases);
            Assert.Equal(sender.PacketsSent, sender.PacketsAttempted);
            Assert.Equal(sender.PacketsSent, client.InputPacketsSent);
            Assert.Equal(host.InputEventsInjected, injector.EventCount);
            // Input channel must be owned by our session (single-input-owner policy).
            Assert.Equal(SessionId, host.InputOwnerSessionId);

            // ---- latency stats ------------------------------------------------------------------
            latenciesUs.Sort();
            double p50Us = Percentile(latenciesUs, 50);
            double p90Us = Percentile(latenciesUs, 90);
            double p99Us = Percentile(latenciesUs, 99);
            double maxUs = latenciesUs[^1];
            double avgUs = latenciesUs.Average();

            _output.WriteLine(
                $"input e2e: samples={latenciesUs.Count} p50={F(p50Us, "F1")}us p90={F(p90Us, "F1")}us p99={F(p99Us, "F1")}us max={F(maxUs, "F1")}us avg={F(avgUs, "F1")}us " +
                $"packetsSent={sender.PacketsSent} accepted={host.InputPacketsAccepted} rejected={host.InputPacketsRejected} eventsInjected={host.InputEventsInjected} " +
                $"releaseAll={injector.ReleaseAllEventCount} heartbeats={injector.HeartbeatEventCount} stickyHeld={injector.HeldInputCount}");

            Metrics.Record("viewer.input.e2e.samples", latenciesUs.Count.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.p50Us", F(p50Us, "F1"));
            Metrics.Record("viewer.input.e2e.p90Us", F(p90Us, "F1"));
            Metrics.Record("viewer.input.e2e.p99Us", F(p99Us, "F1"));
            Metrics.Record("viewer.input.e2e.maxUs", F(maxUs, "F1"));
            Metrics.Record("viewer.input.e2e.avgUs", F(avgUs, "F1"));
            Metrics.Record("viewer.input.e2e.p50Ms", F(p50Us / 1000.0, "F4"));
            Metrics.Record("viewer.input.e2e.p99Ms", F(p99Us / 1000.0, "F4"));
            Metrics.Record("viewer.input.e2e.packetsSent", sender.PacketsSent.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.packetsAccepted", host.InputPacketsAccepted.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.packetsRejected", host.InputPacketsRejected.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.eventsInjected", host.InputEventsInjected.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.markerDeliveryRate", $"{moves}/{moves} (100%)");
            Metrics.Record("viewer.input.e2e.releaseAllPackets", injector.ReleaseAllEventCount.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.stickyKeysAfterReleaseAll", injector.HeldInputCount.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.heartbeatsInjected", injector.HeartbeatEventCount.ToString(CultureInfo.InvariantCulture));
            Metrics.Record("viewer.input.e2e.metricsFile", Metrics.FilePath);

            // Generous anti-flake bounds for a busy CI box; recorded numbers are typically far lower.
            Assert.True(p50Us < 50_000, $"End-to-end input P50 too high: {p50Us:F1} us.");
            Assert.True(p99Us < 150_000, $"End-to-end input P99 too high: {p99Us:F1} us.");
        }
        finally
        {
            try { sender?.Dispose(); } catch { }
            try { client?.Dispose(); } catch { }
            try { host?.Dispose(); } catch { }
        }
    }
}
