using System;
using System.Buffers;
using System.Collections.Generic;

namespace NexDesk.Stream.Core;

/// <summary>
/// One fragment of a serialized control message that is larger than a single packet payload
/// (for example a 32x32/48x48 color cursor shape). Encoded size: 11 + chunk length.
/// </summary>
public sealed class FragmentMessage : ControlMessage
{
    public override ControlMessageType Type => ControlMessageType.Fragment;
    public uint MessageId { get; init; }
    public uint TotalLength { get; init; }
    public byte FragmentIndex { get; init; }
    public byte FragmentCount { get; init; }
    public byte[] Chunk { get; init; } = Array.Empty<byte>();
    public override int EncodedSize => 11 + (Chunk?.Length ?? 0);
}

/// <summary>
/// Splits oversized control messages (e.g. cursor shapes with more than ~1360 bytes of pixel data)
/// into Fragment messages that each fit into one unified packet payload in both authentication
/// modes (&lt;= 1384 bytes plaintext so it still fits an AES-256-GCM encrypted payload).
/// </summary>
public static class ControlFragmentation
{
    public const int FragmentHeaderSize = 11; // type(1) + messageId(4) + totalLength(4) + index(1) + count(1)
    // 1384 - 11 = 1373: keeps every fragment payload within the GCM plaintext budget (1384), so
    // fragmented cursor shapes work unchanged over both HMAC-only and AES-256-GCM sessions.
    public const int MaxFragmentChunkBytes = PacketCodec.MaxEncryptedPayloadLength - FragmentHeaderSize; // 1373
    public const int MaxFragmentCount = byte.MaxValue;
    public const int MaxFragmentTotalBytes = MaxFragmentCount * MaxFragmentChunkBytes; // 350115 (255 * 1373)

    public static bool RequiresFragmentation(ControlMessage message)
    {
        if (message is null)
            throw new ArgumentNullException(nameof(message));
        return message.EncodedSize > PacketCodec.MaxEncryptedPayloadLength;
    }

    /// <summary>Emits the fragments of <paramref name="message"/> and returns the fragment count.</summary>
    public static int Fragment(ControlMessage message, uint messageId, Action<FragmentMessage> emit)
    {
        if (message is null)
            throw new ArgumentNullException(nameof(message));
        if (emit is null)
            throw new ArgumentNullException(nameof(emit));
        if (message is FragmentMessage)
            throw new ArgumentException("FragmentMessage cannot be fragmented again.", nameof(message));

        byte[] bytes = ControlCodec.Serialize(message);
        if (bytes.Length > MaxFragmentTotalBytes)
            throw new ArgumentException($"Message of {bytes.Length} bytes exceeds the fragmentation limit of {MaxFragmentTotalBytes} bytes.", nameof(message));

        int count = (bytes.Length + MaxFragmentChunkBytes - 1) / MaxFragmentChunkBytes;
        for (int i = 0; i < count; i++)
        {
            int offset = i * MaxFragmentChunkBytes;
            int length = Math.Min(MaxFragmentChunkBytes, bytes.Length - offset);
            emit(new FragmentMessage
            {
                MessageId = messageId,
                TotalLength = (uint)bytes.Length,
                FragmentIndex = (byte)i,
                FragmentCount = (byte)count,
                Chunk = bytes.AsSpan(offset, length).ToArray(),
            });
        }
        return count;
    }

    /// <summary>Convenience overload returning the fragments as a list.</summary>
    public static List<FragmentMessage> Fragment(ControlMessage message, uint messageId)
    {
        var list = new List<FragmentMessage>();
        Fragment(message, messageId, list.Add);
        return list;
    }
}

/// <summary>
/// Reassembles fragmented control messages. Supports out-of-order fragments, bounds in-flight
/// messages and total memory, and drops stale entries after <c>maxAgeMs</c>. Single-threaded use.
/// </summary>
public sealed class ControlReassembler
{
    private sealed class Entry
    {
        public uint MessageId;
        public uint TotalLength;
        public byte FragmentCount;
        public int[]? ChunkLengths;
        public bool[]? Received;
        public byte[]?[]? Buffers;
        public int ReceivedCount;
        public long FirstSeenMs;
        public long LastSeenMs;
    }

    private readonly List<Entry> _entries = new List<Entry>();
    private readonly int _maxInFlight;
    private readonly double _maxAgeMs;

