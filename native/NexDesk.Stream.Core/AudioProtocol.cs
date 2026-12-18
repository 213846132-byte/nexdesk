using System;
using System.Buffers.Binary;

namespace NexDesk.Stream.Core;

public enum AudioCodec : byte
{
    /// <summary>Raw signed 16-bit little-endian interleaved PCM (zero encode/decode latency; LAN default).</summary>
    Pcm16 = 0,

    /// <summary>Reserved for Opus (not implemented by the native M3 pipeline).</summary>
    Opus = 1,

    /// <summary>Zero-dependency 4-bit IMA-ADPCM block codec (<see cref="ImaAdpcmCodec"/>), ~4:1 compression.</summary>
    ImaAdpcm = 2,
}

/// <summary>
/// Audio capability bits advertised in Ch0 HelloAck. Values intentionally match the audio bits of
/// the host's capability mask so viewer and host stay in lockstep across assemblies.
/// </summary>
public static class AudioCapabilities
{
    public const uint Pcm16 = 1u << 14;
    public const uint ImaAdpcm = 1u << 15;
}

/// <summary>
/// Ch3 audio frame. Wire layout (little-endian, 11-byte header):
/// <code>
/// 0      uint  AudioSeq
/// 4      byte  Codec (0=Pcm16, 1=Opus, 2=ImaAdpcm)
/// 5      uint  SampleRate
/// 9      byte  Channels
/// 10     byte  FrameDurationMs
/// 11..   bytes Payload (up to 1389 bytes so the Ch3 payload stays &lt;= 1400)
/// </code>
/// </summary>
public sealed class AudioPacket
{
    public const int HeaderSize = 11;
    public const int MaxPayloadBytes = PacketCodec.MaxPayloadLength - HeaderSize; // 1389

    public uint AudioSeq { get; init; }
    public AudioCodec Codec { get; init; }
    public uint SampleRate { get; init; }
    public byte Channels { get; init; }
    public byte FrameDurationMs { get; init; }
    public byte[] Payload { get; init; } = Array.Empty<byte>();

    public int EncodedSize => HeaderSize + (Payload?.Length ?? 0);
}

/// <summary>
/// Zero-allocation read-only view over a validated Ch3 audio payload. <see cref="Payload"/> aliases
/// the source buffer and is only valid while that buffer is alive.
/// </summary>
public ref struct AudioPacketView
{
    internal AudioPacketView(uint audioSeq, AudioCodec codec, uint sampleRate, byte channels, byte frameDurationMs, ReadOnlySpan<byte> payload)
    {
        AudioSeq = audioSeq;
        Codec = codec;
        SampleRate = sampleRate;
        Channels = channels;
        FrameDurationMs = frameDurationMs;
        Payload = payload;
    }

    public uint AudioSeq { get; }
    public AudioCodec Codec { get; }
    public uint SampleRate { get; }
    public byte Channels { get; }
    public byte FrameDurationMs { get; }
    public ReadOnlySpan<byte> Payload { get; }
    public int EncodedSize => AudioPacket.HeaderSize + Payload.Length;
}

/// <summary>Strict compact binary codec for <see cref="AudioPacket"/>. Malformed input returns false.</summary>
public static class AudioPacketCodec
{
    public const int MinChannels = 1;
    public const int MaxChannels = 8;
    public const uint MinSampleRate = 8000;

    /// <summary>True for every codec value known to this protocol revision.</summary>
    public static bool IsSupportedCodec(AudioCodec codec)
        => codec == AudioCodec.Pcm16 || codec == AudioCodec.Opus || codec == AudioCodec.ImaAdpcm;

    /// <summary>Validates the fixed Ch3 header fields shared by every serialization/parse path.</summary>
    public static bool AreValidFields(AudioCodec codec, uint sampleRate, byte channels, byte frameDurationMs)
        => IsSupportedCodec(codec)
           && sampleRate >= MinSampleRate
           && channels >= MinChannels && channels <= MaxChannels
           && frameDurationMs >= 1;

