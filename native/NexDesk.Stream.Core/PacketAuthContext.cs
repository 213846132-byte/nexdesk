using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace NexDesk.Stream.Core;

/// <summary>
/// Reusable per-session packet authenticator / encryptor. Two modes are supported:
/// <list type="bullet">
/// <item><see cref="SessionSecurityMode.HmacAuthOnly"/> (default): truncated HMAC-SHA256 packet
/// authentication over the 20-byte header prefix + payload, backed by pre-keyed
/// <see cref="HMACSHA256"/> instances.</item>
/// <item><see cref="SessionSecurityMode.Aes256Gcm"/>: AES-256-GCM authenticated encryption of the
/// whole payload. Two independent 32-byte keys are derived with domain separation from the
/// 32-byte session key: <c>c2sKey = SHA256("nexdesk-c2s-v1" || sessionKey)</c> and
/// <c>s2cKey = SHA256("nexdesk-s2c-v1" || sessionKey)</c>; the client encrypts with c2s and
/// decrypts with s2c, the host does the opposite. The deterministic 12-byte nonce is
/// <c>SessionId(4 LE) || ((channel &lt;&lt; 24) | directionByte)(4 LE) || Sequence(4 LE)</c>, so a
/// (key, nonce) pair can never repeat across directions or channels. The 20-byte header prefix
/// (<c>Magic..TimestampUs</c>, including <see cref="PacketFlags.Encrypted"/> and the ciphertext
/// length in <see cref="PacketHeader.PayloadLength"/>) is authenticated as AAD. Wire layout:
/// 28-byte header with the first 8 bytes of the 16-byte GCM tag in <c>AuthTag[8]</c>, followed by
/// the ciphertext and then the full 16-byte tag. Maximum plaintext is
/// <see cref="PacketCodec.MaxEncryptedPayloadLength"/> (1384 bytes). Downgrade protection is
/// strict: GCM sessions reject packets without <see cref="PacketFlags.Encrypted"/>, HMAC sessions
/// reject packets with it.</item>
/// </list>
/// Hot paths are allocation-free: separate send/receive locks guard cached <see cref="AesGcm"/>
/// instances, stack-only nonce/tag buffers are used and decrypted plaintext is written either back
/// into the caller's mutable packet buffer or a reusable per-context scratch buffer. All keys and
/// scratch memory are zeroed on <see cref="Dispose"/>.
/// </summary>
public sealed class PacketAuthContext : IDisposable
{
    /// <summary>Required session key length in bytes for <see cref="SessionSecurityMode.Aes256Gcm"/>.</summary>
    public const int Aes256KeySize = 32;

    /// <summary>GCM nonce length in bytes.</summary>
    public const int GcmNonceSize = 12;

    /// <summary>Full GCM authentication tag length in bytes (trailer after the ciphertext).</summary>
    public const int GcmTagSize = 16;

    /// <summary>Number of tag bytes mirrored into the packet header <c>AuthTag</c> field.</summary>
    public const int GcmHeaderTagSize = PacketHeader.AuthTagSize;

    private const byte DirectionC2s = 1;
    private const byte DirectionS2c = 2;

    private static readonly byte[] C2sDomain = Encoding.ASCII.GetBytes("nexdesk-c2s-v1");
    private static readonly byte[] S2cDomain = Encoding.ASCII.GetBytes("nexdesk-s2c-v1");

    private readonly object _gate = new object();
    private readonly object _sendGate = new object();
    private readonly object _receiveGate = new object();
    private readonly SessionSecurityMode _mode;
    private readonly byte _sendDirection;
    private readonly byte _receiveDirection;

    // HMAC-SHA256 mode state.
    private byte[]? _key;
    private HMACSHA256? _sendHmac;
    private HMACSHA256? _verifyHmac;

