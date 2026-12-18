using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using NexDesk.Stream.Core;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class PacketCodecTests
{
    private static readonly byte[] Key = { 0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x87, 0x98, 0xA9, 0xBA, 0xCB, 0xDC, 0xED, 0xFE, 0x0F };

    private static PacketHeader SampleHeader(StreamChannel channel = StreamChannel.Video)
        => new PacketHeader
        {
            Channel = channel,
            Flags = 0x5A,
            Reserved = 0x00,
            SessionId = 0x11223344,
            Sequence = 0xA1B2C3D4,
            TimestampUs = 0x01020304,
        };

    private static byte[] MakePayload(int length, int seed = 7)
    {
        var payload = new byte[length];
        for (int i = 0; i < length; i++)
            payload[i] = (byte)(i * 31 + seed);
        return payload;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(256)]
    [InlineData(1199)]
    [InlineData(1400)]
    public void WritePacket_RoundTrips_HeaderPayloadAndAuth(int payloadLength)
    {
        byte[] payload = MakePayload(payloadLength);
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        PacketHeader input = SampleHeader(StreamChannel.Control);

        int written = PacketCodec.WritePacket(packet, in input, payload, Key);

        Assert.Equal(PacketCodec.HeaderSize + payloadLength, written);
        Assert.True(PacketCodec.TryParseHeader(packet.AsSpan(0, written), out PacketHeader parsed));
        Assert.Equal(PacketCodec.CurrentVersion, parsed.Version);
        Assert.Equal(StreamChannel.Control, parsed.Channel);
        Assert.Equal(input.Flags, parsed.Flags);
        Assert.Equal(input.Reserved, parsed.Reserved);
        Assert.Equal((ushort)payloadLength, parsed.PayloadLength);
        Assert.Equal(input.SessionId, parsed.SessionId);
        Assert.Equal(input.Sequence, parsed.Sequence);
        Assert.Equal(input.TimestampUs, parsed.TimestampUs);

        Assert.True(PacketCodec.TryVerify(packet.AsSpan(0, written), Key, out PacketHeader verified, out ReadOnlySpan<byte> verifiedPayload));
        Assert.Equal(parsed, verified);
        Assert.Equal(payload, verifiedPayload.ToArray());
    }

    [Fact]
    public void WritePacket_UsesLittleEndianHeaderLayout()
    {
        byte[] payload = { 0xDE, 0xAD, 0xBE, 0xEF };
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        var header = new PacketHeader
        {
            Channel = StreamChannel.Audio,
            Flags = 0x42,
            Reserved = 0x07,
            SessionId = 0x01020304,
            Sequence = 0x05060708,
            TimestampUs = 0x090A0B0C,
        };

        int written = PacketCodec.WritePacket(packet, in header, payload, Key);

        Assert.Equal(32, written);
        Assert.Equal(0x4E, packet[0]); // 'N'
        Assert.Equal(0x58, packet[1]); // 'X'
        Assert.Equal(1, packet[2]);
        Assert.Equal((byte)StreamChannel.Audio, packet[3]);
        Assert.Equal(0x42, packet[4]);
        Assert.Equal(0x07, packet[5]);
        Assert.Equal(4, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(6, 2)));
        Assert.Equal(0x01020304u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8, 4)));
        Assert.Equal(0x05060708u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(12, 4)));
        Assert.Equal(0x090A0B0Cu, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(16, 4)));
        Assert.Equal(payload, packet.AsSpan(28, 4).ToArray());
    }

    [Fact]
    public void AuthTag_MatchesReferenceHmacSha256_TruncatedTo8Bytes()
    {
        byte[] payload = MakePayload(333, 11);
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        PacketHeader header = SampleHeader(StreamChannel.Input);

        int written = PacketCodec.WritePacket(packet, in header, payload, Key);
        Assert.Equal(28 + 333, written);

        byte[] macInput = new byte[20 + payload.Length];
        Buffer.BlockCopy(packet, 0, macInput, 0, 20);
        Buffer.BlockCopy(payload, 0, macInput, 20, payload.Length);
        using var hmac = new HMACSHA256(Key);
        byte[] reference = hmac.ComputeHash(macInput);

        Assert.Equal(reference.AsSpan(0, 8).ToArray(), packet.AsSpan(20, 8).ToArray());
    }

    [Fact]
    public void Tamper_SingleBitAnywhereInPacket_IsRejected()
    {
        byte[] payload = MakePayload(64, 3);
        byte[] original = new byte[PacketCodec.MaxPacketSize];
        PacketHeader header = SampleHeader(StreamChannel.Input);
        int length = PacketCodec.WritePacket(original, in header, payload, Key);
        var tampered = new byte[length];

        for (int bit = 0; bit < length * 8; bit++)
        {
            original.AsSpan(0, length).CopyTo(tampered);
            tampered[bit >> 3] ^= (byte)(1 << (bit & 7));
            Assert.False(PacketCodec.TryVerify(tampered, Key, out _), $"Tampered bit {bit} was accepted.");
        }
    }

    [Fact]
    public void Tamper_PayloadOnly_KeepsHeaderParseableButFailsAuth()
    {
        byte[] payload = MakePayload(128, 5);
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        PacketHeader header = SampleHeader(StreamChannel.Video);
        int length = PacketCodec.WritePacket(packet, in header, payload, Key);

        packet[PacketCodec.HeaderSize + 64] ^= 0x01;
        Assert.True(PacketCodec.TryParseHeader(packet.AsSpan(0, length), out _));
        Assert.False(PacketCodec.TryVerify(packet.AsSpan(0, length), Key, out _));
    }

    [Fact]
    public void WrongKey_IsRejected()
    {
        byte[] payload = MakePayload(48);
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        PacketHeader header = SampleHeader(StreamChannel.Control);
        int length = PacketCodec.WritePacket(packet, in header, payload, Key);

        byte[] wrongKey = (byte[])Key.Clone();
        wrongKey[0] ^= 0xFF;
        Assert.False(PacketCodec.TryVerify(packet.AsSpan(0, length), wrongKey, out _));
        Assert.False(PacketCodec.TryVerify(packet.AsSpan(0, length), Array.Empty<byte>(), out _));
    }

    [Fact]
    public void TruncatedPackets_AreRejectedWithoutThrowing()
    {
        byte[] payload = MakePayload(100, 9);
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        PacketHeader header = SampleHeader(StreamChannel.Audio);
        int length = PacketCodec.WritePacket(packet, in header, payload, Key);

        for (int cut = 0; cut < length; cut++)
        {
            ReadOnlySpan<byte> truncated = packet.AsSpan(0, cut);
            Assert.False(PacketCodec.TryParseHeader(truncated, out _));
            Assert.False(PacketCodec.TryVerify(truncated, Key, out _));
        }

        // Valid packet plus one trailing byte must also be rejected (exact length required).
        byte[] extended = new byte[length + 1];
        packet.AsSpan(0, length).CopyTo(extended);
        Assert.False(PacketCodec.TryParseHeader(extended, out _));
        Assert.False(PacketCodec.TryVerify(extended, Key, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(255)]
    public void InvalidVersion_IsRejected(byte version)
    {
        if (version == PacketCodec.CurrentVersion)
            return;
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        PacketHeader header = SampleHeader();
        int length = PacketCodec.WritePacket(packet, in header, MakePayload(8), Key);
        packet[2] = version;
        Assert.False(PacketCodec.TryVerify(packet.AsSpan(0, length), Key, out _));
    }

    [Fact]
    public void HeaderFieldViolations_AreRejected()
    {
        byte[] valid = new byte[PacketCodec.MaxPacketSize];
        PacketHeader header = SampleHeader();
        int length = PacketCodec.WritePacket(valid, in header, MakePayload(16), Key);

        byte[] badMagic0 = valid.AsSpan(0, length).ToArray();
        badMagic0[0] = 0x00;
        Assert.False(PacketCodec.TryParseHeader(badMagic0, out _));

        byte[] badMagic1 = valid.AsSpan(0, length).ToArray();
        badMagic1[1] = 0x00;
        Assert.False(PacketCodec.TryParseHeader(badMagic1, out _));

        for (int channel = 4; channel <= 255; channel += 51)
        {
            byte[] badChannel = valid.AsSpan(0, length).ToArray();
            badChannel[3] = (byte)channel;
            Assert.False(PacketCodec.TryParseHeader(badChannel, out _));
        }

        // Payload length field claims 1401 (> 1400) while the datagram is long enough.
        byte[] overMax = new byte[28 + 1401];
        valid.AsSpan(0, 20).CopyTo(overMax);
        BinaryPrimitives.WriteUInt16LittleEndian(overMax.AsSpan(6, 2), 1401);
        Assert.False(PacketCodec.TryParseHeader(overMax, out _));

        // Length field smaller than actual datagram.
        byte[] shorterField = valid.AsSpan(0, length).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(shorterField.AsSpan(6, 2), 10);
        Assert.False(PacketCodec.TryParseHeader(shorterField, out _));

        // Length field larger than actual datagram.
        byte[] longerField = valid.AsSpan(0, length).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(longerField.AsSpan(6, 2), 20);
        Assert.False(PacketCodec.TryParseHeader(longerField, out _));
    }

    [Fact]
    public void MaxPayload_RoundTrips_AndOversizeIsRejectedByWriter()
    {
        byte[] payload = MakePayload(PacketCodec.MaxPayloadLength, 13);
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        PacketHeader writerHeader = SampleHeader();
        int length = PacketCodec.WritePacket(packet, in writerHeader, payload, Key);
        Assert.Equal(1428, length);
        Assert.Equal(PacketCodec.MaxPacketSize, length);
        Assert.True(PacketCodec.TryVerify(packet.AsSpan(0, length), Key, out PacketHeader verifiedHeader));
        Assert.Equal(1400, verifiedHeader.PayloadLength);

        byte[] tooLong = new byte[PacketCodec.MaxPayloadLength + 1];
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketCodec.WritePacket(packet, writerHeader, tooLong, Key));
        byte[] tooSmall = new byte[10];
        Assert.Throws<ArgumentException>(() => PacketCodec.WritePacket(tooSmall, writerHeader, new byte[4], Key));
    }

    [Fact]
    public void RandomGarbage_NeverThrows()
    {
        var rng = new Random(20261218);
        byte[] buffer = new byte[2000];
        for (int iteration = 0; iteration < 1000; iteration++)
        {
            int length = rng.Next(0, 1600);
            rng.NextBytes(buffer.AsSpan(0, length));
            // Half of the cases start with a believable "NX" prefix to exercise deeper parsing paths.
            if ((iteration & 1) == 0 && length >= 2)
            {
                buffer[0] = PacketCodec.Magic0;
                buffer[1] = PacketCodec.Magic1;
                if (length >= 3)
                    buffer[2] = PacketCodec.CurrentVersion;
            }
            ReadOnlySpan<byte> candidate = buffer.AsSpan(0, length);
            PacketCodec.TryParseHeader(candidate, out _);
            Assert.False(PacketCodec.TryVerify(candidate, Key, out _));
        }
    }
}
