using System;

namespace NexDesk.Stream.Core;

/// <summary>
/// Receiver-side Ch1 reconciler that guarantees sticky-key-free, loss-tolerant input delivery:
/// <list type="number">
/// <item>Stale / duplicate <c>InputSeq</c> values are discarded via a 64-bit wrap-safe processed
/// sequence window; a packet that arrives slightly out of order inside that window still gets its
/// one-shot incremental events dispatched, but never overwrites the newest held-state snapshot.</item>
/// <item>Incremental events of an accepted newest packet are dispatched in order.</item>
/// <item>The newest packet's held-key / held-mouse-button snapshot is reconciled against the tracked
/// state: any KeyUp/KeyDown/MouseUp/MouseDown lost to UDP loss is synthesized immediately.</item>
/// <item><see cref="CheckLeaseTimeout"/> releases every held key and mouse button once no packet has
/// arrived for <see cref="LeaseTimeoutMs"/> milliseconds (default 3000 ms).</item>
/// <item><see cref="Reset"/> releases all currently held keys/buttons and clears the sequence baseline
/// so a reconnected stream can restart from any sequence number.</item>
/// </list>
/// Single-consumer; not thread-safe.
/// </summary>
public sealed class InputStateReconciler
{
    public const long DefaultLeaseTimeoutMs = 3000;

    private enum SequenceDisposition
    {
        Rejected,
        Newest,
        LateInWindow,
    }

    private readonly ushort[] _heldKeys = new ushort[InputProtocol.MaxHeldKeys];
    private int _heldKeyCount;
    private byte _heldMouseButtons;
    private bool _hasReceivedPacket;
    private uint _lastInputSeq;
    private ulong _processedBits; // bit i (0..63) = sequence (_lastInputSeq - i) already processed
    private long _lastPacketAtMs;

    public InputStateReconciler(long leaseTimeoutMs = DefaultLeaseTimeoutMs)
    {
        if (leaseTimeoutMs < 1)
            throw new ArgumentOutOfRangeException(nameof(leaseTimeoutMs));
        LeaseTimeoutMs = leaseTimeoutMs;
    }

    /// <summary>Invoked for every event dispatched to the host injector (received and synthesized).</summary>
    public Action<InputEvent>? OnDispatch { get; set; }

    public long LeaseTimeoutMs { get; }
    public bool HasReceivedPacket => _hasReceivedPacket;
    public uint LastInputSeq => _lastInputSeq;
    public long LastPacketAtMs => _lastPacketAtMs;
    public int HeldKeyCount => _heldKeyCount;
    public byte HeldMouseButtons => _heldMouseButtons;

    /// <summary>True once the lease elapsed without a new accepted packet.</summary>
    public bool IsLeaseExpired(long nowMs) => _hasReceivedPacket && nowMs - _lastPacketAtMs >= LeaseTimeoutMs;

    /// <summary>
    /// Processes a deserialized input packet. Returns false (and changes nothing) for invalid packets,
    /// duplicate sequence numbers or sequences older than the 64-entry processed window. A valid
    /// in-window out-of-order packet dispatches its one-shot events but leaves the newest snapshot
    /// state untouched.
    /// </summary>
    public bool ProcessPacket(InputPacket packet, long nowMs)
    {
        if (!InputProtocol.Validate(packet))
            return false;
        SequenceDisposition disposition = AcceptSequence(packet.InputSeq, nowMs);
        if (disposition == SequenceDisposition.Rejected)
            return false;

        InputEvent[] events = packet.Events;
        if (disposition == SequenceDisposition.LateInWindow)
        {
            DispatchLateEvents(events);
            return true;
        }

        for (int i = 0; i < events.Length; i++)
            ApplyAndDispatch(in events[i]);
        ReconcileSnapshot(packet.HeldScanCodes, packet.HeldMouseButtons);
        return true;
    }

    /// <summary>
    /// Allocation-free hot-path overload: validates and reconciles a raw Ch1 wire payload directly.
    /// </summary>
    public bool ProcessPacket(ReadOnlySpan<byte> payload, long nowMs)
    {
        if (!InputProtocol.TryParse(payload, out InputPacketView view))
            return false;
        SequenceDisposition disposition = AcceptSequence(view.InputSeq, nowMs);
        if (disposition == SequenceDisposition.Rejected)
            return false;

        if (disposition == SequenceDisposition.LateInWindow)
        {
            Span<InputEvent> lateEvents = stackalloc InputEvent[InputProtocol.MaxEventsPerPacket];
            int count = 0;
            while (view.TryReadEvent(out InputEvent ev) && count < lateEvents.Length)
                lateEvents[count++] = ev;
            DispatchLateEvents(lateEvents.Slice(0, count));
            return true;
        }

        while (view.TryReadEvent(out InputEvent ev))
            ApplyAndDispatch(in ev);
        ReconcileSnapshot(view.HeldScanCodes, view.HeldMouseButtons);
        return true;
    }