    // AES-256-GCM mode state.
    private byte[]? _sendGcmKey;
    private byte[]? _receiveGcmKey;
    private AesGcm? _sendGcm;
    private AesGcm? _receiveGcm;
    private byte[]? _receiveScratch;
    // Strictly monotonic per-direction GCM send sequence (part of the deterministic nonce).
    private bool _hasSentGcmSequence;
    private uint _lastSentGcmSequence;

    private bool _disposed;

    /// <summary>Creates a legacy HMAC-SHA256 authentication context (client direction).</summary>
    public PacketAuthContext(ReadOnlySpan<byte> sessionKey)
        : this(sessionKey, SessionSecurityMode.HmacAuthOnly, isHost: false)
    {
    }

    /// <summary>Creates an authentication context for <paramref name="securityMode"/> with the client direction layout.</summary>
    public PacketAuthContext(ReadOnlySpan<byte> sessionKey, SessionSecurityMode securityMode)
        : this(sessionKey, securityMode, isHost: false)
    {
    }

    /// <summary>
    /// Creates an authentication context for <paramref name="securityMode"/>. In
    /// <see cref="SessionSecurityMode.Aes256Gcm"/> mode <paramref name="isHost"/> selects the
    /// direction mapping: the client sends with <c>c2sKey</c> and receives with <c>s2cKey</c>, the
    /// host sends with <c>s2cKey</c> and receives with <c>c2sKey</c>. The session key must be
    /// exactly 32 bytes in GCM mode.
    /// </summary>
    public PacketAuthContext(ReadOnlySpan<byte> sessionKey, SessionSecurityMode securityMode, bool isHost)
    {
        if (sessionKey.IsEmpty)
            throw new ArgumentException("Session key must not be empty.", nameof(sessionKey));
        if (securityMode != SessionSecurityMode.HmacAuthOnly && securityMode != SessionSecurityMode.Aes256Gcm)
            throw new ArgumentOutOfRangeException(nameof(securityMode), $"Unknown security mode {securityMode}.");

        _mode = securityMode;
        if (securityMode == SessionSecurityMode.HmacAuthOnly)
        {
            _key = sessionKey.ToArray();
            _sendHmac = new HMACSHA256(_key);
            _verifyHmac = new HMACSHA256(_key);
            return;
        }

        if (sessionKey.Length != Aes256KeySize)
            throw new ArgumentException($"AES-256-GCM sessions require a {Aes256KeySize}-byte session key.", nameof(sessionKey));

        byte[] c2sKey = DeriveKey(sessionKey, C2sDomain);
        byte[] s2cKey = DeriveKey(sessionKey, S2cDomain);
        try
        {
            if (isHost)
            {
                _sendGcmKey = s2cKey;
                _receiveGcmKey = c2sKey;
                _sendDirection = DirectionS2c;
                _receiveDirection = DirectionC2s;
            }
            else
            {
                _sendGcmKey = c2sKey;
                _receiveGcmKey = s2cKey;
                _sendDirection = DirectionC2s;
                _receiveDirection = DirectionS2c;
            }
            _sendGcm = new AesGcm(_sendGcmKey);
            _receiveGcm = new AesGcm(_receiveGcmKey);
            _receiveScratch = new byte[PacketCodec.MaxEncryptedPayloadLength];
        }
        catch
        {
            _sendGcm?.Dispose();
            _receiveGcm?.Dispose();
            CryptographicOperations.ZeroMemory(c2sKey);
            CryptographicOperations.ZeroMemory(s2cKey);
            _sendGcm = null;
            _receiveGcm = null;
            _sendGcmKey = null;
            _receiveGcmKey = null;
            throw;
        }
    }

    /// <summary>Active security mode of this context.</summary>
    public SessionSecurityMode SecurityMode => _mode;

    /// <summary>True when packets are AES-256-GCM encrypted and authenticated.</summary>
    public bool IsEncrypted => _mode == SessionSecurityMode.Aes256Gcm;

    /// <summary>Maximum plaintext payload accepted by <see cref="WritePacket"/> in the active mode.</summary>
    public int MaxPayloadLength => _mode == SessionSecurityMode.Aes256Gcm
        ? PacketCodec.MaxEncryptedPayloadLength
        : PacketCodec.MaxPayloadLength;