    public static bool Validate(AudioPacket? packet)
    {
        if (packet is null)
            return false;
        byte[]? payload = packet.Payload;
        if (payload is null || payload.Length > AudioPacket.MaxPayloadBytes)
            return false;
        return AreValidFields(packet.Codec, packet.SampleRate, packet.Channels, packet.FrameDurationMs);
    }

    /// <summary>
    /// Zero-allocation writer: serializes a Ch3 audio frame directly from a payload span into
    /// <paramref name="destination"/> without constructing an <see cref="AudioPacket"/>. Used by the
    /// host capture hot path.
    /// </summary>
    public static bool TryWrite(
        Span<byte> destination,
        uint audioSeq,
        AudioCodec codec,
        uint sampleRate,
        byte channels,
        byte frameDurationMs,
        ReadOnlySpan<byte> payload,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (!AreValidFields(codec, sampleRate, channels, frameDurationMs))
            return false;
        if (payload.Length > AudioPacket.MaxPayloadBytes)
            return false;
        int total = AudioPacket.HeaderSize + payload.Length;
        if (destination.Length < total)
            return false;
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), audioSeq);
        destination[4] = (byte)codec;
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(5, 4), sampleRate);
        destination[9] = channels;
        destination[10] = frameDurationMs;
        payload.CopyTo(destination.Slice(AudioPacket.HeaderSize));
        bytesWritten = total;
        return true;
    }

    public static bool TrySerialize(AudioPacket? packet, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (!Validate(packet))
            return false;
        AudioPacket p = packet!;
        return TryWrite(destination, p.AudioSeq, p.Codec, p.SampleRate, p.Channels, p.FrameDurationMs, p.Payload, out bytesWritten);
    }

    public static byte[] Serialize(AudioPacket packet)
    {
        if (!Validate(packet))
            throw new ArgumentException("Audio packet is invalid and could not be serialized.", nameof(packet));
        int total = packet.EncodedSize;
        var buffer = new byte[total];
        if (!TrySerialize(packet, buffer, out int written) || written != total)
            throw new ArgumentException("Audio packet is invalid and could not be serialized.", nameof(packet));
        return buffer;
    }

    /// <summary>
    /// Validates a Ch3 wire payload and returns a zero-allocation read-only view over it.
    /// Malformed/truncated/oversize input returns false without throwing.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> payload, out AudioPacketView view)
    {
        view = default;
        if (payload.Length < AudioPacket.HeaderSize)
            return false;
        int bodyLength = payload.Length - AudioPacket.HeaderSize;
        if (bodyLength > AudioPacket.MaxPayloadBytes)
            return false;

        var codec = (AudioCodec)payload[4];
        uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(5, 4));
        byte channels = payload[9];
        byte durationMs = payload[10];
        if (!AreValidFields(codec, sampleRate, channels, durationMs))
            return false;

        view = new AudioPacketView(
            BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4)),
            codec,
            sampleRate,
            channels,
            durationMs,
            payload.Slice(AudioPacket.HeaderSize, bodyLength));
        return true;
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> payload, out AudioPacket? packet)
    {
        packet = null;
        if (!TryParse(payload, out AudioPacketView view))
            return false;

        packet = new AudioPacket
        {
            AudioSeq = view.AudioSeq,
            Codec = view.Codec,
            SampleRate = view.SampleRate,
            Channels = view.Channels,
            FrameDurationMs = view.FrameDurationMs,
            Payload = view.Payload.ToArray(),
        };
        return true;
    }
}

/// <summary>
/// Lightweight ring-slot audio jitter buffer. Thread-safe (producer/consumer may run on different
/// threads). Default target prebuffer is 2 frames (~20 ms at 10 ms frames) and at most 4 frames are
/// ever buffered; overflow evicts frames instead of letting latency grow. Late (already played /
/// skipped) and duplicate packets are dropped.
/// </summary>
public sealed class AudioJitterBuffer
{
    public const int DefaultTargetFrames = 2;
    public const int DefaultMaxBufferedFrames = 4;

