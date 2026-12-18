using System;
using System.Diagnostics;
using System.Threading;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Viewer;

/// <summary>Non-blocking sink for one serialized Ch1 input payload.</summary>
public delegate bool ViewerInputPacketSender(ReadOnlySpan<byte> payload);

/// <summary>
/// High-frequency, zero-delay Ch1 input engine for the native viewer.
/// <list type="bullet">
/// <item>Maintains the client-authoritative held state (up to 16 packed scan codes + 5 mouse
/// buttons) and a monotonic <see cref="InputSeq"/> echoed in every packet snapshot so the host
/// reconciler can never leave a key or button stuck.</item>
/// <item>Key / mouse-button / wheel / ReleaseAll events are encoded into a stack buffer with
/// <see cref="InputProtocol.TrySerialize"/> and sent immediately (0 ms, no batching timer).</item>
/// <item>High-report-rate mouse movement is coalesced independently: the first move is sent
/// immediately, further moves arriving within the coalesce window (default 2 ms) merge into one
/// pending movement (latest absolute position wins, relative deltas accumulate) flushed by a
/// one-shot timer. This keeps a 1000 Hz mouse responsive without flooding the UDP queue.</item>
/// <item>A lightweight background timer sends an <see cref="InputEventType.InputHeartbeat"/>
/// every 500 ms so the host's 3000 ms safety lease never expires during idle periods.</item>
/// <item><see cref="ReleaseAll"/> clears local held state and sends two back-to-back packets with
/// increasing sequence numbers so a single lost datagram can never leave remote keys stuck.</item>
/// </list>
/// Fully thread-safe: all state transitions and packet emission happen under one short lock.
/// </summary>
public sealed class ViewerInputSender : IDisposable
{
    public const int MaxHeldKeys = InputProtocol.MaxHeldKeys;
    public const int DefaultHeartbeatIntervalMs = 500;
    public const double DefaultMoveCoalesceWindowMs = 2.0;

    private readonly object _gate = new();
    private readonly ViewerInputPacketSender _send;
    private readonly int _heartbeatIntervalMs;
    private readonly double _moveCoalesceWindowMs;
    private readonly long _coalesceWindowTicks;
    private readonly Timer _moveTimer;
    private readonly Timer? _heartbeatTimer;

    // Client-authoritative held state.
    private readonly ushort[] _heldKeys = new ushort[MaxHeldKeys];
    private int _heldKeyCount;
    private byte _heldMouseButtons;

    // Exact-length cached arrays so the hot path never resizes snapshots / event arrays.
    private readonly ushort[][] _heldKeySnapshots = new ushort[MaxHeldKeys + 1][];
    private readonly InputEvent[][] _eventArrays = new InputEvent[InputProtocol.MaxEventsPerPacket + 1][];
    private readonly InputEvent[] _singleEvent = new InputEvent[1];

    private uint _inputSeq;
    private bool _disposed;

    // Independent coalescing state for mouse movement.
    private bool _hasPendingMove;
    private bool _pendingMoveIsAbs;
    private ushort _pendingAbsX;
    private ushort _pendingAbsY;
    private byte _pendingAbsDisplay;
    private int _pendingRelDx;
    private int _pendingRelDy;
    private long _lastMoveSendTicks;
    private bool _moveFlushScheduled;

    // Telemetry.
    private long _packetsAttempted;
    private long _packetsSent;
    private long _packetsFailed;
    private long _movePacketsSent;
    private long _coalescedMoveEvents;
    private long _moveOverflowFlushes;
    private long _heartbeatsAttempted;
    private long _releaseAllPackets;

    public ViewerInputSender(
        ViewerInputPacketSender sendPacket,
        bool startHeartbeat = true,
        int heartbeatIntervalMs = DefaultHeartbeatIntervalMs,
        double moveCoalesceWindowMs = DefaultMoveCoalesceWindowMs)
    {
        _send = sendPacket ?? throw new ArgumentNullException(nameof(sendPacket));
        if (heartbeatIntervalMs < 1)
            throw new ArgumentOutOfRangeException(nameof(heartbeatIntervalMs), "Heartbeat interval must be positive.");
        if (double.IsNaN(moveCoalesceWindowMs) || moveCoalesceWindowMs < 0)
            throw new ArgumentOutOfRangeException(nameof(moveCoalesceWindowMs), "Move coalesce window must be non-negative.");

        _heartbeatIntervalMs = heartbeatIntervalMs;
        _moveCoalesceWindowMs = moveCoalesceWindowMs;
        _coalesceWindowTicks = (long)(Stopwatch.Frequency * moveCoalesceWindowMs / 1000.0);

        for (int i = 0; i <= MaxHeldKeys; i++)
            _heldKeySnapshots[i] = new ushort[i];
        for (int i = 1; i <= InputProtocol.MaxEventsPerPacket; i++)
            _eventArrays[i] = new InputEvent[i];

        _moveTimer = new Timer(OnMoveTimer, null, Timeout.Infinite, Timeout.Infinite);
        if (startHeartbeat)
            _heartbeatTimer = new Timer(OnHeartbeatTimer, null, heartbeatIntervalMs, heartbeatIntervalMs);
    }