    private static byte[] DeriveKey(ReadOnlySpan<byte> sessionKey, ReadOnlySpan<byte> domain)
    {
        Span<byte> material = stackalloc byte[domain.Length + Aes256KeySize];
        domain.CopyTo(material);
        sessionKey.CopyTo(material.Slice(domain.Length));
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(material, hash);
        byte[] derived = hash.ToArray();
        CryptographicOperations.ZeroMemory(material);
        CryptographicOperations.ZeroMemory(hash);
        return derived;
    }

    /// <summary>
    /// Writes a complete authenticated (and, in GCM mode, encrypted) packet into
    /// <paramref name="destination"/> and returns its length. Throws for programmer errors
    /// (invalid channel, oversize payload, small destination, or the Encrypted flag requested in
    /// HMAC-only mode).
    /// </summary>
    public int WritePacket(Span<byte> destination, in PacketHeader header, ReadOnlySpan<byte> payload)
    {
        if ((byte)header.Channel > (byte)StreamChannel.Audio)
            throw new ArgumentOutOfRangeException(nameof(header), $"Invalid channel {(byte)header.Channel}.");

        if (_mode == SessionSecurityMode.Aes256Gcm)
        {
            if (payload.Length > PacketCodec.MaxEncryptedPayloadLength)
                throw new ArgumentOutOfRangeException(nameof(payload), $"Payload length {payload.Length} exceeds {PacketCodec.MaxEncryptedPayloadLength} (encrypted).");
            lock (_sendGate)
            {
                if (_disposed || _sendGcm is null || _sendGcmKey is null)
                    throw new ObjectDisposedException(nameof(PacketAuthContext));
                return WriteEncryptedCore(destination, in header, payload);
            }
        }

        if (payload.Length > PacketCodec.MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Payload length {payload.Length} exceeds {PacketCodec.MaxPayloadLength}.");
        if ((header.Flags & PacketFlags.Encrypted) != 0)
            throw new ArgumentException("The Encrypted flag is reserved for AES-256-GCM sessions.", nameof(header));
        lock (_gate)
        {
            if (_disposed || _sendHmac is null)
                throw new ObjectDisposedException(nameof(PacketAuthContext));
            return PacketCodec.WritePacketCore(destination, in header, payload, _sendHmac);
        }
    }

    /// <summary>
    /// Parses and verifies a packet with constant-time tag comparison. In GCM mode the ciphertext
    /// is decrypted into the caller's mutable <paramref name="packet"/> buffer (zero allocation)
    /// and the returned <paramref name="payload"/> aliases that buffer, remaining valid until the
    /// caller reuses it. Returns false for malformed, tampered, wrong-key, wrong-direction,
    /// downgraded or post-dispose input without throwing.
    /// </summary>
    public bool TryVerify(Span<byte> packet, out PacketHeader header, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (!PacketCodec.TryParseHeader(packet, out PacketHeader parsed))
        {
            header = default;
            return false;
        }

        if (_mode == SessionSecurityMode.Aes256Gcm)
        {
            lock (_receiveGate)
            {
                if (_disposed || _receiveGcm is null || _receiveScratch is null)
                {
                    header = default;
                    return false;
                }
                if (!TryDecryptCore(packet, in parsed, out header, out int length))
                    return false;
                // Move the verified plaintext into the caller's buffer so the returned span does not
                // alias the shared per-context scratch; still zero allocation.
                CopyPlaintextFromScratch(packet, length);
                CryptographicOperations.ZeroMemory(_receiveScratch.AsSpan(0, length));
                payload = packet.Slice(PacketCodec.HeaderSize, length);
                return true;
            }
        }

        lock (_gate)
        {
            if (_disposed || _verifyHmac is null || (parsed.Flags & PacketFlags.Encrypted) != 0)
            {
                header = default;
                return false;
            }
            return PacketCodec.TryVerifyParsedCore(packet, in parsed, _verifyHmac, out header, out payload);
        }
    }

    /// <summary>
    /// Read-only overload: in GCM mode the plaintext is written into a reusable per-context scratch
    /// buffer so no allocation happens on the hot path; the returned <paramref name="payload"/> is
    /// valid only until the next verify call on this same context (it is not durable storage).
    /// </summary>
    public bool TryVerify(ReadOnlySpan<byte> packet, out PacketHeader header, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (!PacketCodec.TryParseHeader(packet, out PacketHeader parsed))
        {
            header = default;
            return false;
        }

        if (_mode == SessionSecurityMode.Aes256Gcm)
        {
            lock (_receiveGate)
            {
                if (_disposed || _receiveGcm is null || _receiveScratch is null)
                {
                    header = default;
                    return false;
                }
                if (!TryDecryptCore(packet, in parsed, out header, out int length))
                    return false;
                payload = _receiveScratch.AsSpan(0, length);
                return true;
            }
        }

        lock (_gate)
        {
            if (_disposed || _verifyHmac is null || (parsed.Flags & PacketFlags.Encrypted) != 0)
            {
                header = default;
                return false;
            }
            return PacketCodec.TryVerifyParsedCore(packet, in parsed, _verifyHmac, out header, out payload);
        }
    }

    /// <summary>Parses and verifies a packet, discarding the payload view.</summary>
    public bool TryVerify(ReadOnlySpan<byte> packet, out PacketHeader header)
        => TryVerify(packet, out header, out _);

    /// <summary>Parses and verifies a mutable packet, discarding the payload view.</summary>
    public bool TryVerify(Span<byte> packet, out PacketHeader header)
        => TryVerify(packet, out header, out _);

    private int WriteEncryptedCore(Span<byte> destination, in PacketHeader header, ReadOnlySpan<byte> payload)
    {
        int ciphertextLength = payload.Length + GcmTagSize;
        int total = PacketCodec.HeaderSize + ciphertextLength;
        if (destination.Length < total)
            throw new ArgumentException($"Destination buffer ({destination.Length}) is smaller than the packet ({total}).", nameof(destination));
        // Strictly increasing sequence per send direction: the sequence is part of the GCM nonce, so
        // reusing or regressing it would repeat (key, nonce) and is rejected before any encryption.
        if (_hasSentGcmSequence && header.Sequence <= _lastSentGcmSequence)
            throw new InvalidOperationException(
                $"AES-256-GCM sequence {header.Sequence} is not strictly greater than the last sent sequence " +
                $"{_lastSentGcmSequence}; refusing to reuse a nonce.");

        Span<byte> packet = destination.Slice(0, total);
        byte channel = (byte)header.Channel;
        // Header prefix 0..20 (authenticated as AAD). The Encrypted flag is always forced on.
        packet[0] = PacketCodec.Magic0;
        packet[1] = PacketCodec.Magic1;
        packet[2] = PacketCodec.CurrentVersion;
        packet[3] = channel;
        packet[4] = (byte)(header.Flags | PacketFlags.Encrypted);
        packet[5] = header.Reserved;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.Slice(6, 2), (ushort)ciphertextLength);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(8, 4), header.SessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(12, 4), header.Sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(16, 4), header.TimestampUs);

