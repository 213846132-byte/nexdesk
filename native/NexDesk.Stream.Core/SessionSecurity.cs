using System;

namespace NexDesk.Stream.Core;

/// <summary>
/// Well-known packet flag bits carried in <see cref="PacketHeader.Flags"/>. Bits are part of the
/// cleartext header prefix authenticated as GCM AAD / HMAC input, so any change is rejected.
/// </summary>
public static class PacketFlags
{
    /// <summary>
    /// Set by <see cref="SessionSecurityMode.Aes256Gcm"/> sessions on every packet. The 20-byte
    /// header prefix (<c>Magic..TimestampUs</c>) is the GCM AAD; <see cref="PacketHeader.PayloadLength"/>
    /// is the ciphertext length (plaintext length + 16-byte GCM tag). Not used by 0x01..0x7F flags.
    /// </summary>
    public const byte Encrypted = 0x80;
}

/// <summary>Payload security mode negotiated for a streaming session.</summary>
public enum SessionSecurityMode
{
    /// <summary>
    /// Legacy mode: truncated HMAC-SHA256 packet authentication only, payload travels in clear.
    /// Default for backward compatibility with existing callers and CLI flags.
    /// </summary>
    HmacAuthOnly = 0,

    /// <summary>
    /// AES-256-GCM authenticated encryption of every packet payload with per-direction keys
    /// derived from the 32-byte session key (see <see cref="PacketAuthContext"/>).
    /// </summary>
    Aes256Gcm = 1,
}