    /// <summary>
    /// Handles a micro-reordered late packet without ever breaking held-state invariants:
    /// - Stateless incremental events (MouseMoveRel, MouseMoveAbs, MouseWheel, Heartbeat) are dispatched.
    /// - Unpaired Key/MouseButton down or up events and ReleaseAll are dropped because a newer packet's
    ///   snapshot already authoritatively owns the current held state (preventing stuck keys or lost holds).
    /// - Same-packet complete down+up tap pairs for keys/buttons NOT currently held are dispatched as a
    ///   matched pair so quick clicks/taps in a late packet are not lost and leave zero stuck state.
    /// </summary>
    private void DispatchLateEvents(ReadOnlySpan<InputEvent> events)
    {
        Span<bool> consumed = stackalloc bool[InputProtocol.MaxEventsPerPacket];
        for (int i = 0; i < events.Length; i++)
        {
            if (consumed[i])
                continue;
            ref readonly InputEvent ev = ref events[i];
            switch (ev.Type)
            {
                case InputEventType.MouseMoveRel:
                case InputEventType.MouseMoveAbs:
                case InputEventType.MouseWheel:
                case InputEventType.InputHeartbeat:
                    Dispatch(in ev);
                    break;
                case InputEventType.Key:
                    if (ev.Down)
                    {
                        ushort code = InputKeyCode.Pack(ev.ScanCode, ev.Extended);
                        if (IndexOfHeldKey(code) < 0)
                        {
                            for (int j = i + 1; j < events.Length; j++)
                            {
                                if (!consumed[j] && events[j].Type == InputEventType.Key &&
                                    !events[j].Down &&
                                    InputKeyCode.Pack(events[j].ScanCode, events[j].Extended) == code)
                                {
                                    consumed[j] = true;
                                    Dispatch(in ev);
                                    Dispatch(in events[j]);
                                    break;
                                }
                            }
                        }
                    }
                    break;
                case InputEventType.MouseButton:
                    if (ev.Down)
                    {
                        byte bit = (byte)(1 << ev.Button);
                        if ((_heldMouseButtons & bit) == 0)
                        {
                            for (int j = i + 1; j < events.Length; j++)
                            {
                                if (!consumed[j] && events[j].Type == InputEventType.MouseButton &&
                                    !events[j].Down && events[j].Button == ev.Button)
                                {
                                    consumed[j] = true;
                                    Dispatch(in ev);
                                    Dispatch(in events[j]);
                                    break;
                                }
                            }
                        }
                    }
                    break;
                case InputEventType.ReleaseAll:
                    break;
            }
        }
    }

    /// <summary>
    /// Releases every tracked key and mouse button, clears the held state and resets the sequence
    /// baseline so a reconnected stream can start again from any InputSeq (including 0).
    /// </summary>
    public void Reset()
    {
        Span<ushort> releasedKeys = stackalloc ushort[InputProtocol.MaxHeldKeys];
        int releasedKeyCount = _heldKeyCount;
        for (int i = 0; i < releasedKeyCount; i++)
            releasedKeys[i] = _heldKeys[i];
        byte releasedMouse = _heldMouseButtons;

        _heldKeyCount = 0;
        Array.Clear(_heldKeys, 0, _heldKeys.Length);
        _heldMouseButtons = 0;
        _hasReceivedPacket = false;
        _lastInputSeq = 0;
        _processedBits = 0;
        _lastPacketAtMs = 0;

        for (int i = releasedKeyCount - 1; i >= 0; i--)
        {
            ushort code = releasedKeys[i];
            Dispatch(InputEvent.Key(InputKeyCode.GetScanCode(code), InputKeyCode.IsExtended(code), down: false));
        }
        if (releasedMouse != 0)
        {
            for (int b = 0; b < 5; b++)
            {
                byte bit = (byte)(1 << b);
                if ((releasedMouse & bit) != 0)
                    Dispatch(InputEvent.MouseButton((MouseButton)b, down: false));
            }
        }
    }

    /// <summary>
    /// Checks the safety lease. When expired, dispatches releases for every tracked key and mouse
    /// button, clears the tracked state and returns true if anything was released.
    /// </summary>
    public bool CheckLeaseTimeout(long nowMs)
    {
        if (!IsLeaseExpired(nowMs))
            return false;

        bool released = false;
        for (int i = _heldKeyCount - 1; i >= 0; i--)
        {
            ushort code = _heldKeys[i];
            RemoveHeldKeyAt(i);
            Dispatch(InputEvent.Key(InputKeyCode.GetScanCode(code), InputKeyCode.IsExtended(code), down: false));
            released = true;
        }
        if (_heldMouseButtons != 0)
        {
            byte mask = _heldMouseButtons;
            for (int b = 0; b < 5; b++)
            {
                byte bit = (byte)(1 << b);
                if ((mask & bit) != 0)
                {
                    _heldMouseButtons &= (byte)~bit;
                    Dispatch(InputEvent.MouseButton((MouseButton)b, down: false));
                    released = true;
                }
            }
        }
        return released;
    }

