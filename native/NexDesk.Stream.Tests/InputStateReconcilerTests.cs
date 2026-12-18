using System;
using System.Collections.Generic;
using System.Linq;
using NexDesk.Stream.Core;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class InputStateReconcilerTests
{
    private sealed class Harness
    {
        public InputStateReconciler Reconciler { get; }
        public List<InputEvent> Dispatched { get; } = new();

        public Harness(long leaseTimeoutMs = InputStateReconciler.DefaultLeaseTimeoutMs)
        {
            Reconciler = new InputStateReconciler(leaseTimeoutMs);
            Reconciler.OnDispatch = ev => Dispatched.Add(ev);
        }

        public List<InputEvent> Drain()
        {
            var copy = new List<InputEvent>(Dispatched);
            Dispatched.Clear();
            return copy;
        }
    }

    private static InputPacket Packet(uint seq, ushort[]? heldKeys = null, byte heldMouse = 0, params InputEvent[] events)
        => new InputPacket
        {
            InputSeq = seq,
            HeldScanCodes = heldKeys ?? Array.Empty<ushort>(),
            HeldMouseButtons = heldMouse,
            Events = events,
        };

    private static readonly ushort KeyA = InputKeyCode.Pack(0x1E, false);
    private static readonly ushort KeyArrowLeft = InputKeyCode.Pack(0x4B, true);

    [Fact]
    public void EventsAreDispatchedInOrder_AndHeldStateIsTracked()
    {
        var harness = new Harness();
        InputEvent[] events =
        {
            InputEvent.Key(0x1E, false, true),
            InputEvent.MouseButton(MouseButton.Left, true),
            InputEvent.MouseMoveRel(10, -5),
            InputEvent.MouseWheel(0, 120),
            InputEvent.MouseMoveAbs(32768, 65535, 1),
        };

        Assert.True(harness.Reconciler.ProcessPacket(Packet(1, new[] { KeyA }, (byte)MouseButtonMask.Left, events), 1000));
        Assert.Equal(events, harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)MouseButtonMask.Left, harness.Reconciler.HeldMouseButtons);
        Assert.Equal(1u, harness.Reconciler.LastInputSeq);
        Assert.True(harness.Reconciler.HasReceivedPacket);

        // KeyUp + MouseUp events move state first, so the matching snapshot needs no synthesized events.
        InputEvent[] releaseEvents =
        {
            InputEvent.Key(0x1E, false, false),
            InputEvent.MouseButton(MouseButton.Left, false),
        };
        Assert.True(harness.Reconciler.ProcessPacket(Packet(2, Array.Empty<ushort>(), 0, releaseEvents), 1016));
        Assert.Equal(releaseEvents, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal(0, harness.Reconciler.HeldMouseButtons);
    }

    [Fact]
    public void RawPayloadOverload_MatchesObjectOverload()
    {
        InputPacket[] packets =
        {
            Packet(1, new[] { KeyA }, (byte)MouseButtonMask.Left, InputEvent.Key(0x1E, false, true), InputEvent.MouseButton(MouseButton.Left, true)),
            Packet(2, new[] { KeyA, KeyArrowLeft }, (byte)(MouseButtonMask.Left | MouseButtonMask.Right)), // snapshot drift -> synthesized
            Packet(3, Array.Empty<ushort>(), 0), // releases both keys and buttons
        };

        var viaObjects = new Harness();
        var viaBytes = new Harness();
        foreach (InputPacket packet in packets)
        {
            Assert.True(viaObjects.Reconciler.ProcessPacket(packet, 0));
            byte[] wire = InputProtocol.Serialize(packet);
            Assert.True(viaBytes.Reconciler.ProcessPacket(wire, 0));
        }

        Assert.Equal(viaObjects.Dispatched, viaBytes.Dispatched);
        Assert.Equal(viaObjects.Reconciler.HeldKeyCount, viaBytes.Reconciler.HeldKeyCount);
        Assert.Equal(viaObjects.Reconciler.HeldMouseButtons, viaBytes.Reconciler.HeldMouseButtons);
    }

    [Fact]
    public void OutOfOrderAndDuplicateSequences_AreDiscardedOrDispatchedLateInWindowWithoutStateRegression()
    {
        var harness = new Harness();
        Assert.True(harness.Reconciler.ProcessPacket(Packet(100, new[] { KeyA }, 0, InputEvent.Key(0x1E, false, true)), 100));
        harness.Drain();
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);

        // Duplicate of the newest sequence is rejected.
        Assert.False(harness.Reconciler.ProcessPacket(Packet(100, Array.Empty<ushort>(), 0), 101));
        // Too-old sequence (64 behind the newest) is outside the processed window and rejected.
        Assert.False(harness.Reconciler.ProcessPacket(Packet(36, Array.Empty<ushort>(), 0, InputEvent.Key(0x1E, false, false)), 102));
        Assert.Empty(harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((uint)100, harness.Reconciler.LastInputSeq);
        Assert.Equal(100, harness.Reconciler.LastPacketAtMs);

        // Slightly out-of-order packet (99, one behind): its one-shot events are dispatched, but its
        // stale empty snapshot must not release the newest held key nor rewind LastInputSeq.
        InputEvent[] lateEvents =
        {
            InputEvent.MouseMoveRel(5, -3),
            InputEvent.MouseButton(MouseButton.Left, true),
            InputEvent.MouseButton(MouseButton.Left, false),
        };
        Assert.True(harness.Reconciler.ProcessPacket(Packet(99, Array.Empty<ushort>(), 0, lateEvents), 103));
        Assert.Equal(lateEvents, harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)0, harness.Reconciler.HeldMouseButtons);
        Assert.Equal((uint)100, harness.Reconciler.LastInputSeq);
        Assert.Equal(100, harness.Reconciler.LastPacketAtMs);

        // Replaying the same late sequence is rejected as a duplicate.
        Assert.False(harness.Reconciler.ProcessPacket(Packet(99, Array.Empty<ushort>(), 0, InputEvent.MouseMoveRel(1, 1)), 104));
        Assert.Empty(harness.Drain());

        // Distance 63 (left edge of the window) is still accepted as late; state remains untouched.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(37, Array.Empty<ushort>(), 0, InputEvent.MouseWheel(0, 120)), 105));
        Assert.Equal(new[] { InputEvent.MouseWheel(0, 120) }, harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((uint)100, harness.Reconciler.LastInputSeq);

        // Next newer packet advances the baseline and its empty snapshot releases the tracked key.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(101), 106));
        Assert.Equal(new[] { InputEvent.Key(0x1E, false, false) }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal((uint)101, harness.Reconciler.LastInputSeq);
        Assert.Equal(106, harness.Reconciler.LastPacketAtMs);
    }

    [Fact]
    public void SequenceWrapAround_IsHandledAsMonotonic()
    {
        var harness = new Harness();
        Assert.True(harness.Reconciler.ProcessPacket(Packet(uint.MaxValue - 1), 0));
        // One behind the newest is accepted as a late in-window packet (once), then rejected as duplicate.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(uint.MaxValue - 2), 1));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(uint.MaxValue - 2), 1));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(uint.MaxValue - 1), 2));
        Assert.True(harness.Reconciler.ProcessPacket(Packet(uint.MaxValue), 3));
        Assert.True(harness.Reconciler.ProcessPacket(Packet(0), 4));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(uint.MaxValue), 5));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(0), 6));
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1), 7));
        Assert.Equal(1u, harness.Reconciler.LastInputSeq);
        // 64 behind the newest across the wrap boundary is too old and rejected.
        Assert.False(harness.Reconciler.ProcessPacket(Packet(unchecked(1u - 64u)), 8));
        Assert.Equal(1u, harness.Reconciler.LastInputSeq);
    }

    [Fact]
    public void MicroReorderedSeq2ThenSeq1_DispatchesClicksAndRelativeMove_WithoutRewindingSnapshot_AndResetRestartsAtZero()
    {
        var harness = new Harness();
        // seq=2 arrives first: newest snapshot holds KeyA and the right mouse button.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(2, new[] { KeyA }, (byte)MouseButtonMask.Right), 100));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x1E, false, true),
            InputEvent.MouseButton(MouseButton.Right, true),
        }, harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)MouseButtonMask.Right, harness.Reconciler.HeldMouseButtons);

        // seq=1 arrives late with relative motion and a complete left-button click (not conflicting with held Right).
        InputEvent[] seq1Events =
        {
            InputEvent.MouseMoveRel(9, -4),
            InputEvent.MouseButton(MouseButton.Left, true),
            InputEvent.MouseButton(MouseButton.Left, false),
        };
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1, Array.Empty<ushort>(), 0, seq1Events), 101));
        Assert.Equal(seq1Events, harness.Drain()); // no events lost, no snapshot-synthesized releases
        Assert.Equal(1, harness.Reconciler.HeldKeyCount); // newest snapshot not rewound
        Assert.Equal((byte)MouseButtonMask.Right, harness.Reconciler.HeldMouseButtons);
        Assert.Equal((uint)2, harness.Reconciler.LastInputSeq);

        // Duplicate late packet is rejected silently.
        Assert.False(harness.Reconciler.ProcessPacket(Packet(1, Array.Empty<ushort>(), 0, InputEvent.MouseMoveRel(1, 1)), 102));
        Assert.Empty(harness.Drain());

        // Raw payload overload follows the same late-in-window semantics (seq=0 is two behind seq=2).
        byte[] lateWire = InputProtocol.Serialize(Packet(0, new[] { KeyArrowLeft }, 0, InputEvent.MouseWheel(0, -120)));
        Assert.True(harness.Reconciler.ProcessPacket(lateWire, 103));
        Assert.Equal(new[] { InputEvent.MouseWheel(0, -120) }, harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount); // stale snapshot ignored
        Assert.False(harness.Reconciler.ProcessPacket(lateWire, 104)); // duplicate via raw overload rejected
        Assert.Empty(harness.Drain());
        Assert.Equal((uint)2, harness.Reconciler.LastInputSeq);

        // Reset releases all tracked keys/buttons safely and clears the sequence baseline.
        harness.Reconciler.Reset();
        Assert.Equal(new[]
        {
            InputEvent.Key(0x1E, false, false),
            InputEvent.MouseButton(MouseButton.Right, false),
        }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)0, harness.Reconciler.HeldMouseButtons);
        Assert.False(harness.Reconciler.HasReceivedPacket);
        Assert.Equal(0u, harness.Reconciler.LastInputSeq);
        Assert.Equal(0, harness.Reconciler.LastPacketAtMs);

        // A reconnected stream can restart from seq=0 and works normally.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(0, new[] { KeyA }, (byte)MouseButtonMask.Left,
            InputEvent.Key(0x1E, false, true), InputEvent.MouseMoveRel(1, 2)), 500));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x1E, false, true),
            InputEvent.MouseMoveRel(1, 2),
            InputEvent.MouseButton(MouseButton.Left, true), // snapshot synthesizes the held mouse button
        }, harness.Drain());
        Assert.Equal((uint)0, harness.Reconciler.LastInputSeq);
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)MouseButtonMask.Left, harness.Reconciler.HeldMouseButtons);

        // Duplicate after restart is rejected, next sequence advances and releases via snapshot.
        Assert.False(harness.Reconciler.ProcessPacket(Packet(0), 501));
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1, Array.Empty<ushort>(), 0), 502));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x1E, false, false),
            InputEvent.MouseButton(MouseButton.Left, false),
        }, harness.Drain());
        Assert.Equal((uint)1, harness.Reconciler.LastInputSeq);
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)0, harness.Reconciler.HeldMouseButtons);

        // Reset with nothing held dispatches nothing and allows seq=0 again.
        harness.Reconciler.Reset();
        Assert.Empty(harness.Drain());
        Assert.False(harness.Reconciler.HasReceivedPacket);
        Assert.True(harness.Reconciler.ProcessPacket(Packet(0), 600));
        Assert.Equal((uint)0, harness.Reconciler.LastInputSeq);
    }

    [Fact]
    public void LostKeyUp_IsHealedByNextPacketsSnapshot()
    {
        var harness = new Harness();
        // Packet 1 presses A.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1, new[] { KeyA }, 0, InputEvent.Key(0x1E, false, true)), 0));
        Assert.Equal(new[] { InputEvent.Key(0x1E, false, true) }, harness.Drain());

        // Packet 2 (which contained KeyUp A) is lost on the wire.
        // Packet 3 arrives with no events and an empty held snapshot: reconciler must synthesize KeyUp A.
        byte[] packet3 = InputProtocol.Serialize(Packet(3, Array.Empty<ushort>(), 0));
        Assert.True(harness.Reconciler.ProcessPacket(packet3, 32));
        Assert.Equal(new[] { InputEvent.Key(0x1E, false, false) }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal(0, harness.Reconciler.HeldMouseButtons);

        // Snapshot with a key the host never saw pressed (lost KeyDown) synthesizes KeyDown.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(4, new[] { KeyA }, 0), 48));
        Assert.Equal(new[] { InputEvent.Key(0x1E, false, true) }, harness.Drain());

        // Consistent snapshot with no events produces no duplicate press.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(5, new[] { KeyA }, 0), 64));
        Assert.Empty(harness.Drain());

        // Adding an extended key to the snapshot synthesizes an extended KeyDown.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(6, new[] { KeyA, KeyArrowLeft }, 0), 80));
        Assert.Equal(new[] { InputEvent.Key(0x4B, true, true) }, harness.Drain());

        // Dropping A from the snapshot releases A only; the extended key stays held.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(7, new[] { KeyArrowLeft }, 0), 96));
        Assert.Equal(new[] { InputEvent.Key(0x1E, false, false) }, harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        harness.Drain();

        // Extended-key KeyUp carries the extended flag as well.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(8, Array.Empty<ushort>(), 0), 112));
        Assert.Equal(new[] { InputEvent.Key(0x4B, true, false) }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
    }

    [Fact]
    public void LostKeyDown_AndLostMouseEvents_AreHealedBySnapshot()
    {
        var harness = new Harness();
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1), 0));

        // Lost KeyDown + lost mouse downs: the snapshot alone presses them.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(2, new[] { KeyArrowLeft }, (byte)(MouseButtonMask.Left | MouseButtonMask.X2)), 16));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x4B, true, true),
            InputEvent.MouseButton(MouseButton.Left, true),
            InputEvent.MouseButton(MouseButton.X2, true),
        }, harness.Drain());
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)(MouseButtonMask.Left | MouseButtonMask.X2), harness.Reconciler.HeldMouseButtons);

        // Snapshot switches to Right only: releases first (Left, X2), then press Right.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(3, Array.Empty<ushort>(), (byte)MouseButtonMask.Right), 32));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x4B, true, false),
            InputEvent.MouseButton(MouseButton.Left, false),
            InputEvent.MouseButton(MouseButton.X2, false),
            InputEvent.MouseButton(MouseButton.Right, true),
        }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)MouseButtonMask.Right, harness.Reconciler.HeldMouseButtons);

        // Explicit event brings state in sync, so the snapshot does not duplicate it.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(4, Array.Empty<ushort>(), 0, InputEvent.MouseButton(MouseButton.Right, false)), 48));
        Assert.Equal(new[] { InputEvent.MouseButton(MouseButton.Right, false) }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldMouseButtons);
    }

    [Fact]
    public void ReleaseAll_ClearsTrackedStateAndIsDispatched()
    {
        var harness = new Harness();
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1, new[] { KeyA }, (byte)MouseButtonMask.Left, InputEvent.Key(0x1E, false, true), InputEvent.MouseButton(MouseButton.Left, true)), 0));
        harness.Drain();

        Assert.True(harness.Reconciler.ProcessPacket(Packet(2, Array.Empty<ushort>(), 0, InputEvent.ReleaseAll()), 10));
        Assert.Equal(new[] { InputEvent.ReleaseAll() }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal(0, harness.Reconciler.HeldMouseButtons);

        // After ReleaseAll nothing remains that a lease check could release.
        Assert.False(harness.Reconciler.CheckLeaseTimeout(100_000));
        Assert.Empty(harness.Drain());
    }

    [Fact]
    public void LeaseTimeout_ReleasesAllHeldKeysAndButtons_Once()
    {
        var harness = new Harness();
        InputEvent[] pressEvents =
        {
            InputEvent.Key(0x1E, false, true),
            InputEvent.Key(0x4B, true, true),
            InputEvent.MouseButton(MouseButton.Left, true),
            InputEvent.MouseButton(MouseButton.X1, true),
        };
        Assert.True(harness.Reconciler.ProcessPacket(
            Packet(1, new[] { KeyA, KeyArrowLeft }, (byte)(MouseButtonMask.Left | MouseButtonMask.X1), pressEvents),
            1000));
        harness.Drain();
        Assert.Equal(2, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)(MouseButtonMask.Left | MouseButtonMask.X1), harness.Reconciler.HeldMouseButtons);

        Assert.False(harness.Reconciler.IsLeaseExpired(3999));
        Assert.False(harness.Reconciler.CheckLeaseTimeout(3999));
        Assert.Empty(harness.Drain());

        Assert.True(harness.Reconciler.IsLeaseExpired(4000)); // 3000 ms after last packet at t=1000
        Assert.True(harness.Reconciler.CheckLeaseTimeout(4000));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x4B, true, false),
            InputEvent.Key(0x1E, false, false),
            InputEvent.MouseButton(MouseButton.Left, false),
            InputEvent.MouseButton(MouseButton.X1, false),
        }, harness.Drain());
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
        Assert.Equal(0, harness.Reconciler.HeldMouseButtons);

        // Repeated lease checks must not emit duplicate releases.
        Assert.False(harness.Reconciler.CheckLeaseTimeout(4001));
        Assert.False(harness.Reconciler.CheckLeaseTimeout(99_999));
        Assert.Empty(harness.Drain());

        // A later packet re-presses whatever its snapshot says is held, and the lease works again.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(2, new[] { KeyA }, (byte)MouseButtonMask.Left), 5000));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x1E, false, true),
            InputEvent.MouseButton(MouseButton.Left, true),
        }, harness.Drain());
        Assert.False(harness.Reconciler.CheckLeaseTimeout(7999));
        Assert.True(harness.Reconciler.CheckLeaseTimeout(8000));
        Assert.Equal(new[]
        {
            InputEvent.Key(0x1E, false, false),
            InputEvent.MouseButton(MouseButton.Left, false),
        }, harness.Drain());
    }

    [Fact]
    public void Heartbeat_KeepsLeaseAlive_AndIsDispatched()
    {
        var harness = new Harness(leaseTimeoutMs: 500);
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1, new[] { KeyA }, 0, InputEvent.Key(0x1E, false, true)), 0));
        harness.Drain();

        Assert.True(harness.Reconciler.ProcessPacket(Packet(2, new[] { KeyA }, 0, InputEvent.Heartbeat()), 400));
        Assert.Equal(new[] { InputEvent.Heartbeat() }, harness.Drain());
        Assert.False(harness.Reconciler.CheckLeaseTimeout(899)); // 499 ms since heartbeat at t=400
        Assert.True(harness.Reconciler.CheckLeaseTimeout(900));  // 500 ms since heartbeat at t=400
        Assert.Equal(new[] { InputEvent.Key(0x1E, false, false) }, harness.Drain());
    }

    [Fact]
    public void HeldKeyCapacity_OverflowPressIsDropped_SoNoKeyCanStick()
    {
        var harness = new Harness();
        var sixteenKeys = new ushort[InputProtocol.MaxHeldKeys];
        for (int i = 0; i < sixteenKeys.Length; i++)
            sixteenKeys[i] = InputKeyCode.Pack((ushort)(0x10 + i), false);

        // Snapshot alone presses 16 keys (synthesized KeyDown for each).
        Assert.True(harness.Reconciler.ProcessPacket(Packet(1, sixteenKeys, 0), 0));
        List<InputEvent> pressed = harness.Drain();
        Assert.Equal(16, pressed.Count);
        Assert.All(pressed, e => Assert.True(e.Type == InputEventType.Key && e.Down));
        Assert.Equal(16, harness.Reconciler.HeldKeyCount);

        // A 17th distinct KeyDown event overflows the 16-key tracking capacity: it must be dropped, never
        // dispatched as an untracked press (which snapshot reconciliation could never release).
        ushort overflowKey = InputKeyCode.Pack(0x2C, false); // PrintScreen, not part of the snapshot
        Assert.True(harness.Reconciler.ProcessPacket(Packet(2, sixteenKeys, 0, InputEvent.Key(0x2C, false, down: true)), 16));
        Assert.Empty(harness.Drain()); // event dropped, snapshot unchanged
        Assert.Equal(16, harness.Reconciler.HeldKeyCount);

        // Repeats of an already tracked key are still dispatched.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(3, sixteenKeys, 0, InputEvent.Key(0x10, false, down: true, repeat: true)), 32));
        Assert.Single(harness.Drain());

        // Snapshot empties: all 16 tracked keys are released exactly once, nothing stays stuck.
        Assert.True(harness.Reconciler.ProcessPacket(Packet(4, Array.Empty<ushort>(), 0), 48));
        List<InputEvent> released = harness.Drain();
        Assert.Equal(16, released.Count);
        Assert.All(released, e => Assert.True(e.Type == InputEventType.Key && !e.Down));
        Assert.Equal(16, released.Select(e => InputKeyCode.Pack(e.ScanCode, e.Extended)).Distinct().Count());
        Assert.DoesNotContain(released, e => InputKeyCode.Pack(e.ScanCode, e.Extended) == overflowKey);
        Assert.Equal(0, harness.Reconciler.HeldKeyCount);
    }

    [Fact]
    public void InvalidPackets_AreRejected_WithoutTouchingState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputStateReconciler(0));
        var harness = new Harness();
        Assert.True(harness.Reconciler.ProcessPacket(Packet(5, new[] { KeyA }, (byte)MouseButtonMask.Left, InputEvent.Key(0x1E, false, true)), 100));
        harness.Drain();

        Assert.False(harness.Reconciler.ProcessPacket((InputPacket)null!, 110));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(6, Array.Empty<ushort>(), 0x20), 110));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(6, new ushort[17], 0), 110));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(6, Array.Empty<ushort>(), 0, new InputEvent[17]), 110));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(6, Array.Empty<ushort>(), 0, new InputEvent { Type = (InputEventType)99 }), 110));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(6, Array.Empty<ushort>(), 0, InputEvent.MouseButton((MouseButton)5, true)), 110));
        Assert.False(harness.Reconciler.ProcessPacket(Packet(6, Array.Empty<ushort>(), 0, InputEvent.Key(0x8000, false, true)), 110));
        Assert.False(harness.Reconciler.ProcessPacket(new InputPacket { InputSeq = 6, HeldScanCodes = null!, Events = null! }, 110));

        // Raw malformed payloads.
        Assert.False(harness.Reconciler.ProcessPacket(ReadOnlySpan<byte>.Empty, 110));
        Assert.False(harness.Reconciler.ProcessPacket(new byte[] { 6, 0, 0, 0, 0, 0x20, 0 }, 110));
        Assert.False(harness.Reconciler.ProcessPacket(new byte[] { 6, 0, 0, 0, 0, 0, 1, 99 }, 110));
        Assert.False(harness.Reconciler.ProcessPacket(new byte[] { 6, 0, 0, 0, 0 }, 110));

        Assert.Empty(harness.Drain());
        Assert.Equal(5u, harness.Reconciler.LastInputSeq);
        Assert.Equal(100, harness.Reconciler.LastPacketAtMs);
        Assert.Equal(1, harness.Reconciler.HeldKeyCount);
        Assert.Equal((byte)MouseButtonMask.Left, harness.Reconciler.HeldMouseButtons);
    }

    [Fact]
    public void CrossPacketMicroReordering_NeverSticksKeysOrDropsHolds()
    {
        // Scenario A: seq=2 (KeyUp A, empty snapshot) arrives before seq=1 (KeyDown A, snapshot=[A]).
        // Unpaired KeyDown in late seq=1 must NOT be dispatched, preventing a permanently stuck A key.
        var a = new Harness();
        Assert.True(a.Reconciler.ProcessPacket(Packet(2, Array.Empty<ushort>(), 0, InputEvent.Key(0x1E, false, down: false)), 20));
        a.Drain();
        Assert.True(a.Reconciler.ProcessPacket(Packet(1, new[] { KeyA }, 0, InputEvent.Key(0x1E, false, down: true)), 25));
        Assert.Empty(a.Drain());
        Assert.Equal(0, a.Reconciler.HeldKeyCount);

        // Scenario B: seq=2 (KeyDown A, snapshot=[A]) arrives before seq=1 (KeyUp A, empty snapshot).
        // Unpaired KeyUp in late seq=1 must NOT release A while seq=2 holds it.
        var b = new Harness();
        Assert.True(b.Reconciler.ProcessPacket(Packet(2, new[] { KeyA }, 0, InputEvent.Key(0x1E, false, down: true)), 20));
        Assert.Equal(new[] { InputEvent.Key(0x1E, false, down: true) }, b.Drain());
        Assert.True(b.Reconciler.ProcessPacket(Packet(1, Array.Empty<ushort>(), 0, InputEvent.Key(0x1E, false, down: false)), 25));
        Assert.Empty(b.Drain());
        Assert.Equal(1, b.Reconciler.HeldKeyCount);

        // Scenario C: Mouse left button up/down split across packets arrives out of order.
        var c = new Harness();
        Assert.True(c.Reconciler.ProcessPacket(Packet(2, Array.Empty<ushort>(), 0, InputEvent.MouseButton(MouseButton.Left, down: false)), 20));
        c.Drain();
        Assert.True(c.Reconciler.ProcessPacket(Packet(1, Array.Empty<ushort>(), (byte)MouseButtonMask.Left, InputEvent.MouseButton(MouseButton.Left, down: true)), 25));
        Assert.Empty(c.Drain());
        Assert.Equal(0, c.Reconciler.HeldMouseButtons);

        // Same-packet complete click + relative move in late seq=1 still dispatches cleanly (span overload too).
        var d = new Harness();
        Assert.True(d.Reconciler.ProcessPacket(Packet(2, Array.Empty<ushort>(), 0), 20));
        d.Drain();
        byte[] wire = InputProtocol.Serialize(Packet(1, Array.Empty<ushort>(), 0,
            InputEvent.MouseMoveRel(12, -4),
            InputEvent.MouseButton(MouseButton.Left, down: true),
            InputEvent.MouseButton(MouseButton.Left, down: false)));
        Assert.True(d.Reconciler.ProcessPacket(wire.AsSpan(), 25));
        Assert.Equal(new[]
        {
            InputEvent.MouseMoveRel(12, -4),
            InputEvent.MouseButton(MouseButton.Left, down: true),
            InputEvent.MouseButton(MouseButton.Left, down: false),
        }, d.Drain());
        Assert.Equal(0, d.Reconciler.HeldMouseButtons);
    }
}