        Span<byte> nonce = stackalloc byte[GcmNonceSize];
        BuildNonce(nonce, header.SessionId, channel, _sendDirection, header.Sequence);

        Span<byte> tag = stackalloc byte[GcmTagSize];
        try
        {
            _sendGcm!.Encrypt(
                nonce,
                payload,
                packet.Slice(PacketCodec.HeaderSize, payload.Length),
                tag,
                packet.Slice(0, PacketHeader.MacPrefixSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
        }

        // Header AuthTag[8] mirrors the first 8 bytes of the full 16-byte tag; trailing tag follows ciphertext.
        tag.Slice(0, GcmHeaderTagSize).CopyTo(packet.Slice(PacketHeader.MacPrefixSize, GcmHeaderTagSize));
        tag.CopyTo(packet.Slice(PacketCodec.HeaderSize + payload.Length, GcmTagSize));
        CryptographicOperations.ZeroMemory(tag);
        _hasSentGcmSequence = true;
        _lastSentGcmSequence = header.Sequence;
        return total;
    }

    private bool TryDecryptCore(ReadOnlySpan<byte> packet, in PacketHeader parsed, out PacketHeader header, out int plaintextLength)
    {
        header = default;
        plaintextLength = 0;

        // Strict downgrade defense: GCM sessions never accept unencrypted plaintext packets.
        if ((parsed.Flags & PacketFlags.Encrypted) == 0)
            return false;
        int wirePayload = parsed.PayloadLength;
        if (wirePayload < GcmTagSize)
            return false;
        int ciphertextLength = wirePayload - GcmTagSize;
        if (ciphertextLength > PacketCodec.MaxEncryptedPayloadLength)
            return false;

        int tagOffset = PacketCodec.HeaderSize + ciphertextLength;
        ReadOnlySpan<byte> trailingTag = packet.Slice(tagOffset, GcmTagSize);
        // Fast constant-time reject before invoking AES-GCM: the header's 8-byte AuthTag must mirror
        // the trailing tag prefix (it is not covered by AAD, so tampering there is caught here).
        if (!CryptographicOperations.FixedTimeEquals(
                packet.Slice(PacketHeader.MacPrefixSize, GcmHeaderTagSize),
                trailingTag.Slice(0, GcmHeaderTagSize)))
            return false;

        Span<byte> nonce = stackalloc byte[GcmNonceSize];
        BuildNonce(nonce, parsed.SessionId, (byte)parsed.Channel, _receiveDirection, parsed.Sequence);
        try
        {
            // Decrypt into a temporary region; the caller copies/aliases it only after the full tag passes.
            byte[] scratch = _receiveScratch!;
            Span<byte> plaintext = scratch.AsSpan(0, ciphertextLength);
            try
            {
                _receiveGcm!.Decrypt(
                    nonce,
                    packet.Slice(PacketCodec.HeaderSize, ciphertextLength),
                    trailingTag,
                    plaintext,
                    packet.Slice(0, PacketHeader.MacPrefixSize));
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return false;
            }

            header = parsed;
            plaintextLength = ciphertextLength;
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
        }
    }

    private static void BuildNonce(Span<byte> nonce, uint sessionId, byte channel, byte direction, uint sequence)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.Slice(0, 4), sessionId);
        uint channelDirection = ((uint)channel << 24) | direction;
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.Slice(4, 4), channelDirection);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.Slice(8, 4), sequence);
    }

    private void CopyPlaintextFromScratch(Span<byte> packet, int length)
    {
        if (length == 0)
            return;
        _receiveScratch.AsSpan(0, length).CopyTo(packet.Slice(PacketCodec.HeaderSize, length));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            lock (_sendGate)
            {
                lock (_receiveGate)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    _sendHmac?.Dispose();
                    _verifyHmac?.Dispose();
                    _sendHmac = null;
                    _verifyHmac = null;
                    _sendGcm?.Dispose();
                    _receiveGcm?.Dispose();
                    _sendGcm = null;
                    _receiveGcm = null;
                    if (_key is not null)
                    {
                        CryptographicOperations.ZeroMemory(_key);
                        _key = null;
                    }
                    if (_sendGcmKey is not null)
                    {
                        CryptographicOperations.ZeroMemory(_sendGcmKey);
                        _sendGcmKey = null;
                    }
                    if (_receiveGcmKey is not null)
                    {
                        CryptographicOperations.ZeroMemory(_receiveGcmKey);
                        _receiveGcmKey = null;
                    }
                    if (_receiveScratch is not null)
                    {
                        CryptographicOperations.ZeroMemory(_receiveScratch);
                        _receiveScratch = null;
                    }
                }
            }
        }
    }
}