    private readonly object _gate = new object();
    private readonly AudioPacket?[] _slots;
    private readonly int _mask;
    private readonly int _ringSize;
    private readonly int _targetFrames;
    private readonly int _maxBufferedFrames;

    private bool _hasNext;
    private uint _nextSeq;
    private int _count;
    private long _enqueued;
    private long _dequeued;
    private long _lateDropped;
    private long _overflowDropped;
    private long _duplicateDropped;

    public AudioJitterBuffer(int targetFrames = DefaultTargetFrames, int maxBufferedFrames = DefaultMaxBufferedFrames)
    {
        if (targetFrames < 1 || targetFrames > 16)
            throw new ArgumentOutOfRangeException(nameof(targetFrames));
        if (maxBufferedFrames < targetFrames || maxBufferedFrames > 32)
            throw new ArgumentOutOfRangeException(nameof(maxBufferedFrames));

        _targetFrames = targetFrames;
        _maxBufferedFrames = maxBufferedFrames;
        int ringSize = 4;
        while (ringSize <= maxBufferedFrames)
            ringSize <<= 1;
        _ringSize = ringSize;
        _mask = ringSize - 1;
        _slots = new AudioPacket?[ringSize];
    }

    public int TargetFrames => _targetFrames;
    public int MaxBufferedFrames => _maxBufferedFrames;
    public int RingCapacity => _ringSize;

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public bool HasNextExpected
    {
        get { lock (_gate) return _hasNext; }
    }

    public uint NextSequence
    {
        get { lock (_gate) return _nextSeq; }
    }

    /// <summary>True when at least <see cref="TargetFrames"/> frames are queued (playback may start).</summary>
    public bool IsPrebufferReady
    {
        get { lock (_gate) return _hasNext && _count >= _targetFrames; }
    }

    public long Enqueued { get { lock (_gate) return _enqueued; } }
    public long Dequeued { get { lock (_gate) return _dequeued; } }
    public long LateDropped { get { lock (_gate) return _lateDropped; } }
    public long OverflowDropped { get { lock (_gate) return _overflowDropped; } }
    public long DuplicateDropped { get { lock (_gate) return _duplicateDropped; } }

    /// <summary>
    /// Inserts a packet. Returns false when the packet is too late, a duplicate, or could not be
    /// stored. Never lets the buffered frame count exceed <see cref="MaxBufferedFrames"/>: when full,
    /// a forward packet evicts the oldest buffered frame (advancing the playback cursor) while an
    /// out-of-order gap-filling packet evicts the newest buffered frame.
    /// </summary>
    public bool TryEnqueue(AudioPacket packet)
    {
        if (packet is null)
            throw new ArgumentNullException(nameof(packet));
        if (!AudioPacketCodec.Validate(packet))
            return false;

        lock (_gate)
        {
            uint seq = packet.AudioSeq;
            if (!_hasNext)
            {
                _nextSeq = seq;
                _hasNext = true;
            }

            int diff = unchecked((int)(seq - _nextSeq));
            if (diff < 0)
            {
                _lateDropped++;
                return false;
            }

            int idx = (int)(seq & (uint)_mask);
            AudioPacket? occupant = _slots[idx];
            if (occupant is not null && occupant.AudioSeq == seq)
            {
                _duplicateDropped++;
                return false;
            }

            if (diff >= _ringSize)
            {
                // Far-ahead packet: discard stale buffered frames and jump the cursor forward.
                EvictAllAsOverflow();
                _nextSeq = seq;
            }

            while (_count >= _maxBufferedFrames)
            {
                AudioPacket? highest = FindHighestBuffered();
                if (highest is not null && unchecked((int)(seq - highest.AudioSeq)) < 0)
                    EvictHighestAsOverflow(highest);
                else
                    EvictOldestAsOverflow();
            }

            diff = unchecked((int)(seq - _nextSeq));
            if (diff < 0)
            {
                _lateDropped++;
                return false;
            }

            idx = (int)(seq & (uint)_mask);
            occupant = _slots[idx];
            if (occupant is not null)
            {
                // Defensive: a stale occupant must never be silently overwritten without accounting.
                _slots[idx] = null;
                _count--;
                _overflowDropped++;
            }

            _slots[idx] = packet;
            _count++;
            _enqueued++;
            return true;
        }
    }