    /// <summary>Convenience constructor bound directly to a live viewer client.</summary>
    public ViewerInputSender(
        NativeStreamViewerClient client,
        bool startHeartbeat = true,
        int heartbeatIntervalMs = DefaultHeartbeatIntervalMs,
        double moveCoalesceWindowMs = DefaultMoveCoalesceWindowMs)
        : this(CreateClientSender(client), startHeartbeat, heartbeatIntervalMs, moveCoalesceWindowMs)
    {
    }

    private static ViewerInputPacketSender CreateClientSender(NativeStreamViewerClient client)
    {
        if (client is null)
            throw new ArgumentNullException(nameof(client));
        return payload => client.SendInputPacket(payload);
    }

    // ---------------------------------------------------------------------
    // State / telemetry
    // ---------------------------------------------------------------------

    /// <summary>Last assigned packet sequence number (monotonic, wraps modulo 2^32).</summary>
    public uint InputSeq
    {
        get { lock (_gate) return _inputSeq; }
    }

    public int HeldKeyCount
    {
        get { lock (_gate) return _heldKeyCount; }
    }

    public byte HeldMouseButtons
    {
        get { lock (_gate) return _heldMouseButtons; }
    }

    public bool HasPendingMove
    {
        get { lock (_gate) return _hasPendingMove; }
    }

    public int HeartbeatIntervalMs => _heartbeatIntervalMs;
    public double MoveCoalesceWindowMs => _moveCoalesceWindowMs;

    public long PacketsAttempted => Interlocked.Read(ref _packetsAttempted);
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    public long PacketsFailed => Interlocked.Read(ref _packetsFailed);
    public long MovePacketsSent => Interlocked.Read(ref _movePacketsSent);
    public long CoalescedMoveEvents => Interlocked.Read(ref _coalescedMoveEvents);
    public long MoveOverflowFlushes => Interlocked.Read(ref _moveOverflowFlushes);
    public long HeartbeatsAttempted => Interlocked.Read(ref _heartbeatsAttempted);
    public long ReleaseAllPackets => Interlocked.Read(ref _releaseAllPackets);

    /// <summary>Returns a snapshot copy of the packed scan codes currently held by the client.</summary>
    public ushort[] GetHeldScanCodes()
    {
        lock (_gate)
        {
            var copy = new ushort[_heldKeyCount];
            Array.Copy(_heldKeys, copy, _heldKeyCount);
            return copy;
        }
    }

    public bool IsKeyHeld(ushort scanCode, bool extended)
    {
        ushort packed = InputKeyCode.Pack(scanCode, extended);
        lock (_gate)
            return IndexOfHeldKeyLocked(packed) >= 0;
    }

    public bool IsMouseButtonHeld(MouseButton button)
    {
        if ((byte)button > (byte)MouseButton.X2)
            return false;
        lock (_gate)
            return (_heldMouseButtons & (1 << (int)button)) != 0;
    }

    // ---------------------------------------------------------------------
    // Immediate events (0 ms send)
    // ---------------------------------------------------------------------

    public bool SendKey(ushort scanCode, bool extended, bool down, bool repeat = false)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            FlushPendingMoveLocked(Stopwatch.GetTimestamp());

            ushort packed = InputKeyCode.Pack(scanCode, extended);
            int index = IndexOfHeldKeyLocked(packed);
            if (down)
            {
                if (index >= 0)
                    repeat = true; // OS auto-repeat: the key is already held in our snapshot.
                else if (_heldKeyCount < MaxHeldKeys)
                    _heldKeys[_heldKeyCount++] = packed;
            }
            else if (index >= 0)
            {
                int last = --_heldKeyCount;
                _heldKeys[index] = _heldKeys[last];
                _heldKeys[last] = 0;
            }

