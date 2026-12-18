using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using NexDesk.Stream.Core;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

/// <summary>
/// WP-07 M3 AES-256-GCM session payload encryption tests: reference-vector compatibility, wire
/// secrecy, tamper/downgrade/replay/direction rejection, zero-allocation hot path and encrypted
/// loopback Input RTT + video throughput metrics.
/// </summary>
public sealed class AesGcmTransportTests
{
    private readonly ITestOutputHelper _output;

    public AesGcmTransportTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] SessionKey =
    {
        0x4E, 0x58, 0x53, 0x54, 0x52, 0x45, 0x41, 0x4D, 0x2D, 0x47, 0x43, 0x4D, 0x2D, 0x30, 0x37, 0x21,
        0x9A, 0xBC, 0xDE, 0xF0, 0x12, 0x34, 0x56, 0x78, 0x0F, 0x1E, 0x2D, 0x3C, 0x4B, 0x5A, 0x69, 0x78,
    };

    private const uint SessionId = 0x47434D37; // "GCM7"

    private static string F(double value, string format = "F2") => value.ToString(format, CultureInfo.InvariantCulture);

    private static IPEndPoint Loopback(int port) => new IPEndPoint(IPAddress.Loopback, port);

    private static byte[] MakePayload(int length, int seed)
    {
        var payload = new byte[length];
        for (int i = 0; i < length; i++)
            payload[i] = (byte)((i * 37 + seed * 17 + 11) & 0xFF);
        return payload;
    }

    private static bool ContainsSubsequence(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty)
            return true;
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (haystack.Slice(i, needle.Length).SequenceEqual(needle))
                return true;
        }
        return false;
    }

    private static byte[] DeriveReferenceKey(string domain, ReadOnlySpan<byte> sessionKey)
    {
        byte[] prefix = Encoding.ASCII.GetBytes(domain);
        var material = new byte[prefix.Length + sessionKey.Length];
        Buffer.BlockCopy(prefix, 0, material, 0, prefix.Length);
        sessionKey.CopyTo(material.AsSpan(prefix.Length));
        return SHA256.HashData(material);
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

    // ------------------------------------------------------------------
    // Reference vector: key derivation, nonce, AAD, wire format, no plaintext
    // ------------------------------------------------------------------

    [Fact]
    public void AesGcm_ReferenceVector_MatchesSpec_AndWireFormatHasNoPlaintext()
    {
        const uint sessionId = 0x11223344;
        const uint sequence = 0x0A0B0C0D;
        const uint timestampUs = 0x55667788;
        const byte originalFlags = 0x45;
        const int payloadLength = 777;

        byte[] plaintext = MakePayload(payloadLength, 3);
        byte[] marker = Encoding.ASCII.GetBytes("NEXDESK-SECRET-PLAINTEXT-MARKER");
        marker.CopyTo(plaintext.AsSpan(16));

        var header = new PacketHeader
        {
            Channel = StreamChannel.Video,
            Flags = originalFlags,
            Reserved = 0x00,
            SessionId = sessionId,
            Sequence = sequence,
            TimestampUs = timestampUs,
        };

        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        using var client = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false);
        Assert.True(client.IsEncrypted);
        Assert.Equal(SessionSecurityMode.Aes256Gcm, client.SecurityMode);
        Assert.Equal(PacketCodec.MaxEncryptedPayloadLength, client.MaxPayloadLength);

        int written = client.WritePacket(packet, in header, plaintext);
        Assert.Equal(PacketCodec.HeaderSize + payloadLength + 16, written);
        Assert.Equal(28 + 777 + 16, written);

        // Cleartext header layout: Encrypted bit forced on, PayloadLength = ciphertext length.
        Assert.Equal(PacketCodec.Magic0, packet[0]);
        Assert.Equal(PacketCodec.Magic1, packet[1]);
        Assert.Equal(PacketCodec.CurrentVersion, packet[2]);
        Assert.Equal((byte)StreamChannel.Video, packet[3]);
        Assert.Equal(originalFlags | PacketFlags.Encrypted, packet[4]);
        Assert.Equal(0x80, PacketFlags.Encrypted);
        Assert.Equal((ushort)(payloadLength + 16), BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(6, 2)));
        Assert.Equal(sessionId, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8, 4)));
        Assert.Equal(sequence, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(12, 4)));
        Assert.Equal(timestampUs, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(16, 4)));

        // Wire secrecy: neither the plaintext marker nor the full payload appears on the wire.
        Assert.False(ContainsSubsequence(packet.AsSpan(0, written), marker));
        Assert.False(ContainsSubsequence(packet.AsSpan(0, written), plaintext));

        // Independent reference encryption from the formula in the spec.
        byte[] c2sKey = DeriveReferenceKey("nexdesk-c2s-v1", SessionKey);
        byte[] s2cKey = DeriveReferenceKey("nexdesk-s2c-v1", SessionKey);
        Assert.False(c2sKey.SequenceEqual(s2cKey));
        Assert.False(c2sKey.SequenceEqual(SessionKey));
        Assert.False(s2cKey.SequenceEqual(SessionKey));

        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(0, 4), sessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(4, 4), ((uint)(byte)StreamChannel.Video << 24) | 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), sequence);

        var expectedCiphertext = new byte[payloadLength];
        var expectedTag = new byte[16];
        using (var gcm = new AesGcm(c2sKey))
            gcm.Encrypt(nonce, plaintext, expectedCiphertext, expectedTag, packet.AsSpan(0, 20));

        Assert.Equal(expectedCiphertext, packet.AsSpan(28, payloadLength).ToArray());
        Assert.Equal(expectedTag, packet.AsSpan(28 + payloadLength, 16).ToArray());
        Assert.Equal(expectedTag.AsSpan(0, 8).ToArray(), packet.AsSpan(20, 8).ToArray());
        // AAD-dependent: ciphertext is not the plaintext.
        Assert.False(expectedCiphertext.SequenceEqual(plaintext));

        // Host decrypts (s2c send / c2s receive). Client cannot verify its own c2s packet (expects s2c).
        using var host = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: true);
        byte[] work = packet.AsSpan(0, written).ToArray();
        Assert.False(client.TryVerify(work.AsSpan(), out _, out _));
        Assert.True(host.TryVerify(work.AsSpan(), out PacketHeader verified, out ReadOnlySpan<byte> decrypted));
        Assert.Equal(sessionId, verified.SessionId);
        Assert.Equal(sequence, verified.Sequence);
        Assert.Equal(timestampUs, verified.TimestampUs);
        Assert.Equal(StreamChannel.Video, verified.Channel);
        Assert.Equal(originalFlags | PacketFlags.Encrypted, verified.Flags);
        Assert.Equal((ushort)(payloadLength + 16), verified.PayloadLength);
        Assert.Equal(originalFlags, header.Flags); // caller header not mutated
        Assert.Equal(plaintext, decrypted.ToArray());

        // Read-only overload returns the same plaintext via the zero-allocation scratch path.
        ReadOnlySpan<byte> readOnlyWire = packet.AsSpan(0, written);
        Assert.True(host.TryVerify(readOnlyWire, out PacketHeader verifiedRo, out ReadOnlySpan<byte> decryptedRo));
        Assert.Equal(verified, verifiedRo);
        Assert.Equal(plaintext, decryptedRo.ToArray());

        // Reverse direction uses s2cKey and a distinct nonce direction byte; same header/seq/payload
        // must produce different ciphertext, and each side only accepts packets from the other side.
        byte[] reverse = new byte[PacketCodec.MaxPacketSize];
        int reverseLength = host.WritePacket(reverse, in header, plaintext);
        Assert.Equal(written, reverseLength);
        Assert.False(reverse.AsSpan(28, payloadLength).SequenceEqual(packet.AsSpan(28, payloadLength)));
        Assert.False(host.TryVerify(reverse.AsSpan(0, reverseLength).ToArray(), out _, out _)); // wrong direction for host
        Assert.True(client.TryVerify(reverse.AsSpan(0, reverseLength).ToArray(), out _, out ReadOnlySpan<byte> reversePlain));
        Assert.Equal(plaintext, reversePlain.ToArray());

        var reverseNonce = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(reverseNonce.AsSpan(0, 4), sessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(reverseNonce.AsSpan(4, 4), ((uint)(byte)StreamChannel.Video << 24) | 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(reverseNonce.AsSpan(8, 4), sequence);
        var expectedReverseCipher = new byte[payloadLength];
        var expectedReverseTag = new byte[16];
        using (var gcm = new AesGcm(s2cKey))
            gcm.Encrypt(reverseNonce, plaintext, expectedReverseCipher, expectedReverseTag, reverse.AsSpan(0, 20));
        Assert.Equal(expectedReverseCipher, reverse.AsSpan(28, payloadLength).ToArray());
        Assert.Equal(expectedReverseTag, reverse.AsSpan(28 + payloadLength, 16).ToArray());

        // Constructor validation and post-dispose behavior.
        Assert.Throws<ArgumentException>(() => new PacketAuthContext(new byte[16], SessionSecurityMode.Aes256Gcm, isHost: false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PacketAuthContext(SessionKey, (SessionSecurityMode)7, isHost: false));
        client.Dispose();
        client.Dispose();
        Assert.False(client.TryVerify(packet.AsSpan(0, written), out _, out _));
        Assert.Throws<ObjectDisposedException>(() => client.WritePacket(packet, in header, plaintext));
    }

    // ------------------------------------------------------------------
    // Tamper: every single bit of the packet (header/AAD, header tag, ciphertext, trailing tag)
    // ------------------------------------------------------------------

    [Fact]
    public void AesGcm_TamperSingleBitAnywhere_IsRejected100Percent()
    {
        byte[] plaintext = MakePayload(64, 9);
        var header = new PacketHeader
        {
            Channel = StreamChannel.Input,
            Flags = 0,
            Reserved = 0,
            SessionId = SessionId,
            Sequence = 0x01020304,
            TimestampUs = 0x0A0B0C0D,
        };

        using var client = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false);
        using var host = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: true);
        byte[] wire = new byte[PacketCodec.MaxPacketSize];
        int length = client.WritePacket(wire, in header, plaintext);
        byte[] original = wire.AsSpan(0, length).ToArray();

        Assert.True(host.TryVerify(original.AsSpan().ToArray(), out _, out ReadOnlySpan<byte> baseline));
        Assert.Equal(plaintext, baseline.ToArray());

        int positions = 0;
        byte[] work = new byte[length];
        for (int byteIndex = 0; byteIndex < length; byteIndex++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                original.AsSpan().CopyTo(work);
                work[byteIndex] ^= (byte)(1 << bit);
                bool spanOk = host.TryVerify(work.AsSpan(), out _, out _);
                Assert.False(spanOk, $"Tampered byte {byteIndex} bit {bit} was accepted via mutable overload.");
                ReadOnlySpan<byte> readOnly = work;
                bool roOk = host.TryVerify(readOnly, out _, out _);
                Assert.False(roOk, $"Tampered byte {byteIndex} bit {bit} was accepted via read-only overload.");
                positions++;
            }
        }
        Assert.Equal(length * 8, positions);

        // Truncated and extended datagrams are structurally rejected.
        Assert.False(host.TryVerify(original.AsSpan(0, length - 1), out _, out _));
        byte[] extended = new byte[length + 1];
        original.CopyTo(extended, 0);
        Assert.False(host.TryVerify(extended, out _, out _));
        // Too short for the trailing tag / ciphertext length below 16.
        byte[] tiny = original.AsSpan(0, 28 + 8).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(tiny.AsSpan(6, 2), 8);
        Assert.False(host.TryVerify(tiny, out _, out _));
    }

    [Fact]
    public void AesGcm_WrongKey_AndPayloadLimit_BehaveStrictly()
    {
        using var client = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false);
        byte[] wrongKey = (byte[])SessionKey.Clone();
        wrongKey[0] ^= 0xFF;
        using var wrongHost = new PacketAuthContext(wrongKey, SessionSecurityMode.Aes256Gcm, isHost: true);

        byte[] maxPayload = MakePayload(PacketCodec.MaxEncryptedPayloadLength, 5);
        var header = new PacketHeader { Channel = StreamChannel.Video, SessionId = SessionId, Sequence = 1, TimestampUs = 1 };
        byte[] packet = new byte[PacketCodec.MaxPacketSize];
        int length = client.WritePacket(packet, in header, maxPayload);
        Assert.Equal(PacketCodec.MaxPacketSize, length);
        Assert.Equal(1384, PacketCodec.MaxEncryptedPayloadLength);
        Assert.True(wrongHost.TryVerify(packet.AsSpan(0, length).ToArray(), out _, out _) == false);

        // Empty plaintext still authenticates: wire payload is exactly the 16-byte tag.
        var emptyHeader = header with { Sequence = 2 };
        int emptyLength = client.WritePacket(packet, in emptyHeader, ReadOnlySpan<byte>.Empty);
        Assert.Equal(28 + 16, emptyLength);
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(6, 2)));
        using var host = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: true);
        Assert.True(host.TryVerify(packet.AsSpan(0, emptyLength).ToArray(), out _, out ReadOnlySpan<byte> emptyOut));
        Assert.True(emptyOut.IsEmpty);

        // 1385-byte plaintext exceeds the encrypted budget.
        byte[] tooLong = new byte[PacketCodec.MaxEncryptedPayloadLength + 1];
        Assert.Throws<ArgumentOutOfRangeException>(() => client.WritePacket(packet, in header, tooLong));
        // Destination too small for the ciphertext + trailing tag.
        byte[] small = new byte[28 + maxPayload.Length]; // missing the 16 tag bytes
        Assert.Throws<ArgumentException>(() => client.WritePacket(small, in header, maxPayload));
        // Invalid channel is rejected.
        var badChannel = new PacketHeader { Channel = (StreamChannel)9, SessionId = SessionId, Sequence = 3 };
        Assert.Throws<ArgumentOutOfRangeException>(() => client.WritePacket(packet, in badChannel, maxPayload));
    }

    // ------------------------------------------------------------------
    // Downgrade defense: strict mode separation on both context and transport
    // ------------------------------------------------------------------

    [Fact]
    public void Downgrade_AndWrongMode_AreRejected_AtContextAndTransport()
    {
        const uint sid = 0x444F574E;
        var header = new PacketHeader { Channel = StreamChannel.Control, SessionId = sid, Sequence = 7, TimestampUs = 9 };
        byte[] payload = Encoding.ASCII.GetBytes("downgrade-attempt-payload");
        byte[] plainPacket = new byte[PacketCodec.MaxPacketSize];
        int plainLength = PacketCodec.WritePacket(plainPacket, in header, payload, SessionKey);

        using (var gcmClient = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false))
        using (var gcmHost = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: true))
        using (var hmacContext = new PacketAuthContext(SessionKey))
        {
            // GCM context rejects a validly HMAC-authenticated unencrypted packet.
            Assert.False(gcmHost.TryVerify(plainPacket.AsSpan(0, plainLength).ToArray(), out _, out _));
            Assert.False(gcmHost.TryVerify(plainPacket.AsSpan(0, plainLength), out _, out _));

            // HMAC context rejects a packet with the Encrypted flag even if its HMAC is valid.
            byte[] encrypted = new byte[PacketCodec.MaxPacketSize];
            int encryptedLength = gcmClient.WritePacket(encrypted, in header, payload);
            Assert.False(hmacContext.TryVerify(encrypted.AsSpan(0, encryptedLength).ToArray(), out _, out _));
            Assert.True(PacketCodec.TryVerify(encrypted.AsSpan(0, encryptedLength), SessionKey, out _) == false);

            // HMAC writer refuses to produce an Encrypted-flagged packet.
            var flaggedHeader = header with { Flags = PacketFlags.Encrypted };
            var flaggedHeaderInline = header with { Flags = 0x80 };
            Assert.Throws<ArgumentException>(() => hmacContext.WritePacket(plainPacket, in flaggedHeader, payload));
            Assert.Throws<ArgumentException>(() => hmacContext.WritePacket(plainPacket, in flaggedHeaderInline, payload));

            // Cross-direction: host-written s2c packet is not accepted by the host receive side.
            byte[] hostPacket = new byte[PacketCodec.MaxPacketSize];
            int hostLength = gcmHost.WritePacket(hostPacket, in header, payload);
            Assert.False(gcmHost.TryVerify(hostPacket.AsSpan(0, hostLength).ToArray(), out _, out _));
            Assert.True(gcmClient.TryVerify(hostPacket.AsSpan(0, hostLength).ToArray(), out _, out _));
        }

        // Transport level: a GCM host session drops an HMAC-only client's packets entirely.
        UdpStreamTransport? host = null;
        UdpStreamTransport? hmacClient = null;
        UdpStreamTransport? gcmClientTransport = null;
        Socket? raw = null;
        try
        {
            int accepted = 0;
            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            host.PacketHandler = (in PacketHeader h, ReadOnlySpan<byte> p, IPAddress a, int port) =>
            {
                if ((h.Flags & PacketFlags.Encrypted) != 0)
                    Interlocked.Increment(ref accepted);
            };

            hmacClient = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sid, SessionKey); // default HMAC-only
            Assert.Equal(SessionSecurityMode.HmacAuthOnly, hmacClient.SecurityMode);
            Assert.True(hmacClient.Send(StreamChannel.Control, payload));
            WaitUntil(() => host.RejectedPackets >= 1, 3000, "GCM host did not reject HMAC-only client packet.");
            Assert.Equal(0, host.AcceptedPackets);
            Assert.Equal(0, Volatile.Read(ref accepted));

            // Raw downgrade datagram with Flags=0 is rejected as well.
            raw = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            raw.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            raw.SendTo(plainPacket, 0, plainLength, SocketFlags.None, Loopback(host.LocalPort));
            WaitUntil(() => host.RejectedPackets >= 2, 3000, "GCM host did not reject raw plaintext datagram.");

            gcmClientTransport = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            Assert.Equal(SessionSecurityMode.Aes256Gcm, gcmClientTransport.SecurityMode);
            Assert.True(gcmClientTransport.Send(StreamChannel.Control, payload));
            WaitUntil(() => Volatile.Read(ref accepted) >= 1, 3000, "GCM client's encrypted packet was not accepted.");
            Assert.Equal(1, host.AcceptedPackets);

            // Replay protection still applies to valid encrypted packets (same bytes twice from raw socket).
            using var rawClientCtx = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false);
            byte[] replayPacket = new byte[PacketCodec.MaxPacketSize];
            var replayHeader = new PacketHeader
            {
                Channel = StreamChannel.Control,
                Flags = 0,
                SessionId = sid,
                Sequence = 500,
                TimestampUs = 123,
            };
            int replayLength = rawClientCtx.WritePacket(replayPacket, in replayHeader, payload);
            long acceptedBefore = host.AcceptedPackets;
            long rejectedBefore = host.RejectedPackets;
            raw.SendTo(replayPacket, 0, replayLength, SocketFlags.None, Loopback(host.LocalPort));
            WaitUntil(() => host.AcceptedPackets == acceptedBefore + 1, 3000, "Fresh encrypted raw packet was not accepted.");
            raw.SendTo(replayPacket, 0, replayLength, SocketFlags.None, Loopback(host.LocalPort));
            WaitUntil(() => host.RejectedPackets >= rejectedBefore + 1, 3000, "Replayed encrypted packet was not rejected.");
            Assert.Equal(acceptedBefore + 1, host.AcceptedPackets);
            Assert.Equal(2, Volatile.Read(ref accepted)); // gcm client packet + fresh encrypted raw packet
        }
        finally
        {
            raw?.Dispose();
            hmacClient?.Dispose();
            gcmClientTransport?.Dispose();
            host?.Dispose();
        }

        // Transport level: an HMAC-only host session drops GCM-encrypted packets (reverse downgrade).
        UdpStreamTransport? hmacHost = null;
        UdpStreamTransport? gcmClient2 = null;
        try
        {
            hmacHost = UdpStreamTransport.CreateHost(0);
            hmacHost.RegisterSession(sid, SessionKey, SessionSecurityMode.HmacAuthOnly);
            int handled = 0;
            hmacHost.PacketHandler = (in PacketHeader h, ReadOnlySpan<byte> p, IPAddress a, int port) => Interlocked.Increment(ref handled);
            gcmClient2 = UdpStreamTransport.CreateClient(Loopback(hmacHost.LocalPort), sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            Assert.True(gcmClient2.Send(StreamChannel.Control, payload));
            WaitUntil(() => hmacHost.RejectedPackets >= 1, 3000, "HMAC-only host did not reject GCM-encrypted packet.");
            Thread.Sleep(40);
            Assert.Equal(0, hmacHost.AcceptedPackets);
            Assert.Equal(0, Volatile.Read(ref handled));
        }
        finally
        {
            gcmClient2?.Dispose();
            hmacHost?.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Real transport: all four channels encrypted end to end, wire capture shows ciphertext only
    // ------------------------------------------------------------------

    [Fact]
    public void AesGcm_TransportRoundTrip_CoversAllFourChannels_WithEncryptedWire()
    {
        const uint sid = 0x41424344;
        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            var hostSignal = new ManualResetEventSlim(false);
            var clientSignal = new ManualResetEventSlim(false);
            PacketHeader hostHeader = default;
            PacketHeader clientHeader = default;
            byte[]? hostPayload = null;
            byte[]? clientPayload = null;
            int badHostFlags = 0;

            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if ((header.Flags & PacketFlags.Encrypted) == 0)
                    Interlocked.Increment(ref badHostFlags);
                hostHeader = header;
                hostPayload = payload.ToArray();
                host!.SendToSession(header.SessionId, header.Channel, payload);
                hostSignal.Set();
            };

            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            client.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                clientHeader = header;
                clientPayload = payload.ToArray();
                clientSignal.Set();
            };

            byte[] controlPayload = new PingMessage { ClientTimestampUs = 0x0102030405060708UL }.Serialize();
            byte[] inputPayload = InputProtocol.Serialize(new InputPacket
            {
                InputSeq = 42,
                HeldMouseButtons = (byte)MouseButtonMask.Left,
                HeldScanCodes = new[] { InputKeyCode.Pack(0x1E, false) },
                Events = new[] { InputEvent.MouseMoveRel(13, -9), InputEvent.Key(0x1E, false, true) },
            });
            byte[] shardPayloadBuffer = new byte[PacketCodec.MaxPayloadLength];
            var shardHeader = new VideoShardHeader
            {
                FrameId = 77,
                Flags = VideoFrameFlags.KeyFrame,
                DataShardCount = 4,
                FecShardCount = 1,
                ShardIndex = 0,
                GroupSize = 4,
                CodecTimestampUs = 123456,
                OriginalFrameBytes = 4800,
            };
            byte[] shardData = MakePayload(1200, 21);
            int shardLength = VideoShardCodec.WritePacketPayload(shardPayloadBuffer, in shardHeader, shardData);
            byte[] videoPayload = shardPayloadBuffer.AsSpan(0, shardLength).ToArray();
            byte[] pcm = MakePayload(960, 33);
            byte[] audioBuffer = new byte[PacketCodec.MaxPayloadLength];
            Assert.True(AudioPacketCodec.TryWrite(audioBuffer, 9, AudioCodec.Pcm16, 48000, 2, 5, pcm, out int audioLength));
            byte[] audioPayload = audioBuffer.AsSpan(0, audioLength).ToArray();

            var cases = new (StreamChannel Channel, byte[] Payload)[]
            {
                (StreamChannel.Control, controlPayload),
                (StreamChannel.Input, inputPayload),
                (StreamChannel.Video, videoPayload),
                (StreamChannel.Audio, audioPayload),
            };

            foreach ((StreamChannel channel, byte[] payload) in cases)
            {
                hostSignal.Reset();
                clientSignal.Reset();
                hostPayload = null;
                clientPayload = null;
                Assert.True(client.Send(channel, payload, flags: 0));
                Assert.True(hostSignal.Wait(3000), $"Host did not receive encrypted {channel} packet.");
                Assert.True(clientSignal.Wait(3000), $"Client did not receive encrypted echo for {channel}.");
                Assert.Equal(channel, hostHeader.Channel);
                Assert.Equal(sid, hostHeader.SessionId);
                Assert.True((hostHeader.Flags & PacketFlags.Encrypted) != 0);
                Assert.Equal((ushort)(payload.Length + 16), hostHeader.PayloadLength);
                Assert.Equal(payload, hostPayload);

                Assert.Equal(channel, clientHeader.Channel);
                Assert.Equal(sid, clientHeader.SessionId);
                Assert.True((clientHeader.Flags & PacketFlags.Encrypted) != 0);
                Assert.Equal(payload, clientPayload);
            }

            Assert.Equal(0, badHostFlags);
            Assert.Equal(4, host.AcceptedPackets);
            Assert.Equal(0, host.RejectedPackets);
            Assert.Equal(4, client.AcceptedPackets);
            Assert.Equal(0, client.RejectedPackets);
            Assert.Equal(0, host.HandlerErrors);
            Assert.Equal(0, client.HandlerErrors);
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void AesGcm_TransportWireCapture_ContainsCiphertextOnly_AndDecryptsWithHostKey()
    {
        const uint sid = 0x57524954;
        UdpStreamTransport? client = null;
        Socket? capture = null;
        try
        {
            capture = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            capture.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            capture.ReceiveTimeout = 3000;
            int capturePort = ((IPEndPoint)capture.LocalEndPoint!).Port;

            client = UdpStreamTransport.CreateClient(Loopback(capturePort), sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            byte[] marker = Encoding.ASCII.GetBytes("NEXDESK-GCM-WIRE-PLAINTEXT-LEAK-CHECK-0123456789");
            byte[] payload = new byte[180];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i + 1);
            marker.CopyTo(payload, 20);

            Assert.True(client.Send(StreamChannel.Control, payload));

            byte[] received = new byte[2048];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int length = capture.ReceiveFrom(received, ref from);
            Assert.True(length >= 28 + 16);
            byte[] wire = received.AsSpan(0, length).ToArray();
            Assert.Equal(PacketFlags.Encrypted, (byte)(wire[4] & PacketFlags.Encrypted));
            Assert.Equal((ushort)(payload.Length + 16), BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(6, 2)));
            Assert.False(ContainsSubsequence(wire, marker));
            Assert.False(ContainsSubsequence(wire, payload));
            Assert.NotEqual(payload, wire.AsSpan(28, payload.Length).ToArray());
            byte[] cleanWire = wire.ToArray(); // TryVerify(Span) decrypts in place; keep pristine bytes for replay.

            using var host = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: true);
            Assert.True(host.TryVerify(wire.AsSpan(), out PacketHeader header, out ReadOnlySpan<byte> plaintext));
            Assert.Equal(StreamChannel.Control, header.Channel);
            Assert.Equal(sid, header.SessionId);
            Assert.Equal(1u, header.Sequence);
            Assert.Equal(payload, plaintext.ToArray());

            // The same wire bytes replayed to a GCM host session are rejected by its replay window.
            UdpStreamTransport? hostTransport = null;
            try
            {
                hostTransport = UdpStreamTransport.CreateHost(0);
                hostTransport.RegisterSession(sid, SessionKey, SessionSecurityMode.Aes256Gcm);
                int handled = 0;
                hostTransport.PacketHandler = (in PacketHeader h, ReadOnlySpan<byte> p, IPAddress a, int port) => Interlocked.Increment(ref handled);
                using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                IPEndPoint target = Loopback(hostTransport.LocalPort);
                sender.SendTo(cleanWire, 0, cleanWire.Length, SocketFlags.None, target);
                WaitUntil(() => Volatile.Read(ref handled) >= 1, 3000, "Encrypted wire packet was not accepted on first delivery.");
                sender.SendTo(cleanWire, 0, cleanWire.Length, SocketFlags.None, target);
                WaitUntil(() => hostTransport.RejectedPackets >= 1, 3000, "Encrypted wire packet replay was not rejected.");
                Assert.Equal(1, hostTransport.AcceptedPackets);
                Assert.Equal(1, Volatile.Read(ref handled));
            }
            finally
            {
                hostTransport?.Dispose();
            }
        }
        finally
        {
            capture?.Dispose();
            client?.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Hot path allocations + encrypted loopback Input RTT / throughput metrics
    // ------------------------------------------------------------------

    [Fact]
    public void AesGcm_HotPath_WriteVerifyAndTransport_ZeroAllocation()
    {
        const int warmup = 300;
        const int iterations = 3000;
        byte[] payload = MakePayload(256, 5);
        var headerTemplate = new PacketHeader
        {
            Channel = StreamChannel.Video,
            Flags = 0,
            SessionId = SessionId,
            Sequence = 1,
            TimestampUs = 777,
        };
        byte[] packet = new byte[PacketCodec.MaxPacketSize];

        using var clientCtx = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: false);
        using var hostCtx = new PacketAuthContext(SessionKey, SessionSecurityMode.Aes256Gcm, isHost: true);

        // Warmup JIT + AesGcm paths. GCM sequences are strictly monotonic per send direction.
        bool ok = true;
        uint writeSequence = 1;
        byte[] warmWork = new byte[PacketCodec.MaxPacketSize];
        for (int i = 0; i < warmup; i++)
        {
            PacketHeader warmHeader = headerTemplate with { Sequence = writeSequence++ };
            int written = clientCtx.WritePacket(packet, in warmHeader, payload);
            packet.AsSpan(0, written).CopyTo(warmWork);
            if (!hostCtx.TryVerify(warmWork.AsSpan(0, written), out _, out ReadOnlySpan<byte> plain) || !plain.SequenceEqual(payload))
                ok = false;
        }
        Assert.True(ok);

        // 1) Context write (encrypt + tag) allocation.
        PacketHeader finalWriteHeader = headerTemplate with { Sequence = writeSequence++ };
        int writtenLength = clientCtx.WritePacket(packet, in finalWriteHeader, payload);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            PacketHeader writeHeader = headerTemplate with { Sequence = writeSequence++ };
            if (clientCtx.WritePacket(packet, in writeHeader, payload) != writtenLength)
                ok = false;
        }
        long end = GC.GetAllocatedBytesForCurrentThread();
        double writeBytesPerPacket = (end - start) / (double)iterations;

        // 2) Context verify/decrypt via mutable Span overload (used by the UDP transport receive path).
        byte[] encrypted = packet.AsSpan(0, writtenLength).ToArray();
        byte[] workBuffer = new byte[writtenLength];
        for (int i = 0; i < warmup; i++)
        {
            encrypted.AsSpan().CopyTo(workBuffer);
            if (!hostCtx.TryVerify(workBuffer.AsSpan(), out _, out ReadOnlySpan<byte> plain) || !plain.SequenceEqual(payload))
                ok = false;
        }
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            encrypted.AsSpan().CopyTo(workBuffer);
            if (!hostCtx.TryVerify(workBuffer.AsSpan(), out _, out ReadOnlySpan<byte> plain) || !plain.SequenceEqual(payload))
                ok = false;
        }
        end = GC.GetAllocatedBytesForCurrentThread();
        double verifyBytesPerPacket = (end - start) / (double)iterations;

        // 3) Context verify via ReadOnlySpan overload (scratch buffer path).
        ReadOnlySpan<byte> readOnlyEncrypted = encrypted;
        for (int i = 0; i < warmup; i++)
        {
            if (!hostCtx.TryVerify(readOnlyEncrypted, out _, out ReadOnlySpan<byte> plain) || !plain.SequenceEqual(payload))
                ok = false;
        }
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            if (!hostCtx.TryVerify(readOnlyEncrypted, out _, out ReadOnlySpan<byte> plain) || !plain.SequenceEqual(payload))
                ok = false;
        }
        end = GC.GetAllocatedBytesForCurrentThread();
        double readOnlyVerifyBytesPerPacket = (end - start) / (double)iterations;

        Assert.True(ok);
        Assert.True(writeBytesPerPacket <= 8.0, $"Encrypted WritePacket allocated {F(writeBytesPerPacket)} B/packet.");
        Assert.True(verifyBytesPerPacket <= 8.0, $"Encrypted TryVerify allocated {F(verifyBytesPerPacket)} B/packet.");
        Assert.True(readOnlyVerifyBytesPerPacket <= 8.0, $"Encrypted ReadOnly TryVerify allocated {F(readOnlyVerifyBytesPerPacket)} B/packet.");

        // 4) Real UDP transport send (client thread) and receive (host receive thread) allocations.
        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            int receivedByHost = 0;
            long rxAllocStart = 0;
            long rxAllocEnd = 0;
            const int rxStartCount = warmup;
            const int rxEndCount = warmup + iterations - 50;
            byte[] smallPayload = MakePayload(96, 12);

            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(SessionId, SessionKey, SessionSecurityMode.Aes256Gcm);
            host.PacketHandler = (in PacketHeader h, ReadOnlySpan<byte> p, IPAddress address, int port) =>
            {
                int count = Interlocked.Increment(ref receivedByHost);
                if (count == rxStartCount)
                    Volatile.Write(ref rxAllocStart, GC.GetAllocatedBytesForCurrentThread());
                else if (count == rxEndCount)
                    Volatile.Write(ref rxAllocEnd, GC.GetAllocatedBytesForCurrentThread());
            };
            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), SessionId, SessionKey, SessionSecurityMode.Aes256Gcm);

            for (int i = 0; i < warmup; i++)
            {
                if (!client.Send(StreamChannel.Control, smallPayload))
                    ok = false;
            }
            WaitUntil(() => Volatile.Read(ref receivedByHost) >= warmup, 5000, "Warmup encrypted packets were not received.");

            start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
            {
                if (!client.Send(StreamChannel.Control, smallPayload))
                    ok = false;
            }
            end = GC.GetAllocatedBytesForCurrentThread();
            double sendBytesPerPacket = (end - start) / (double)iterations;
            WaitUntil(() => Volatile.Read(ref receivedByHost) >= rxEndCount, 10000, "Encrypted send burst did not drain.");
            double recvBytesPerPacket = (Volatile.Read(ref rxAllocEnd) - Volatile.Read(ref rxAllocStart)) / (double)(rxEndCount - rxStartCount);

            Assert.True(ok);
            Assert.True(host.RejectedPackets == 0, $"Host rejected {host.RejectedPackets} encrypted packets.");
            Assert.True(sendBytesPerPacket <= 8.0, $"Encrypted client.Send allocated {F(sendBytesPerPacket)} B/packet.");
            Assert.True(recvBytesPerPacket <= 8.0, $"Encrypted hostRecv allocated {F(recvBytesPerPacket)} B/packet.");

            string summary =
                $"iterations={iterations} write={F(writeBytesPerPacket)}B/pkt verifySpan={F(verifyBytesPerPacket)}B/pkt " +
                $"verifyReadOnly={F(readOnlyVerifyBytesPerPacket)}B/pkt clientSend={F(sendBytesPerPacket)}B/pkt hostRecv={F(recvBytesPerPacket)}B/pkt";
            _output.WriteLine("AES-256-GCM hot-path allocations: " + summary);
            Metrics.Record("aesgcm.alloc", summary);
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }

    [Fact]
    public void AesGcm_EncryptedLoopback_InputRtt_And_VideoThroughput()
    {
        const uint sid = 0x52545437;
        const int warmup = 10;
        const int measured = 200;
        UdpStreamTransport? host = null;
        UdpStreamTransport? client = null;
        try
        {
            // --- Encrypted Input channel RTT (echo round trip, 200 samples) ---
            host = UdpStreamTransport.CreateHost(0);
            host.RegisterSession(sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel == StreamChannel.Input)
                    host!.SendToSession(header.SessionId, StreamChannel.Input, payload, flags: 0);
            };

            client = UdpStreamTransport.CreateClient(Loopback(host.LocalPort), sid, SessionKey, SessionSecurityMode.Aes256Gcm);
            var echoEvent = new ManualResetEventSlim(false);
            long echoTicks = 0;
            uint echoSeq = 0;
            bool echoIntegrityOk = true;
            byte[] expectedPayload = Array.Empty<byte>();
            client.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel != StreamChannel.Input)
                    return;
                if (!InputProtocol.TryParse(payload, out InputPacketView view))
                {
                    echoIntegrityOk = false;
                }
                else
                {
                    echoSeq = view.InputSeq;
                    if (!payload.SequenceEqual(expectedPayload))
                        echoIntegrityOk = false;
                }
                Interlocked.Exchange(ref echoTicks, Stopwatch.GetTimestamp());
                echoEvent.Set();
            };

            double Exchange(uint seq, int ordinal)
            {
                bool keyDown = (ordinal & 1) == 0;
                var packet = new InputPacket
                {
                    InputSeq = seq,
                    HeldMouseButtons = (byte)(keyDown ? MouseButtonMask.Left : MouseButtonMask.None),
                    HeldScanCodes = keyDown ? new[] { InputKeyCode.Pack(0x1E, false) } : Array.Empty<ushort>(),
                    Events = new[]
                    {
                        InputEvent.Key(0x1E, false, keyDown, repeat: !keyDown && (ordinal % 5 == 0)),
                        InputEvent.MouseMoveRel((short)((ordinal % 41) - 20), (short)((ordinal % 27) - 13)),
                        InputEvent.MouseWheel(0, (short)(((ordinal % 7) - 3) * 30)),
                    },
                };
                byte[] payload = InputProtocol.Serialize(packet);
                expectedPayload = payload;
                echoEvent.Reset();
                long sendTicks = Stopwatch.GetTimestamp();
                Assert.True(client!.Send(StreamChannel.Input, payload));
                Assert.True(echoEvent.Wait(5000), $"Encrypted input echo seq {seq} timed out.");
                long receiveTicks = Interlocked.Read(ref echoTicks);
                Assert.Equal(seq, echoSeq);
                Assert.True(echoIntegrityOk, "Encrypted input echo integrity mismatch.");
                return (receiveTicks - sendTicks) * 1_000_000.0 / Stopwatch.Frequency;
            }

            for (uint i = 1; i <= warmup; i++)
                Exchange(i, (int)i);
            var rttUs = new long[measured];
            for (int i = 0; i < measured; i++)
                rttUs[i] = (long)Math.Round(Exchange((uint)(warmup + 1 + i), warmup + 1 + i));
            long[] sortedRtt = rttUs.OrderBy(v => v).ToArray();
            double p50 = sortedRtt[(int)Math.Ceiling(0.50 * sortedRtt.Length) - 1];
            double p95 = sortedRtt[(int)Math.Ceiling(0.95 * sortedRtt.Length) - 1];
            double p99 = sortedRtt[(int)Math.Ceiling(0.99 * sortedRtt.Length) - 1];
            Assert.Equal(0, host.RejectedPackets);
            Assert.Equal(0, client.RejectedPackets);
            Assert.True(p99 < 10_000.0, $"Encrypted Input loopback P99 {F(p99, "F1")} us exceeds 10 ms.");

            string rttSummary = $"samples={measured} minUs={sortedRtt[0]} p50Us={F(p50, "F1")} p95Us={F(p95, "F1")} p99Us={F(p99, "F1")} maxUs={sortedRtt[^1]}";
            _output.WriteLine("AES-256-GCM encrypted Input loopback RTT: " + rttSummary);
            Metrics.Record("aesgcm.inputRtt", rttSummary);

            // --- Encrypted Video throughput (60 frames x 64 KiB via MTU 1200 + XOR FEC) ---
            const int frameCount = 60;
            const int frameSize = 65536;
            const int mtu = 1200;
            const int groupSize = 4;
            var frameData = new byte[frameSize];
            new Random(20261219).NextBytes(frameData);
            var packetizer = new VideoFecPacketizer(mtu, groupSize);
            var reassembler = new VideoFrameReassembler();
            var frameDone = new ManualResetEventSlim(false);
            uint completedFrameId = 0;
            int completedLength = 0;
            bool completedBytesOk = false;
            long completedTicks = 0;
            int hostRejectedShards = 0;
            host.PacketHandler = (in PacketHeader header, ReadOnlySpan<byte> payload, IPAddress address, int port) =>
            {
                if (header.Channel != StreamChannel.Video)
                    return;
                if (!VideoShardCodec.TryRead(payload, out VideoShardHeader shardHeader, out ReadOnlySpan<byte> shardData))
                {
                    Interlocked.Increment(ref hostRejectedShards);
                    return;
                }
                reassembler.AddShard(in shardHeader, shardData, NowMs());
            };
            reassembler.OnFrameCompleted = frame =>
            {
                completedFrameId = frame.FrameId;
                completedLength = frame.Length;
                completedBytesOk = frame.Data.Length == frameSize && frame.Data.Slice(4).SequenceEqual(frameData.AsSpan(4))
                    && BinaryPrimitives.ReadUInt32LittleEndian(frame.Data.Slice(0, 4)) == frame.FrameId;
                completedTicks = Stopwatch.GetTimestamp();
                frameDone.Set();
            };

            byte[] shardPayloadBuffer = new byte[PacketCodec.MaxPayloadLength];
            long totalShards = 0;
            long loopStart = Stopwatch.GetTimestamp();
            for (int i = 0; i < frameCount; i++)
            {
                uint frameId = (uint)(i + 1);
                VideoFrameFlags flags = i % 10 == 0 ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None;
                uint timestampUs = (uint)(i * 16667);
                BinaryPrimitives.WriteUInt32LittleEndian(frameData.AsSpan(0, 4), frameId);
                frameDone.Reset();
                packetizer.EmitShards(frameId, flags, timestampUs, frameData, (in VideoShardHeader shardHeader, ReadOnlySpan<byte> shardData) =>
                {
                    int payloadLength = VideoShardCodec.WritePacketPayload(shardPayloadBuffer, in shardHeader, shardData);
                    Assert.True(client!.Send(StreamChannel.Video, shardPayloadBuffer.AsSpan(0, payloadLength)));
                    totalShards++;
                });
                Assert.True(frameDone.Wait(5000), $"Encrypted frame {frameId} was not reassembled.");
                Assert.Equal(frameId, completedFrameId);
                Assert.Equal(frameSize, completedLength);
                Assert.True(completedBytesOk, $"Encrypted frame {frameId} bytes corrupted.");
            }
            long loopTicks = completedTicks - loopStart;
            double elapsedMs = loopTicks * 1000.0 / Stopwatch.Frequency;
            double throughputMiBs = (frameCount * (double)frameSize / (1024 * 1024)) / Math.Max(0.000001, elapsedMs / 1000.0);
            Assert.Equal(0, hostRejectedShards);
            Assert.Equal(frameCount, reassembler.CompletedFrames);
            Assert.Equal(0, reassembler.DroppedFrames);
            Assert.Equal(0, host.RejectedPackets);
            Assert.True(throughputMiBs > 3.0, $"Encrypted video loopback throughput {F(throughputMiBs)} MiB/s is too low.");

            string throughputSummary =
                $"frames={frameCount} frameBytes={frameSize} totalShards={totalShards} elapsedMs={F(elapsedMs, "F1")} " +
                $"throughputMiBps={F(throughputMiBs)} hostAccepted={host.AcceptedPackets} clientAccepted={client.AcceptedPackets}";
            _output.WriteLine("AES-256-GCM encrypted video loopback: " + throughputSummary);
            Metrics.Record("aesgcm.videoThroughput", throughputSummary);
        }
        finally
        {
            client?.Dispose();
            host?.Dispose();
        }
    }

    private readonly long _unusedOrigin = Stopwatch.GetTimestamp();

    private long NowMs()
    {
        long elapsed = Stopwatch.GetTimestamp() - _unusedOrigin;
        return elapsed * 1000L / Stopwatch.Frequency;
    }
}
