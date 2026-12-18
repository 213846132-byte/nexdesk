using System;
using System.Buffers.Binary;
using NexDesk.Stream.Core;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class InputProtocolTests
{
    internal static InputPacket BuildSamplePacket(uint seq = 0x11223344)
    {
        return new InputPacket
        {
            InputSeq = seq,
            HeldMouseButtons = (byte)(MouseButtonMask.Left | MouseButtonMask.X1),
            HeldScanCodes = new[]
            {
                InputKeyCode.Pack(0x1E, false),
                InputKeyCode.Pack(0x4B, true),
            },
            Events = new[]
            {
                InputEvent.Key(0x1E, false, down: true),
                InputEvent.MouseMoveAbs(0xFFFF, 0x8000, 2),
                InputEvent.MouseMoveRel(-5, 7),
                InputEvent.MouseButton(MouseButton.X2, down: true),
                InputEvent.MouseWheel(-120, 240),
                InputEvent.ReleaseAll(),
                InputEvent.Heartbeat(),
            },
        };
    }

    [Fact]
    public void InputPacket_RoundTripsAllEventTypesAndSnapshot()
    {
        InputPacket packet = BuildSamplePacket();
        byte[] wire = InputProtocol.Serialize(packet);

        // Compact binary: 4 seq + 1 heldCount + 1 mouseMask + 4 heldKeys + 1 eventCount + event bodies.
        // Bodies: Key 4, MoveAbs 6, MoveRel 5, MouseButton 3, Wheel 5, ReleaseAll 1, Heartbeat 1 = 25.
        Assert.Equal(4 + 1 + 1 + 4 + 1 + 25, wire.Length);
        // Not JSON.
        Assert.NotEqual((byte)'{', wire[0]);
        Assert.Equal(0x44, wire[0]); // little-endian InputSeq
        Assert.Equal(0x33, wire[1]);

        Assert.True(InputProtocol.TryDeserialize(wire, out InputPacket? decoded));
        Assert.NotNull(decoded);
        InputPacket d = decoded!;
        Assert.Equal(packet.InputSeq, d.InputSeq);
        Assert.Equal(packet.HeldMouseButtons, d.HeldMouseButtons);
        Assert.Equal(packet.HeldScanCodes, d.HeldScanCodes);
        Assert.Equal(packet.Events, d.Events);

        Assert.True(InputProtocol.TryParse(wire, out InputPacketView view));
        Assert.Equal(packet.InputSeq, view.InputSeq);
        Assert.Equal(packet.HeldMouseButtons, view.HeldMouseButtons);
        Assert.Equal(packet.HeldScanCodes, view.HeldScanCodes.ToArray());
        Assert.Equal(packet.Events.Length, view.EventCount);
        for (int i = 0; i < packet.Events.Length; i++)
        {
            Assert.True(view.TryReadEvent(out InputEvent ev));
            Assert.Equal(packet.Events[i], ev);
        }
        Assert.False(view.TryReadEvent(out _));
    }

    [Fact]
    public void WireLayout_MatchesDocumentedByteOffsets()
    {
        var packet = new InputPacket
        {
            InputSeq = 0x0A0B0C0D,
            HeldMouseButtons = 0x05,
            HeldScanCodes = new[] { unchecked((ushort)0x804B), (ushort)0x001E },
            Events = new[]
            {
                InputEvent.Key(0x4B, extended: true, down: true, repeat: true),
                InputEvent.MouseMoveRel(-2, 300),
                InputEvent.MouseButton(MouseButton.Right, down: false),
                InputEvent.MouseWheel(1, -2),
            },
        };

        byte[] w = InputProtocol.Serialize(packet);
        Assert.Equal(0x0A0B0C0Du, BinaryPrimitives.ReadUInt32LittleEndian(w.AsSpan(0, 4)));
        Assert.Equal(2, w[4]);
        Assert.Equal(0x05, w[5]);
        Assert.Equal(0x804B, BinaryPrimitives.ReadUInt16LittleEndian(w.AsSpan(6, 2)));
        Assert.Equal(0x001E, BinaryPrimitives.ReadUInt16LittleEndian(w.AsSpan(8, 2)));
        Assert.Equal(4, w[10]);
        // Key event: type=1, scancode=0x004B, flags = Ext(1)|Down(2)|Repeat(4) = 7
        Assert.Equal((byte)InputEventType.Key, w[11]);
        Assert.Equal(0x4B, BinaryPrimitives.ReadUInt16LittleEndian(w.AsSpan(12, 2)));
        Assert.Equal(0x07, w[14]);
        // MouseMoveRel: type=3, dx=-2, dy=300
        Assert.Equal((byte)InputEventType.MouseMoveRel, w[15]);
        Assert.Equal(-2, BinaryPrimitives.ReadInt16LittleEndian(w.AsSpan(16, 2)));
        Assert.Equal(300, BinaryPrimitives.ReadInt16LittleEndian(w.AsSpan(18, 2)));
        // MouseButton: type=4, button=Right(1), down=0
        Assert.Equal((byte)InputEventType.MouseButton, w[20]);
        Assert.Equal((byte)MouseButton.Right, w[21]);
        Assert.Equal(0, w[22]);
        // MouseWheel: type=5, dx=1, dy=-2
        Assert.Equal((byte)InputEventType.MouseWheel, w[23]);
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(w.AsSpan(24, 2)));
        Assert.Equal(-2, BinaryPrimitives.ReadInt16LittleEndian(w.AsSpan(26, 2)));
        Assert.Equal(28, w.Length);
    }

    [Fact]
    public void MaxHeldKeysAndMaxEvents_RoundTrip()
    {
        var keys = new ushort[InputProtocol.MaxHeldKeys];
        for (int i = 0; i < keys.Length; i++)
            keys[i] = InputKeyCode.Pack((ushort)(0x10 + i), (i & 1) == 1);
        var events = new InputEvent[InputProtocol.MaxEventsPerPacket];
        for (int i = 0; i < events.Length; i++)
            events[i] = InputEvent.MouseMoveAbs((ushort)(i * 4000), (ushort)(65535 - i * 1000), (byte)i);

        var packet = new InputPacket
        {
            InputSeq = uint.MaxValue,
            HeldMouseButtons = (byte)MouseButtonMask.All,
            HeldScanCodes = keys,
            Events = events,
        };

        byte[] wire = InputProtocol.Serialize(packet);
        Assert.Equal(7 + 16 * 2 + 16 * 6, wire.Length);
        Assert.True(InputProtocol.TryDeserialize(wire, out InputPacket? decoded));
        Assert.Equal(keys, decoded!.HeldScanCodes);
        Assert.Equal(events, decoded.Events);
        Assert.Equal(uint.MaxValue, decoded.InputSeq);
    }

    [Fact]
    public void EmptySnapshotAndNoEvents_IsValidHeartbeatStylePacket()
    {
        var packet = new InputPacket { InputSeq = 1 };
        byte[] wire = InputProtocol.Serialize(packet);
        Assert.Equal(7, wire.Length);
        Assert.True(InputProtocol.TryDeserialize(wire, out InputPacket? decoded));
        Assert.Empty(decoded!.HeldScanCodes);
        Assert.Empty(decoded.Events);
        Assert.Equal(0, decoded.HeldMouseButtons);
    }

    [Fact]
    public void InvalidPackets_FailSerialization()
    {
        Assert.False(InputProtocol.TrySerialize(null, new byte[64], out _));

        var tooManyEvents = new InputPacket
        {
            Events = new InputEvent[InputProtocol.MaxEventsPerPacket + 1],
        };
        Assert.False(InputProtocol.TrySerialize(tooManyEvents, new byte[512], out _));
        Assert.Throws<ArgumentException>(() => InputProtocol.Serialize(tooManyEvents));

        var tooManyKeys = new InputPacket { HeldScanCodes = new ushort[InputProtocol.MaxHeldKeys + 1] };
        Assert.False(InputProtocol.TrySerialize(tooManyKeys, new byte[128], out _));

        var badMouseBits = new InputPacket { HeldMouseButtons = 0x20 };
        Assert.False(InputProtocol.TrySerialize(badMouseBits, new byte[64], out _));

        var badButton = new InputPacket { Events = new[] { InputEvent.MouseButton((MouseButton)5, true) } };
        Assert.False(InputProtocol.TrySerialize(badButton, new byte[64], out _));

        var badScanCode = new InputPacket { Events = new[] { InputEvent.Key(0x8000, false, true) } };
        Assert.False(InputProtocol.TrySerialize(badScanCode, new byte[64], out _));

        var unknownEvent = new InputPacket { Events = new[] { new InputEvent { Type = (InputEventType)99 } } };
        Assert.False(InputProtocol.TrySerialize(unknownEvent, new byte[64], out _));

        // Destination too small is a Try* failure, not an exception.
        Assert.False(InputProtocol.TrySerialize(BuildSamplePacket(), new byte[4], out _));
    }

    [Fact]
    public void MalformedWirePayloads_AreRejectedWithoutThrowing()
    {
        byte[] valid = InputProtocol.Serialize(BuildSamplePacket());

        for (int cut = 0; cut < valid.Length; cut++)
            Assert.False(InputProtocol.TryDeserialize(valid.AsSpan(0, cut), out _));
        Assert.False(InputProtocol.TryDeserialize(valid.Concat(new byte[] { 0 }).ToArray(), out _));

        Assert.False(InputProtocol.TryParse(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0 }, out _)); // 6 bytes < header

        // Held key count > 16.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 17, 0, 0 }.Concat(new byte[34]).ToArray(), out _));
        // Mouse button snapshot with unknown high bits.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0x20, 0 }, out _));
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0x80, 0 }, out _));
        // Event count > 16.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 17 }, out _));
        // Unknown event type.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 1, 99 }, out _));
        // Key event with reserved flag bit set.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 1, 1, 0x1E, 0x00, 0x08 }, out _));
        // Key scan code using the reserved extended-flag bit (bit 15).
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 1, 1, 0x00, 0x80, 0x02 }, out _));
        // Mouse button ordinal > 4.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 1, 4, 5, 1 }, out _));
        // Mouse button down byte other than 0/1.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 1, 4, 0, 2 }, out _));
        // Truncated event body.
        Assert.False(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 1, 2, 0xFF, 0xFF }, out _));

        // Valid manually crafted key event stays accepted.
        Assert.True(InputProtocol.TryParse(new byte[] { 1, 0, 0, 0, 0, 0, 1, 1, 0x1E, 0x00, 0x02 }, out InputPacketView view));
        Assert.Equal(1u, view.InputSeq);
        Assert.True(view.TryReadEvent(out InputEvent ev));
        Assert.Equal(InputEvent.Key(0x1E, false, true), ev);
    }

    [Fact]
    public void RandomGarbage_NeverThrows()
    {
        var rng = new Random(13579);
        byte[] buffer = new byte[256];
        for (int i = 0; i < 5000; i++)
        {
            int length = rng.Next(0, 160);
            rng.NextBytes(buffer.AsSpan(0, length));
            if (length >= 7)
            {
                buffer[4] = (byte)rng.Next(0, 20); // held key count sometimes in range
                buffer[5] &= 0x3F;                 // mouse mask sometimes in range
                int eventCountIndex = 6 + Math.Min(16, (int)buffer[4]) * 2;
                if (rng.Next(2) == 0 && eventCountIndex < length)
                    buffer[eventCountIndex] = (byte)rng.Next(0, 6);
            }
            if (InputProtocol.TryDeserialize(buffer.AsSpan(0, length), out InputPacket? packet))
            {
                // If the fuzzer happens to hit a valid payload, re-serialization must be stable.
                byte[] again = InputProtocol.Serialize(packet!);
                Assert.True(InputProtocol.TryDeserialize(again, out _));
            }
        }
    }

    [Fact]
    public void KeyCodePacking_PreservesExtendedFlag()
    {
        ushort normal = InputKeyCode.Pack(0x1E, false);
        ushort extended = InputKeyCode.Pack(0x1E, true);
        Assert.Equal(0x001E, normal);
        Assert.Equal(0x801E, extended);
        Assert.Equal(0x1E, InputKeyCode.GetScanCode(normal));
        Assert.Equal(0x1E, InputKeyCode.GetScanCode(extended));
        Assert.False(InputKeyCode.IsExtended(normal));
        Assert.True(InputKeyCode.IsExtended(extended));
    }
}
