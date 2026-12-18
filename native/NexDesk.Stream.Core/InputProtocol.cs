using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NexDesk.Stream.Core;

/// <summary>Bit positions of <see cref="InputPacket.HeldMouseButtons"/> / the wire snapshot byte.</summary>
[Flags]
public enum MouseButtonMask : byte
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Middle = 1 << 2,
    X1 = 1 << 3,
    X2 = 1 << 4,
    All = Left | Right | Middle | X1 | X2,
}

public enum MouseButton : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4,
}

public enum InputEventType : byte
{
    Key = 1,
    MouseMoveAbs = 2,
    MouseMoveRel = 3,
    MouseButton = 4,
    MouseWheel = 5,
    ReleaseAll = 6,
    InputHeartbeat = 7,
}

/// <summary>
/// Packs a key into the 16-bit "held scan code" snapshot entry: bits 0..14 hold the scan code,
/// bit 15 holds the extended-key flag. Real PC scan codes fit easily in 15 bits, so the
/// extended flag survives round-trips in the HeldScanCodes snapshot.
/// </summary>
public static class InputKeyCode
{
    public const ushort ExtendedFlag = 0x8000;
    public const ushort ScanCodeMask = 0x7FFF;

    public static ushort Pack(ushort scanCode, bool extended) => (ushort)((scanCode & ScanCodeMask) | (extended ? ExtendedFlag : 0));
    public static ushort GetScanCode(ushort packed) => (ushort)(packed & ScanCodeMask);
    public static bool IsExtended(ushort packed) => (packed & ExtendedFlag) != 0;
}

/// <summary>
/// Allocation-free value representation of a single Ch1 input event. Unused fields stay at their
/// default value depending on <see cref="Type"/>; use the static factory methods to build events.
/// </summary>
public readonly struct InputEvent : IEquatable<InputEvent>
{
    public InputEventType Type { get; init; }

    // Key
    public ushort ScanCode { get; init; }
    public bool Extended { get; init; }
    public bool Down { get; init; }
    public bool Repeat { get; init; }

    // MouseMoveAbs
    public ushort NormX { get; init; }
    public ushort NormY { get; init; }
    public byte DisplayIndex { get; init; }

    // MouseMoveRel
    public short Dx { get; init; }
    public short Dy { get; init; }

    // MouseButton
    public byte Button { get; init; }

    // MouseWheel
    public short DeltaX { get; init; }
    public short DeltaY { get; init; }

    public static InputEvent Key(ushort scanCode, bool extended, bool down, bool repeat = false)
        => new InputEvent { Type = InputEventType.Key, ScanCode = scanCode, Extended = extended, Down = down, Repeat = repeat };

    public static InputEvent MouseMoveAbs(ushort normX, ushort normY, byte displayIndex = 0)
        => new InputEvent { Type = InputEventType.MouseMoveAbs, NormX = normX, NormY = normY, DisplayIndex = displayIndex };

    public static InputEvent MouseMoveRel(short dx, short dy)
        => new InputEvent { Type = InputEventType.MouseMoveRel, Dx = dx, Dy = dy };

    public static InputEvent MouseButton(MouseButton button, bool down)
        => new InputEvent { Type = InputEventType.MouseButton, Button = (byte)button, Down = down };

    public static InputEvent MouseWheel(short deltaX, short deltaY)
        => new InputEvent { Type = InputEventType.MouseWheel, DeltaX = deltaX, DeltaY = deltaY };

    public static InputEvent ReleaseAll() => new InputEvent { Type = InputEventType.ReleaseAll };

    public static InputEvent Heartbeat() => new InputEvent { Type = InputEventType.InputHeartbeat };

    public bool Equals(InputEvent other)
        => Type == other.Type
           && ScanCode == other.ScanCode
           && Extended == other.Extended
           && Down == other.Down
           && Repeat == other.Repeat
           && NormX == other.NormX
           && NormY == other.NormY
           && DisplayIndex == other.DisplayIndex
           && Dx == other.Dx
           && Dy == other.Dy
           && Button == other.Button
           && DeltaX == other.DeltaX
           && DeltaY == other.DeltaY;

    public override bool Equals(object? obj) => obj is InputEvent other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Type);
        hash.Add(ScanCode);
        hash.Add(Extended);
        hash.Add(Down);
        hash.Add(Repeat);
        hash.Add(NormX);
        hash.Add(NormY);
        hash.Add(DisplayIndex);
        hash.Add(Dx);
        hash.Add(Dy);
        hash.Add(Button);
        hash.Add(DeltaX);
        hash.Add(DeltaY);
        return hash.ToHashCode();
    }

    public static bool operator ==(InputEvent left, InputEvent right) => left.Equals(right);
    public static bool operator !=(InputEvent left, InputEvent right) => !left.Equals(right);
}