    public ControlReassembler(int maxInFlight = 4, double maxAgeMs = 2000.0)
    {
        if (maxInFlight < 1 || maxInFlight > 32)
            throw new ArgumentOutOfRangeException(nameof(maxInFlight));
        if (double.IsNaN(maxAgeMs) || maxAgeMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAgeMs));
        _maxInFlight = maxInFlight;
        _maxAgeMs = maxAgeMs;
    }

    public int InFlightCount => _entries.Count;

    /// <summary>
    /// Adds one fragment. Returns true and sets <paramref name="message"/> only when this fragment
    /// completes the message and the reassembled bytes decode into a valid non-fragment control message.
    /// </summary>
    public bool TryAdd(FragmentMessage fragment, long nowMs, out ControlMessage? message)
    {
        message = null;
        if (fragment is null)
            return false;
        byte[]? chunk = fragment.Chunk;
        int count = fragment.FragmentCount;
        uint totalLength = fragment.TotalLength;
        if (chunk is null || count < 1 || fragment.FragmentIndex >= count)
            return false;
        if (totalLength < 1 || totalLength > ControlFragmentation.MaxFragmentTotalBytes)
            return false;
        // Sender-side fragmentation contract: every fragment except the last is exactly MaxFragmentChunkBytes.
        long expectedCount = ((long)totalLength + ControlFragmentation.MaxFragmentChunkBytes - 1) / ControlFragmentation.MaxFragmentChunkBytes;
        if (expectedCount != count)
            return false;
        int expectedChunkLength = fragment.FragmentIndex == count - 1
            ? (int)(totalLength - (long)(count - 1) * ControlFragmentation.MaxFragmentChunkBytes)
            : ControlFragmentation.MaxFragmentChunkBytes;
        if (chunk.Length != expectedChunkLength)
            return false;

        EvictExpired(nowMs);

        Entry? entry = null;
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].MessageId == fragment.MessageId)
            {
                entry = _entries[i];
                break;
            }
        }

        if (entry is null)
        {
            if (_entries.Count >= _maxInFlight)
                EvictOldest();
            entry = new Entry
            {
                MessageId = fragment.MessageId,
                TotalLength = totalLength,
                FragmentCount = (byte)count,
                ChunkLengths = new int[count],
                Received = new bool[count],
                Buffers = new byte[]?[count],
                FirstSeenMs = nowMs,
                LastSeenMs = nowMs,
            };
            _entries.Add(entry);
        }
        else if (entry.TotalLength != totalLength || entry.FragmentCount != count)
        {
            // Same id reused with inconsistent metadata: reject the fragment.
            return false;
        }

        int index = fragment.FragmentIndex;
        if (entry.Received![index])
            return false; // duplicate fragment

        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunk.Length);
        chunk.CopyTo(buffer, 0);
        entry.Buffers![index] = buffer;
        entry.ChunkLengths![index] = chunk.Length;
        entry.Received[index] = true;
        entry.ReceivedCount++;
        entry.LastSeenMs = nowMs;

        if (entry.ReceivedCount < entry.FragmentCount)
            return false;

        // All fragments present: assemble, decode and release pooled buffers.
        byte[] full = new byte[entry.TotalLength];
        try
        {
            int offset = 0;
            for (int i = 0; i < entry.FragmentCount; i++)
            {
                int len = entry.ChunkLengths![i];
                Buffer.BlockCopy(entry.Buffers![i]!, 0, full, offset, len);
                offset += len;
            }
        }
        finally
        {
            _entries.Remove(entry);
            ReturnBuffers(entry);
        }

        if (!ControlCodec.TryDeserialize(full, out ControlMessage? decoded) || decoded is null || decoded is FragmentMessage)
            return false;
        message = decoded;
        return true;
    }

    public void Clear()
    {
        for (int i = 0; i < _entries.Count; i++)
            ReturnBuffers(_entries[i]);
        _entries.Clear();
    }

    /// <summary>
    /// Evicts every in-flight entry older than <c>maxAgeMs</c> and releases its pooled buffers.
    /// Called automatically from <see cref="TryAdd"/> and also usable for idle cleanup.
    /// Returns the number of evicted entries.
    /// </summary>
    public int EvictExpired(long nowMs)
    {
        int removed = 0;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            Entry e = _entries[i];
            if (nowMs - e.FirstSeenMs >= _maxAgeMs)
            {
                _entries.RemoveAt(i);
                ReturnBuffers(e);
                removed++;
            }
        }
        return removed;
    }

    private void EvictOldest()
    {
        if (_entries.Count == 0)
            return;
        int oldestIndex = 0;
        long oldestSeen = _entries[0].LastSeenMs;
        for (int i = 1; i < _entries.Count; i++)
        {
            if (_entries[i].LastSeenMs < oldestSeen)
            {
                oldestSeen = _entries[i].LastSeenMs;
                oldestIndex = i;
            }
        }
        Entry e = _entries[oldestIndex];
        _entries.RemoveAt(oldestIndex);
        ReturnBuffers(e);
    }

    private static void ReturnBuffers(Entry entry)
    {
        byte[]?[]? buffers = entry.Buffers;
        if (buffers is null)
            return;
        for (int i = 0; i < buffers.Length; i++)
        {
            byte[]? b = buffers[i];
            if (b is not null)
            {
                ArrayPool<byte>.Shared.Return(b);
                buffers[i] = null;
            }
        }
    }
}