    /// <summary>
    /// Pops the next frame in strict sequence order. Returns false when the buffer is empty or the
    /// next expected sequence is missing (underrun); call <see cref="SkipMissing"/> to advance past a gap.
    /// </summary>
    public bool TryDequeue(out AudioPacket? packet)
    {
        lock (_gate)
        {
            packet = null;
            if (!_hasNext)
                return false;
            int idx = (int)(_nextSeq & (uint)_mask);
            AudioPacket? next = _slots[idx];
            if (next is null || next.AudioSeq != _nextSeq)
                return false;
            _slots[idx] = null;
            _count--;
            _dequeued++;
            packet = next;
            _nextSeq++;
            return true;
        }
    }

    /// <summary>
    /// Skips missing sequence numbers by moving the playback cursor to the oldest buffered frame.
    /// Returns true when the cursor advanced.
    /// </summary>
    public bool SkipMissing()
    {
        lock (_gate)
        {
            if (!_hasNext || _count == 0)
                return false;
            AudioPacket? oldest = FindOldestBufferedAsOffset(out int offset);
            if (oldest is null || offset == 0)
                return false;
            _nextSeq = oldest.AudioSeq;
            return true;
        }
    }

    /// <summary>Drops all buffered frames and resets the playback cursor. Counters are preserved.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_slots, 0, _slots.Length);
            _count = 0;
            _hasNext = false;
            _nextSeq = 0;
        }
    }

    /// <summary>
    /// Full reset for a new/reconnected audio stream: drops all buffered frames, clears the playback
    /// cursor and resets all statistics counters to zero.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_slots, 0, _slots.Length);
            _count = 0;
            _hasNext = false;
            _nextSeq = 0;
            _enqueued = 0;
            _dequeued = 0;
            _lateDropped = 0;
            _overflowDropped = 0;
            _duplicateDropped = 0;
        }
    }

    private AudioPacket? FindHighestBuffered()
    {
        AudioPacket? highest = null;
        int highestDiff = int.MinValue;
        for (int i = 0; i < _slots.Length; i++)
        {
            AudioPacket? p = _slots[i];
            if (p is null)
                continue;
            int diff = unchecked((int)(p.AudioSeq - _nextSeq));
            if (diff > highestDiff)
            {
                highestDiff = diff;
                highest = p;
            }
        }
        return highest;
    }

    private AudioPacket? FindOldestBufferedAsOffset(out int offset)
    {
        offset = 0;
        AudioPacket? oldest = null;
        int smallest = int.MaxValue;
        for (int i = 0; i < _slots.Length; i++)
        {
            AudioPacket? p = _slots[i];
            if (p is null)
                continue;
            int diff = unchecked((int)(p.AudioSeq - _nextSeq));
            if (diff < 0)
                continue; // defensive: never treat a late frame as a future candidate
            if (diff < smallest)
            {
                smallest = diff;
                oldest = p;
            }
        }
        if (oldest is not null)
            offset = smallest;
        return oldest;
    }

    private void EvictAllAsOverflow()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i] is not null)
            {
                _slots[i] = null;
                _overflowDropped++;
            }
        }
        _count = 0;
    }

    private void EvictOldestAsOverflow()
    {
        AudioPacket? oldest = FindOldestBufferedAsOffset(out _);
        if (oldest is null)
            return;
        _slots[(int)(oldest.AudioSeq & (uint)_mask)] = null;
        _count--;
        _overflowDropped++;
        _nextSeq = oldest.AudioSeq + 1;
    }

    private void EvictHighestAsOverflow(AudioPacket highest)
    {
        _slots[(int)(highest.AudioSeq & (uint)_mask)] = null;
        _count--;
        _overflowDropped++;
    }
}