/// <summary>
/// Ch1 input datagram: a monotonic sequence number, the client's actual held-key/mouse-button
/// snapshot, and up to 16 incremental events since the previous datagram.
/// </summary>
public sealed class InputPacket
{
    public uint InputSeq { get; init; }

    /// <summary>Bit mask of <see cref="MouseButtonMask"/> values currently held by the client.</summary>
    public byte HeldMouseButtons { get; init; }

    /// <summary>Packed key identities currently held (see <see cref="InputKeyCode"/>), at most 16 entries.</summary>
    public ushort[] HeldScanCodes { get; init; } = Array.Empty<ushort>();

    /// <summary>Incremental events in delivery order, at most 16 entries.</summary>
    public InputEvent[] Events { get; init; } = Array.Empty<InputEvent>();
}

/// <summary>
/// Zero-allocation read-only view over a validated Ch1 payload. The spans alias the payload and
/// are only valid while the underlying buffer is alive.
/// </summary>
public ref struct InputPacketView
{
    private readonly ReadOnlySpan<byte> _eventBytes;
    private int _eventOffset;
    private int _eventsRead;

    internal InputPacketView(uint inputSeq, byte heldMouseButtons, ReadOnlySpan<ushort> heldScanCodes, int eventCount, ReadOnlySpan<byte> eventBytes)
    {
        InputSeq = inputSeq;
        HeldMouseButtons = heldMouseButtons;
        HeldScanCodes = heldScanCodes;
        EventCount = eventCount;
        _eventBytes = eventBytes;
        _eventOffset = 0;
        _eventsRead = 0;
    }

    public uint InputSeq { get; }
    public byte HeldMouseButtons { get; }
    public ReadOnlySpan<ushort> HeldScanCodes { get; }
    public int EventCount { get; }

    public bool TryReadEvent(out InputEvent ev)
    {
        if (_eventsRead >= EventCount)
        {
            ev = default;
            return false;
        }
        if (!InputProtocol.TryReadEvent(_eventBytes, ref _eventOffset, out ev))
            return false;
        _eventsRead++;
        return true;
    }
}

/// <summary>
/// Compact binary Ch1 input codec (never JSON). Wire layout (little-endian):
/// <code>
/// 0      uint   InputSeq
/// 4      byte   HeldKeyCount (0..16)
/// 5      byte   HeldMouseButtons (bit0 Left, bit1 Right, bit2 Middle, bit3 X1, bit4 X2)
/// 6      ushort[HeldKeyCount] packed held keys (InputKeyCode)
/// ...    byte   EventCount (0..16)
/// ...    event stream: byte type + body
/// </code>
/// Event bodies: Key [ushort ScanCode, byte flags(bit0 Ext, bit1 Down, bit2 Repeat)],
/// MouseMoveAbs [ushort NormX, ushort NormY, byte DisplayIndex], MouseMoveRel [short Dx, short Dy],
/// MouseButton [byte Button, byte Down(0/1)], MouseWheel [short DeltaX, short DeltaY],
/// ReleaseAll [], InputHeartbeat [].
/// </summary>
public static class InputProtocol
{
    public const int MaxHeldKeys = 16;
    public const int MaxEventsPerPacket = 16;
    public const int HeaderSize = 7; // seq(4) + heldKeyCount(1) + heldMouseButtons(1) + eventCount(1)
    private const byte KnownMouseMask = (byte)MouseButtonMask.All;