    private SequenceDisposition AcceptSequence(uint inputSeq, long nowMs)
    {
        if (!_hasReceivedPacket)
        {
            _hasReceivedPacket = true;
            _lastInputSeq = inputSeq;
            _lastPacketAtMs = nowMs;
            _processedBits = 1UL;
            return SequenceDisposition.Newest;
        }

        int delta = unchecked((int)(inputSeq - _lastInputSeq));
        if (delta > 0)
        {
            if (delta >= 64)
                _processedBits = 1UL;
            else
                _processedBits = (_processedBits << delta) | 1UL;
            _lastInputSeq = inputSeq;
            _lastPacketAtMs = nowMs;
            return SequenceDisposition.Newest;
        }
        if (delta == 0)
            return SequenceDisposition.Rejected;

        long distance = -(long)delta;
        if (distance >= 64)
            return SequenceDisposition.Rejected;

        ulong bit = 1UL << (int)distance;
        if ((_processedBits & bit) != 0)
            return SequenceDisposition.Rejected;
        _processedBits |= bit;
        return SequenceDisposition.LateInWindow;
    }

    private void ApplyAndDispatch(in InputEvent ev)
    {
        switch (ev.Type)
        {
            case InputEventType.Key:
            {
                ushort code = InputKeyCode.Pack(ev.ScanCode, ev.Extended);
                if (ev.Down)
                {
                    // Track before dispatching. If 16 distinct keys are already tracked and this press is
                    // for a 17th key, drop the press instead of dispatching an untrackable key that could
                    // never be released by snapshot reconciliation or the lease timeout.
                    if (AddHeldKey(code))
                        Dispatch(in ev);
                    else if (IndexOfHeldKey(code) >= 0)
                        Dispatch(in ev); // repeat / duplicate press of an already tracked key
                    return;
                }
                RemoveHeldKey(code);
                Dispatch(in ev);
                return;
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
                _heldKeyCount = 0;
                _heldMouseButtons = 0;
                break;
        }
        Dispatch(in ev);
    }

    private void ReconcileSnapshot(ReadOnlySpan<ushort> snapshotKeys, byte snapshotMouseButtons)
    {
        // 1) Release keys that are no longer held on the client (lost KeyUp or missed ReleaseAll).
        for (int i = _heldKeyCount - 1; i >= 0; i--)
        {
            ushort code = _heldKeys[i];
            if (!SnapshotContains(snapshotKeys, code))
            {
                RemoveHeldKeyAt(i);
                Dispatch(InputEvent.Key(InputKeyCode.GetScanCode(code), InputKeyCode.IsExtended(code), down: false));
            }
        }
        // 2) Press keys the client holds but the host never saw pressed (lost KeyDown).
        for (int i = 0; i < snapshotKeys.Length; i++)
        {
            ushort code = snapshotKeys[i];
            if (AddHeldKey(code))
                Dispatch(InputEvent.Key(InputKeyCode.GetScanCode(code), InputKeyCode.IsExtended(code), down: true));
        }

        // 3) Reconcile mouse buttons: releases first, then presses.
        byte target = (byte)(snapshotMouseButtons & (byte)MouseButtonMask.All);
        byte releases = (byte)(_heldMouseButtons & ~target);
        byte presses = (byte)(target & ~_heldMouseButtons);
        for (int b = 0; b < 5; b++)
        {
            byte bit = (byte)(1 << b);
            if ((releases & bit) != 0)
            {
                _heldMouseButtons &= (byte)~bit;
                Dispatch(InputEvent.MouseButton((MouseButton)b, down: false));
            }
        }
        for (int b = 0; b < 5; b++)
        {
            byte bit = (byte)(1 << b);
            if ((presses & bit) != 0)
            {
                _heldMouseButtons |= bit;
                Dispatch(InputEvent.MouseButton((MouseButton)b, down: true));
            }
        }
    }

    private static bool SnapshotContains(ReadOnlySpan<ushort> snapshot, ushort code)
    {
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i] == code)
                return true;
        }
        return false;
    }

    private int IndexOfHeldKey(ushort code)
    {
        for (int i = 0; i < _heldKeyCount; i++)
        {
            if (_heldKeys[i] == code)
                return i;
        }
        return -1;
    }

    private bool AddHeldKey(ushort code)
    {
        if (IndexOfHeldKey(code) >= 0)
            return false;
        if (_heldKeyCount >= _heldKeys.Length)
            return false;
        _heldKeys[_heldKeyCount++] = code;
        return true;
    }

    private bool RemoveHeldKey(ushort code)
    {
        int index = IndexOfHeldKey(code);
        if (index < 0)
            return false;
        RemoveHeldKeyAt(index);
        return true;
    }

    private void RemoveHeldKeyAt(int index)
    {
        int last = --_heldKeyCount;
        _heldKeys[index] = _heldKeys[last];
        _heldKeys[last] = 0;
    }

    private void Dispatch(in InputEvent ev) => OnDispatch?.Invoke(ev);
}