            _singleEvent[0] = InputEvent.Key(scanCode, extended, down, repeat);
            return SendPacketLocked(_singleEvent);
        }
    }

    public bool SendMouseButton(MouseButton button, bool down)
    {
        if ((byte)button > (byte)MouseButton.X2)
            return false;
        lock (_gate)
        {
            if (_disposed)
                return false;
            FlushPendingMoveLocked(Stopwatch.GetTimestamp());
            byte bit = (byte)(1 << (int)button);
            if (down)
                _heldMouseButtons |= bit;
            else
                _heldMouseButtons &= (byte)~bit;
            _singleEvent[0] = InputEvent.MouseButton(button, down);
            return SendPacketLocked(_singleEvent);
        }
    }

    public bool SendMouseWheel(short deltaX, short deltaY)
    {
        if (deltaX == 0 && deltaY == 0)
            return true;
        lock (_gate)
        {
            if (_disposed)
                return false;
            FlushPendingMoveLocked(Stopwatch.GetTimestamp());
            _singleEvent[0] = InputEvent.MouseWheel(deltaX, deltaY);
            return SendPacketLocked(_singleEvent);
        }
    }

    /// <summary>Immediately sends one heartbeat packet (held snapshot + InputHeartbeat event).</summary>
    public bool SendHeartbeat()
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            _heartbeatsAttempted++;
            _singleEvent[0] = InputEvent.Heartbeat();
            return SendPacketLocked(_singleEvent);
        }
    }

    // ---------------------------------------------------------------------
    // Coalesced mouse movement
    // ---------------------------------------------------------------------

    public bool SendMouseMoveAbs(ushort normX, ushort normY, byte displayIndex = 0)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            long now = Stopwatch.GetTimestamp();

            if (!_hasPendingMove && CanSendMoveImmediatelyLocked(now))
            {
                _lastMoveSendTicks = now;
                _movePacketsSent++;
                _singleEvent[0] = InputEvent.MouseMoveAbs(normX, normY, displayIndex);
                return SendPacketLocked(_singleEvent);
            }

            if (_hasPendingMove && !_pendingMoveIsAbs)
                FlushPendingMoveLocked(now); // abs/rel mode switch: preserve ordering.

            if (_hasPendingMove)
            {
                // Latest absolute position wins.
                _pendingAbsX = normX;
                _pendingAbsY = normY;
                _pendingAbsDisplay = displayIndex;
                _coalescedMoveEvents++;
            }
            else
            {
                _hasPendingMove = true;
                _pendingMoveIsAbs = true;
                _pendingAbsX = normX;
                _pendingAbsY = normY;
                _pendingAbsDisplay = displayIndex;
            }
            ScheduleMoveFlushLocked(now);
            return true;
        }
    }

    public bool SendMouseMoveRel(short dx, short dy)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            long now = Stopwatch.GetTimestamp();

            if (!_hasPendingMove && CanSendMoveImmediatelyLocked(now))
            {
                _lastMoveSendTicks = now;
                _movePacketsSent++;
                _singleEvent[0] = InputEvent.MouseMoveRel(dx, dy);
                return SendPacketLocked(_singleEvent);
            }

            if (_hasPendingMove && _pendingMoveIsAbs)
                FlushPendingMoveLocked(now); // abs/rel mode switch: preserve ordering.

            if (_hasPendingMove)
            {
                int ndx = _pendingRelDx + dx;
                int ndy = _pendingRelDy + dy;
                if (ndx < short.MinValue || ndx > short.MaxValue || ndy < short.MinValue || ndy > short.MaxValue)
                {
                    // Accumulated delta would overflow the wire format: flush what we have and queue the rest.
                    FlushPendingMoveLocked(now);
                    _moveOverflowFlushes++;
                    _hasPendingMove = true;
                    _pendingMoveIsAbs = false;
                    _pendingRelDx = dx;
                    _pendingRelDy = dy;
                }
                else
                {
                    _pendingRelDx = ndx;
                    _pendingRelDy = ndy;
                    _coalescedMoveEvents++;
                }
            }
            else
            {
                _hasPendingMove = true;
                _pendingMoveIsAbs = false;
                _pendingRelDx = dx;
                _pendingRelDy = dy;
            }
            ScheduleMoveFlushLocked(now);
            return true;
        }
    }

    /// <summary>Force-flushes any coalesced movement immediately (used by tests and before teardown).</summary>
    public bool FlushPendingMove()
    {
        lock (_gate)
        {
            if (_disposed || !_hasPendingMove)
                return true;
            return FlushPendingMoveLocked(Stopwatch.GetTimestamp());
        }
    }

    // ---------------------------------------------------------------------
    // Safety release
    // ---------------------------------------------------------------------

    /// <summary>
    /// Clears the local held state immediately and emits ReleaseAll packet(s) with strictly
    /// increasing <see cref="InputSeq"/>. By default two identical packets are sent so losing one
    /// datagram cannot leave remote keys or mouse buttons stuck.
    /// </summary>
    /// <returns>Number of packets that the transport accepted (0..2).</returns>
    public int ReleaseAll(bool sendDuplicate = true)
    {
        lock (_gate)
        {
            if (_disposed)
                return 0;

            _hasPendingMove = false;
            CancelMoveTimerLocked();
            _pendingRelDx = 0;
            _pendingRelDy = 0;
            Array.Clear(_heldKeys, 0, _heldKeys.Length);
            _heldKeyCount = 0;
            _heldMouseButtons = 0;

            _singleEvent[0] = InputEvent.ReleaseAll();
            int copies = sendDuplicate ? 2 : 1;
            int sent = 0;
            for (int i = 0; i < copies; i++)
            {
                if (SendPacketLocked(_singleEvent))
                    sent++;
            }
            _releaseAllPackets += sent;
            return sent;
        }
    }

    // ---------------------------------------------------------------------
    // Internal helpers
    // ---------------------------------------------------------------------

    private bool CanSendMoveImmediatelyLocked(long nowTicks)
        => _lastMoveSendTicks == 0 || nowTicks - _lastMoveSendTicks >= _coalesceWindowTicks;

    private bool SendPacketLocked(ReadOnlySpan<InputEvent> events)
    {
        int count = events.Length;
        if (count < 1 || count > InputProtocol.MaxEventsPerPacket)
            return false;

        InputEvent[] eventBuffer = _eventArrays[count];
        events.CopyTo(eventBuffer);
        ushort[] keySnapshot = _heldKeySnapshots[_heldKeyCount];
        if (_heldKeyCount > 0)
            _heldKeys.AsSpan(0, _heldKeyCount).CopyTo(keySnapshot);

        _inputSeq = unchecked(_inputSeq + 1);
        var packet = new InputPacket
        {
            InputSeq = _inputSeq,
            HeldMouseButtons = _heldMouseButtons,
            HeldScanCodes = keySnapshot,
            Events = eventBuffer,
        };

        Span<byte> buffer = stackalloc byte[PacketCodec.MaxPayloadLength];
        if (!InputProtocol.TrySerialize(packet, buffer, out int length))
            return false;

        _packetsAttempted++;
        bool ok;
        try
        {
            ok = _send(buffer.Slice(0, length));
        }
        catch
        {
            // External transport delegates may throw; never let it escape a timer callback or caller.
            ok = false;
        }
        if (ok)
            _packetsSent++;
        else
            _packetsFailed++;
        return ok;
    }

    private bool FlushPendingMoveLocked(long now)
    {
        if (!_hasPendingMove)
            return true;

        _hasPendingMove = false;
        CancelMoveTimerLocked();
        _lastMoveSendTicks = now;
        _movePacketsSent++;

        InputEvent ev = _pendingMoveIsAbs
            ? InputEvent.MouseMoveAbs(_pendingAbsX, _pendingAbsY, _pendingAbsDisplay)
            : InputEvent.MouseMoveRel((short)_pendingRelDx, (short)_pendingRelDy);
        _pendingRelDx = 0;
        _pendingRelDy = 0;
        _singleEvent[0] = ev;
        return SendPacketLocked(_singleEvent);
    }

    private void ScheduleMoveFlushLocked(long now)
    {
        if (_moveFlushScheduled)
            return;

        long dueTicks = _lastMoveSendTicks + _coalesceWindowTicks;
        long remainingTicks = dueTicks - now;
        if (remainingTicks < 1)
            remainingTicks = 1;
        int dueMs = (int)Math.Max(1, Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency));
        _moveFlushScheduled = true;
        try
        {
            _moveTimer.Change(dueMs, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            _moveFlushScheduled = false;
        }
    }

    private void CancelMoveTimerLocked()
    {
        if (!_moveFlushScheduled)
            return;
        _moveFlushScheduled = false;
        try
        {
            _moveTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Sender is being disposed.
        }
    }

    private void OnMoveTimer(object? state)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _moveFlushScheduled = false;
            if (_hasPendingMove)
                FlushPendingMoveLocked(Stopwatch.GetTimestamp());
        }
    }

    private void OnHeartbeatTimer(object? state)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _heartbeatsAttempted++;
            _singleEvent[0] = InputEvent.Heartbeat();
            SendPacketLocked(_singleEvent);
        }
    }

    private int IndexOfHeldKeyLocked(ushort packed)
    {
        for (int i = 0; i < _heldKeyCount; i++)
        {
            if (_heldKeys[i] == packed)
                return i;
        }
        return -1;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _hasPendingMove = false;
            Array.Clear(_heldKeys, 0, _heldKeys.Length);
            _heldKeyCount = 0;
            _heldMouseButtons = 0;
        }
        try
        {
            _moveTimer.Dispose();
        }
        catch
        {
            // Ignore timer teardown races.
        }
        try
        {
            _heartbeatTimer?.Dispose();
        }
        catch
        {
            // Ignore timer teardown races.
        }
    }
}