    public static bool TrySerialize(InputPacket? packet, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (!TryMeasure(packet, out int size) || destination.Length < size)
            return false;
        InputPacket p = packet!;
        ushort[] keys = p.HeldScanCodes;
        InputEvent[] events = p.Events;

        Span<byte> dst = destination.Slice(0, size);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), p.InputSeq);
        dst[4] = (byte)keys.Length;
        dst[5] = p.HeldMouseButtons;
        int offset = 6;
        for (int i = 0; i < keys.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(offset, 2), keys[i]);
            offset += 2;
        }
        dst[offset++] = (byte)events.Length;
        for (int i = 0; i < events.Length; i++)
            offset = WriteEvent(dst, offset, in events[i]);

        bytesWritten = offset;
        return true;
    }

    public static byte[] Serialize(InputPacket packet)
    {
        if (!TryMeasure(packet, out int size))
            throw new ArgumentException("Input packet is invalid and could not be serialized.", nameof(packet));
        var buffer = new byte[size];
        if (!TrySerialize(packet, buffer, out int written) || written != size)
            throw new ArgumentException("Input packet is invalid and could not be serialized.", nameof(packet));
        return buffer;
    }

    /// <summary>Validates a payload and returns a zero-allocation view over it.</summary>
    public static bool TryParse(ReadOnlySpan<byte> payload, out InputPacketView view)
    {
        view = default;
        if (payload.Length < HeaderSize)
            return false;

        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        int heldKeyCount = payload[4];
        byte mouseButtons = payload[5];
        if (heldKeyCount > MaxHeldKeys || (mouseButtons & ~KnownMouseMask) != 0)
            return false;

        int keysByteLength = heldKeyCount * 2;
        int eventCountOffset = 6 + keysByteLength;
        if (eventCountOffset >= payload.Length)
            return false;
        int eventCount = payload[eventCountOffset];
        if (eventCount > MaxEventsPerPacket)
            return false;

        ReadOnlySpan<byte> eventBytes = payload.Slice(eventCountOffset + 1);
        int cursor = 0;
        for (int i = 0; i < eventCount; i++)
        {
            if (!TryReadEvent(eventBytes, ref cursor, out _))
                return false;
        }
        if (cursor != eventBytes.Length)
            return false; // trailing bytes

        ReadOnlySpan<byte> keyBytes = payload.Slice(6, keysByteLength);
        // Wire format is little-endian and Windows is little-endian; reinterpret without copying.
        ReadOnlySpan<ushort> heldKeys = MemoryMarshal.Cast<byte, ushort>(keyBytes);
        view = new InputPacketView(seq, mouseButtons, heldKeys, eventCount, eventBytes);
        return true;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> payload, out InputPacket? packet)
    {
        packet = null;
        if (!TryParse(payload, out InputPacketView view))
            return false;

        ushort[] keys = view.HeldScanCodes.ToArray();
        var events = new InputEvent[view.EventCount];
        for (int i = 0; i < events.Length; i++)
        {
            if (!view.TryReadEvent(out events[i]))
            {
                packet = null;
                return false;
            }
        }

        packet = new InputPacket
        {
            InputSeq = view.InputSeq,
            HeldMouseButtons = view.HeldMouseButtons,
            HeldScanCodes = keys,
            Events = events,
        };
        return true;
    }

    /// <summary>Validates a constructed <see cref="InputPacket"/> (used by the reconciler class overload).</summary>
    public static bool Validate(InputPacket? packet)
    {
        if (packet is null)
            return false;
        ushort[]? keys = packet.HeldScanCodes;
        InputEvent[]? events = packet.Events;
        if (keys is null || events is null)
            return false;
        if (keys.Length > MaxHeldKeys || events.Length > MaxEventsPerPacket)
            return false;
        if ((packet.HeldMouseButtons & ~KnownMouseMask) != 0)
            return false;
        for (int i = 0; i < events.Length; i++)
        {
            if (!IsValidEvent(in events[i]))
                return false;
        }
        return true;
    }

    internal static bool TryReadEvent(ReadOnlySpan<byte> bytes, ref int offset, out InputEvent ev)
    {
        ev = default;
        if (offset < 0 || offset >= bytes.Length)
            return false;

        var type = (InputEventType)bytes[offset];
        offset++;
        switch (type)
        {
            case InputEventType.Key:
            {
                if (offset + 3 > bytes.Length)
                    return false;
                ushort scanCode = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
                byte flags = bytes[offset + 2];
                offset += 3;
                if ((scanCode & InputKeyCode.ExtendedFlag) != 0 || (flags & 0xF8) != 0)
                    return false;
                ev = InputEvent.Key(scanCode, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0);
                return true;
            }
            case InputEventType.MouseMoveAbs:
            {
                if (offset + 5 > bytes.Length)
                    return false;
                ushort normX = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
                ushort normY = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset + 2, 2));
                byte displayIndex = bytes[offset + 4];
                offset += 5;
                ev = InputEvent.MouseMoveAbs(normX, normY, displayIndex);
                return true;
            }
            case InputEventType.MouseMoveRel:
            {
                if (offset + 4 > bytes.Length)
                    return false;
                short dx = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(offset, 2));
                short dy = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(offset + 2, 2));
                offset += 4;
                ev = InputEvent.MouseMoveRel(dx, dy);
                return true;
            }
            case InputEventType.MouseButton:
            {
                if (offset + 2 > bytes.Length)
                    return false;
                byte button = bytes[offset];
                byte down = bytes[offset + 1];
                offset += 2;
                if (button > (byte)MouseButton.X2 || down > 1)
                    return false;
                ev = InputEvent.MouseButton((MouseButton)button, down == 1);
                return true;
            }
            case InputEventType.MouseWheel:
            {
                if (offset + 4 > bytes.Length)
                    return false;
                short deltaX = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(offset, 2));
                short deltaY = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(offset + 2, 2));
                offset += 4;
                ev = InputEvent.MouseWheel(deltaX, deltaY);
                return true;
            }
            case InputEventType.ReleaseAll:
                ev = InputEvent.ReleaseAll();
                return true;
            case InputEventType.InputHeartbeat:
                ev = InputEvent.Heartbeat();
                return true;
            default:
                return false;
        }
    }

    private static bool TryMeasure(InputPacket? packet, out int size)
    {
        size = 0;
        if (!Validate(packet))
            return false;
        InputEvent[] events = packet!.Events;
        int total = HeaderSize + packet.HeldScanCodes.Length * 2;
        for (int i = 0; i < events.Length; i++)
        {
            if (!TryGetEventSize(in events[i], out int eventSize))
                return false;
            total += eventSize;
        }
        if (total > PacketCodec.MaxPayloadLength)
            return false;
        size = total;
        return true;
    }

    private static bool IsValidEvent(in InputEvent ev)
    {
        if (!TryGetEventSize(in ev, out _))
            return false;
        if (ev.Type == InputEventType.Key && (ev.ScanCode & InputKeyCode.ExtendedFlag) != 0)
            return false;
        if (ev.Type == InputEventType.MouseButton && ev.Button > (byte)MouseButton.X2)
            return false;
        return true;
    }

    private static bool TryGetEventSize(in InputEvent ev, out int size)
    {
        switch (ev.Type)
        {
            case InputEventType.Key: size = 4; return true;
            case InputEventType.MouseMoveAbs: size = 6; return true;
            case InputEventType.MouseMoveRel: size = 5; return true;
            case InputEventType.MouseButton: size = 3; return true;
            case InputEventType.MouseWheel: size = 5; return true;
            case InputEventType.ReleaseAll: size = 1; return true;
            case InputEventType.InputHeartbeat: size = 1; return true;
            default: size = 0; return false;
        }
    }

    private static int WriteEvent(Span<byte> dst, int offset, in InputEvent ev)
    {
        dst[offset++] = (byte)ev.Type;
        switch (ev.Type)
        {
            case InputEventType.Key:
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(offset, 2), ev.ScanCode);
                offset += 2;
                byte flags = 0;
                if (ev.Extended) flags |= 1;
                if (ev.Down) flags |= 2;
                if (ev.Repeat) flags |= 4;
                dst[offset++] = flags;
                return offset;
            }
            case InputEventType.MouseMoveAbs:
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(offset, 2), ev.NormX);
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(offset + 2, 2), ev.NormY);
                dst[offset + 4] = ev.DisplayIndex;
                return offset + 5;
            }
            case InputEventType.MouseMoveRel:
            {
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(offset, 2), ev.Dx);
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(offset + 2, 2), ev.Dy);
                return offset + 4;
            }
            case InputEventType.MouseButton:
            {
                dst[offset] = ev.Button;
                dst[offset + 1] = ev.Down ? (byte)1 : (byte)0;
                return offset + 2;
            }
            case InputEventType.MouseWheel:
            {
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(offset, 2), ev.DeltaX);
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(offset + 2, 2), ev.DeltaY);
                return offset + 4;
            }
            case InputEventType.ReleaseAll:
            case InputEventType.InputHeartbeat:
                return offset;
            default:
                return offset;
        }
    }
}
