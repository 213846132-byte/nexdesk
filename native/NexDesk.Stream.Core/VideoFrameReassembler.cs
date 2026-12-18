using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;

namespace NexDesk.Stream.Core;

/// <summary>
/// A fully reassembled Annex-B video frame. <see cref="Data"/> / <see cref="Memory"/> alias a pooled
/// buffer that is returned to <see cref="ArrayPool{T}"/> immediately after the
/// <see cref="VideoFrameReassembler.OnFrameCompleted"/> callback returns, so copy the bytes
/// (<see cref="ToArray"/> / <see cref="CopyTo"/>) if they must outlive the callback.
/// </summary>
public readonly struct ReassembledVideoFrame
{
    private readonly byte[] _buffer;

    internal ReassembledVideoFrame(byte[] buffer, int length, uint frameId, VideoFrameFlags flags, uint codecTimestampUs)
    {
        _buffer = buffer;
        Length = length;
        FrameId = frameId;
        Flags = flags;
        CodecTimestampUs = codecTimestampUs;
    }

    public uint FrameId { get; }
    public VideoFrameFlags Flags { get; }
    public uint CodecTimestampUs { get; }
    public int Length { get; }
    public bool IsKeyFrame => (Flags & VideoFrameFlags.KeyFrame) != 0;
    public bool IsHevc => (Flags & VideoFrameFlags.Hevc) != 0;

    /// <summary>View over the pooled frame buffer; valid only inside the completion callback.</summary>
    public ReadOnlySpan<byte> Data => _buffer.AsSpan(0, Length);

    /// <summary>Memory view over the pooled frame buffer; valid only inside the completion callback.</summary>
    public ReadOnlyMemory<byte> Memory => _buffer.AsMemory(0, Length);

    public byte[] ToArray() => Data.ToArray();

    public void CopyTo(Span<byte> destination)
    {
        if (destination.Length < Length)
            throw new ArgumentException($"Destination ({destination.Length}) is smaller than the frame ({Length}).", nameof(destination));
        Data.CopyTo(destination);
    }
}

/// <summary>
/// Bounded-latency Ch2 video reassembler with in-group XOR FEC recovery and zero per-frame
/// steady-state allocation:
/// <list type="bullet">
/// <item>Keeps at most 2..3 adjacent incomplete frames in a tiny active window (default 3).</item>
/// <item>Reconstructs any single missing data shard of a group from its parity shard, immediately.</item>
/// <item>Abandons stale incomplete frames when a newer frame arrives after <see cref="FrameMaxAgeMs"/>
/// (default 25 ms), when the window slides out, or when a newer frame completes first; emits
/// <see cref="OnFrameDropped"/>(frameId, needsKeyframe) so upstream can request an IDR.</item>
/// <item>Completed frames are delivered in increasing FrameId order and their pooled buffer is
/// returned to the pool right after <see cref="OnFrameCompleted"/> returns.</item>
/// </list>
/// Single-threaded use from the transport receive callback. Reentrant calls from callbacks are rejected.
/// </summary>
public sealed class VideoFrameReassembler
{
    public const int DefaultMaxActiveFrames = 3;
    public const double DefaultFrameMaxAgeMs = 25.0;
    public const int DefaultMaxFrameBytes = VideoShardCodec.MaxFrameBytes;

    private const int DataBitmapWords = VideoShardCodec.MaxDataShards / 64; // 64 words = 4096 bits
    private const int FecBitmapWords = VideoShardCodec.MaxFecShards / 64;   // 32 words = 2048 bits
    private const int MaxParityGroups = VideoShardCodec.MaxFecShards;       // 2048 parity groups

    private struct PendingDrop
    {
        public uint FrameId;
        public bool NeedsKeyframe;
    }

    private sealed class FrameSlot
    {
        public bool Active;
        public uint FrameId;
        public VideoFrameFlags Flags;
        public uint CodecTimestampUs;
        public int OriginalFrameBytes;
        public int DataShardCount;
        public int FecShardCount;
        public int GroupSize;
        public long FirstSeenMs;
        public int DataReceivedCount;
        public int Mtu;                 // 0 = not learned yet
        public bool HasPendingLast;
        public int PendingLastLength;
        public byte[]? Buffer;
        public readonly ulong[] DataBits = new ulong[DataBitmapWords];
        public readonly ulong[] FecBits = new ulong[FecBitmapWords];
        public readonly byte[] LastScratch = new byte[VideoShardCodec.MaxShardDataBytes];
        public readonly byte[]?[] ParityBuffers = new byte[]?[MaxParityGroups];
        public readonly int[] ParityLengths = new int[MaxParityGroups];
    }

    private readonly FrameSlot[] _slots;
    private readonly double _frameMaxAgeMs;
    private readonly int _maxFrameBytes;
    private bool _inCallback;
    private bool _disposed;
    private bool _hasNewest;
    private uint _newestFrameId;
    private bool _hasCompletedFrame;
    private uint _lastCompletedFrameId;
    private bool _hasCompletedKeyframe;
    private uint _lastCompletedKeyframeId;

    public VideoFrameReassembler(
        int maxActiveFrames = DefaultMaxActiveFrames,
        double frameMaxAgeMs = DefaultFrameMaxAgeMs,
        int maxFrameBytes = DefaultMaxFrameBytes)
    {
        if (maxActiveFrames < 2 || maxActiveFrames > 3)
            throw new ArgumentOutOfRangeException(nameof(maxActiveFrames), "The active frame window must be 2 or 3 frames.");
        if (double.IsNaN(frameMaxAgeMs) || double.IsInfinity(frameMaxAgeMs) || frameMaxAgeMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(frameMaxAgeMs));
        if (maxFrameBytes < VideoShardCodec.MaxShardDataBytes || maxFrameBytes > VideoShardCodec.MaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes));
        _slots = new FrameSlot[maxActiveFrames];
        // Bitmaps and parity arrays are sized to the protocol maxima once per slot at construction,
        // so absorbing shards never allocates metadata on the hot path.
        for (int i = 0; i < _slots.Length; i++)
            _slots[i] = new FrameSlot();
        _frameMaxAgeMs = frameMaxAgeMs;
        _maxFrameBytes = maxFrameBytes;
    }

    public int MaxActiveFrames => _slots.Length;
    public double FrameMaxAgeMs => _frameMaxAgeMs;
    public int MaxFrameBytes => _maxFrameBytes;

    /// <summary>Invoked for every completed frame; the frame's Data is only valid during the callback.</summary>
    public Action<ReassembledVideoFrame>? OnFrameCompleted { get; set; }

    /// <summary>
    /// Invoked when an incomplete frame is abandoned: (frameId, needsKeyframe). When needsKeyframe is
    /// true the decoder reference chain is broken and upstream should request an IDR/keyframe.
    /// </summary>
    public Action<uint, bool>? OnFrameDropped { get; set; }

    public long CompletedFrames { get; private set; }
    public long DroppedFrames { get; private set; }
    public long RecoveredShards { get; private set; }
    public long RejectedShards { get; private set; }
    public bool HasCompletedFrame => _hasCompletedFrame;
    public uint LastCompletedFrameId => _lastCompletedFrameId;

    public int ActiveFrames
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Active)
                    count++;
            }
            return count;
        }
    }

    /// <summary>
    /// Feeds one shard (decoded from a Ch2 payload) into the reassembler. Returns true when the shard
    /// was absorbed for an active frame, was a duplicate, or was valid late traffic for a frame that
    /// already completed / left the window (ignored). Returns false only when the shard is
    /// malformed or inconsistent with an open frame; those shards increment <see cref="RejectedShards"/>.
    /// Completion and drop notifications are raised synchronously.
    /// </summary>
    public bool AddShard(in VideoShardHeader header, ReadOnlySpan<byte> shardData, long nowMs)
    {
        if (_inCallback || _disposed)
        {
            RejectedShards++;
            return false;
        }
        if (!VideoShardCodec.ValidateHeader(in header, shardData.Length) || header.OriginalFrameBytes > (uint)_maxFrameBytes)
        {
            RejectedShards++;
            return false;
        }

        _inCallback = true;
        try
        {
            // 1) Abandon incomplete frames older than the incoming frame that already exceeded the max age.
            for (int i = 0; i < _slots.Length; i++)
            {
                FrameSlot s = _slots[i];
                if (s.Active && IsOlder(s.FrameId, header.FrameId) && nowMs - s.FirstSeenMs >= _frameMaxAgeMs)
                    AbandonSlot(s);
            }

            // 2) Locate (or open) the slot for this frame.
            FrameSlot? slot = null;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Active && _slots[i].FrameId == header.FrameId)
                {
                    slot = _slots[i];
                    break;
                }
            }

            if (slot != null)
            {
                if (!MetadataMatches(slot, in header))
                {
                    RejectedShards++;
                    return false;
                }
            }
            else
            {
                // Only strictly newer FrameIds may open a slot. Shards for frames that already
                // completed or fell out of the window (for example trailing parity shards arriving
                // after the last data shard completed the frame) are benign late traffic: ignore
                // them without counting a rejection.
                if (_hasNewest && !IsNewer(header.FrameId, _newestFrameId))
                    return true;

                slot = FindFreeSlot();
                if (slot is null)
                {
                    // Window slid out: evict the oldest incomplete frame immediately.
                    slot = FindOldestSlot();
                    AbandonSlot(slot);
                }
                InitializeSlot(slot, in header, nowMs);
                _hasNewest = true;
                _newestFrameId = header.FrameId;
            }

            // 3) Absorb the shard (data or parity) and recover a group whenever possible.
            bool accepted = header.IsParity
                ? AcceptParityShard(slot, header.ShardIndex - header.DataShardCount, shardData)
                : AcceptDataShard(slot, header.ShardIndex, shardData);
            if (!accepted)
            {
                RejectedShards++;
                return false;
            }

            // 4) Complete the frame as soon as every data shard is present (received or FEC recovered).
            if (slot.DataReceivedCount == slot.DataShardCount)
            {
                if (slot.HasPendingLast || slot.Mtu == 0)
                {
                    // Defensive: inconsistent state must never emit a partial frame.
                    RejectedShards++;
                    AbandonSlot(slot);
                    return false;
                }
                CompleteAndEmit(slot);
            }
            return true;
        }
        finally
        {
            _inCallback = false;
        }
    }

    // ---------------------------------------------------------------------
    // Data shards
    // ---------------------------------------------------------------------

    private bool AcceptDataShard(FrameSlot slot, int shardIndex, ReadOnlySpan<byte> data)
    {
        if (GetBit(slot.DataBits, shardIndex))
            return true; // duplicate shard

        if (!PlaceDataShard(slot, shardIndex, data))
            return false;

        SetBit(slot.DataBits, shardIndex);
        slot.DataReceivedCount++;
        UpdateGroup(slot, shardIndex / slot.GroupSize);
        return true;
    }

    /// <summary>
    /// Places a received data shard into the frame buffer. Contract enforced here: every data shard
    /// except the last has the same size (the MTU), the last shard holds the remaining bytes.
    /// </summary>
    private bool PlaceDataShard(FrameSlot slot, int index, ReadOnlySpan<byte> data)
    {
        int n = slot.DataShardCount;
        int len = data.Length;
        int bufferOffset;

        if (index < n - 1)
        {
            if (slot.Mtu != 0)
            {
                if (slot.Mtu != len)
                    return false;
            }
            else
            {
                if (!IsMtuConsistent(slot.OriginalFrameBytes, n, len))
                    return false;
                if (slot.HasPendingLast)
                {
                    long expectedLast = slot.OriginalFrameBytes - (long)(n - 1) * len;
                    if (slot.PendingLastLength != expectedLast)
                        return false;
                }
                CommitMtu(slot, len);
            }
            bufferOffset = index * slot.Mtu;
            data.CopyTo(slot.Buffer!.AsSpan(bufferOffset, len));
            return true;
        }

        // Last data shard.
        if (slot.Mtu != 0)
        {
            int expectedLast = slot.OriginalFrameBytes - (n - 1) * slot.Mtu;
            if (len != expectedLast || slot.HasPendingLast)
                return false;
            bufferOffset = (n - 1) * slot.Mtu;
            data.CopyTo(slot.Buffer!.AsSpan(bufferOffset, len));
            return true;
        }

        if (n == 1)
        {
            // Single-shard frame: this shard is the whole frame and the MTU equals the frame length.
            if (len != slot.OriginalFrameBytes || !IsMtuConsistent(slot.OriginalFrameBytes, 1, len))
                return false;
            CommitMtu(slot, len);
            data.CopyTo(slot.Buffer!.AsSpan(0, len));
            return true;
        }

        // Partial frame arrived before any non-last shard: stage the last shard until the MTU is known.
        if (slot.HasPendingLast)
            return false;
        data.CopyTo(slot.LastScratch.AsSpan(0, len));
        slot.HasPendingLast = true;
        slot.PendingLastLength = len;
        return true;
    }

    // ---------------------------------------------------------------------
    // Parity shards and XOR recovery
    // ---------------------------------------------------------------------

    private bool AcceptParityShard(FrameSlot slot, int group, ReadOnlySpan<byte> parityData)
    {
        if (group < 0 || group >= slot.FecShardCount)
            return false;
        if (GetBit(slot.FecBits, group))
            return true; // duplicate parity shard

        int start = group * slot.GroupSize;
        int k = Math.Min(slot.GroupSize, slot.DataShardCount - start);
        int maxLen = parityData.Length - 2 * k;
        if (maxLen < 1 || maxLen > VideoShardCodec.MaxShardDataBytes)
            return false;
        // Structural length table validation before spending any pooled memory.
        Span<int> lengths = stackalloc int[VideoShardCodec.MaxGroupSize];
        for (int j = 0; j < k; j++)
        {
            int l = BinaryPrimitives.ReadUInt16LittleEndian(parityData.Slice(maxLen + 2 * j, 2));
            if (l < 1 || l > maxLen)
                return false;
            lengths[j] = l;
        }
        // When the MTU is already known, reject parity shards whose length table contradicts the
        // deterministic uniform-MTU layout right away, so a corrupt parity cannot occupy the group slot.
        if (slot.Mtu != 0)
        {
            if (maxLen != ExpectedShardLength(slot, slot.Mtu, start))
                return false;
            for (int j = 0; j < k; j++)
            {
                if (lengths[j] != ExpectedShardLength(slot, slot.Mtu, start + j))
                    return false;
            }
        }

        int missing = CountMissingInGroup(slot, start, k);
        if (missing == 0)
            return true; // group already complete from data shards; parity is not needed

        byte[] buffer = ArrayPool<byte>.Shared.Rent(parityData.Length);
        parityData.CopyTo(buffer.AsSpan());
        slot.ParityBuffers[group] = buffer;
        slot.ParityLengths[group] = parityData.Length;
        SetBit(slot.FecBits, group);

        if (missing == 1)
            TryRecoverGroup(slot, group);
        return true;
    }

    private void UpdateGroup(FrameSlot slot, int group)
    {
        int start = group * slot.GroupSize;
        int k = Math.Min(slot.GroupSize, slot.DataShardCount - start);
        int missing = CountMissingInGroup(slot, start, k);
        if (missing == 0)
            ReleaseParityBuffer(slot, group);
        else if (missing == 1)
            TryRecoverGroup(slot, group);
    }

    /// <summary>
    /// Reconstructs the single missing data shard of a group from its stored parity shard, if any.
    /// Validates the parity length table against the uniform-MTU contract before touching the frame buffer.
    /// </summary>
    private void TryRecoverGroup(FrameSlot slot, int group)
    {
        byte[]? parityBuffer = slot.ParityBuffers[group];
        if (parityBuffer is null)
            return;

        int n = slot.DataShardCount;
        int start = group * slot.GroupSize;
        int k = Math.Min(slot.GroupSize, n - start);
        int missingIndex = -1;
        int missingCount = 0;
        for (int j = 0; j < k; j++)
        {
            int idx = start + j;
            if (!GetBit(slot.DataBits, idx))
            {
                missingIndex = idx;
                missingCount++;
                if (missingCount > 1)
                    return;
            }
        }
        if (missingCount != 1)
            return;

        int parityLength = slot.ParityLengths[group];
        ReadOnlySpan<byte> parity = parityBuffer.AsSpan(0, parityLength);
        int maxLen = parityLength - 2 * k;
        if (maxLen < 1 || maxLen > VideoShardCodec.MaxShardDataBytes)
            return;

        Span<int> lengths = stackalloc int[VideoShardCodec.MaxGroupSize];
        for (int j = 0; j < k; j++)
        {
            int l = BinaryPrimitives.ReadUInt16LittleEndian(parity.Slice(maxLen + 2 * j, 2));
            if (l < 1 || l > maxLen)
                return;
            lengths[j] = l;
        }

        int mtu;
        if (slot.Mtu != 0)
        {
            mtu = slot.Mtu;
        }
        else
        {
            if (start < n - 1)
            {
                // The group contains at least one non-last (full MTU) shard: maxLen is the MTU.
                mtu = maxLen;
            }
            else
            {
                // The group consists solely of the final shard: derive MTU from F - lastLen = (n-1) * MTU.
                int lastLen = lengths[0];
                if (n == 1)
                {
                    if (lastLen != slot.OriginalFrameBytes)
                        return;
                    mtu = lastLen;
                }
                else
                {
                    long remaining = (long)slot.OriginalFrameBytes - lastLen;
                    if (remaining <= 0 || remaining % (n - 1) != 0)
                        return;
                    mtu = (int)(remaining / (n - 1));
                }
            }
            if (!IsMtuConsistent(slot.OriginalFrameBytes, n, mtu))
                return;
            if (slot.HasPendingLast)
            {
                long expectedLast = slot.OriginalFrameBytes - (long)(n - 1) * mtu;
                if (slot.PendingLastLength != expectedLast)
                    return;
            }
            CommitMtu(slot, mtu); // flushes a staged last shard
        }

        // maxLen equals the expected length of the first shard of the group; every table entry must
        // match the deterministic uniform-MTU layout.
        if (maxLen != ExpectedShardLength(slot, mtu, start))
            return;
        for (int j = 0; j < k; j++)
        {
            if (lengths[j] != ExpectedShardLength(slot, mtu, start + j))
                return;
        }

        int missingLen = lengths[missingIndex - start];
        Span<byte> recovered = stackalloc byte[VideoShardCodec.MaxShardDataBytes];
        Span<byte> xor = recovered.Slice(0, maxLen);
        parity.Slice(0, maxLen).CopyTo(xor);

        byte[] frame = slot.Buffer!;
        for (int j = 0; j < k; j++)
        {
            int idx = start + j;
            if (idx == missingIndex)
                continue;
            int len = lengths[j];
            int offset = idx * mtu;
            for (int b = 0; b < len; b++)
                xor[b] ^= frame[offset + b];
        }

        recovered.Slice(0, missingLen).CopyTo(frame.AsSpan(missingIndex * mtu, missingLen));
        SetBit(slot.DataBits, missingIndex);
        slot.DataReceivedCount++;
        RecoveredShards++;
        ReleaseParityBuffer(slot, group);
    }

    // ---------------------------------------------------------------------
    // Completion, abandonment and slot bookkeeping
    // ---------------------------------------------------------------------

    private void CompleteAndEmit(FrameSlot slot)
    {
        uint frameId = slot.FrameId;
        VideoFrameFlags flags = slot.Flags;
        uint timestampUs = slot.CodecTimestampUs;
        int length = slot.OriginalFrameBytes;
        byte[] buffer = slot.Buffer!;

        // Detach the completed frame buffer and release its slot immediately so a throwing callback can
        // never leave a half-active slot behind, double-complete it or leak its pooled buffer.
        slot.Buffer = null;
        ReleaseSlotResources(slot);

        // Record completion metadata first so drop callbacks raised for older frames know whether a
        // newer keyframe has already completed.
        _hasCompletedFrame = true;
        _lastCompletedFrameId = frameId;
        if ((flags & VideoFrameFlags.KeyFrame) != 0)
        {
            _hasCompletedKeyframe = true;
            _lastCompletedKeyframeId = frameId;
        }
        CompletedFrames++;

        try
        {
            // A newer frame completed: release every older incomplete slot first, then deliver its
            // drop callback one by one. All slots are already inactive even if a callback throws.
            Span<PendingDrop> drops = stackalloc PendingDrop[_slots.Length];
            int dropCount = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                FrameSlot s = _slots[i];
                if (!s.Active || !IsOlder(s.FrameId, frameId))
                    continue;
                uint droppedId = s.FrameId;
                bool needsKeyframe = !(_hasCompletedKeyframe && IsNewer(_lastCompletedKeyframeId, droppedId));
                DroppedFrames++;
                ReleaseSlotResources(s);
                drops[dropCount++] = new PendingDrop { FrameId = droppedId, NeedsKeyframe = needsKeyframe };
            }

            Exception? firstCallbackError = null;
            for (int i = 0; i < dropCount; i++)
            {
                try
                {
                    OnFrameDropped?.Invoke(drops[i].FrameId, drops[i].NeedsKeyframe);
                }
                catch (Exception ex)
                {
                    firstCallbackError ??= ex;
                }
            }
            if (firstCallbackError is not null)
                ExceptionDispatchInfo.Capture(firstCallbackError).Throw();

            var frame = new ReassembledVideoFrame(buffer, length, frameId, flags, timestampUs);
            OnFrameCompleted?.Invoke(frame);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void AbandonSlot(FrameSlot slot)
    {
        uint frameId = slot.FrameId;
        DroppedFrames++;
        ReleaseSlotResources(slot);

        // If a keyframe newer than the dropped frame already completed, the reference chain restarts
        // at that keyframe and no additional IDR is needed. Otherwise continuity is broken.
        bool needsKeyframe = !(_hasCompletedKeyframe && IsNewer(_lastCompletedKeyframeId, frameId));
        OnFrameDropped?.Invoke(frameId, needsKeyframe);
    }

    /// <summary>
    /// Releases all active slot buffers and resets per-stream ordering/completion tracking so the
    /// reassembler can be reused after a reconnect or stream restart. Cumulative counters are kept.
    /// </summary>
    public void Clear()
    {
        if (_inCallback)
            throw new InvalidOperationException("Clear cannot be called from a reassembler callback.");
        ReleaseAllSlots();
        _hasNewest = false;
        _newestFrameId = 0;
        _hasCompletedFrame = false;
        _lastCompletedFrameId = 0;
        _hasCompletedKeyframe = false;
        _lastCompletedKeyframeId = 0;
    }

    /// <summary>Releases all pooled slot buffers. Idempotent; subsequent AddShard calls are rejected.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ReleaseAllSlots();
    }

    private void ReleaseAllSlots()
    {
        for (int i = 0; i < _slots.Length; i++)
            ReleaseSlotResources(_slots[i]);
    }

    private void InitializeSlot(FrameSlot slot, in VideoShardHeader header, long nowMs)
    {
        slot.Active = true;
        slot.FrameId = header.FrameId;
        slot.Flags = header.Flags & ~VideoFrameFlags.FecParity;
        slot.CodecTimestampUs = header.CodecTimestampUs;
        slot.OriginalFrameBytes = (int)header.OriginalFrameBytes;
        slot.DataShardCount = header.DataShardCount;
        slot.FecShardCount = header.FecShardCount;
        slot.GroupSize = header.GroupSize;
        slot.FirstSeenMs = nowMs;
        slot.DataReceivedCount = 0;
        slot.Mtu = 0;
        slot.HasPendingLast = false;
        slot.PendingLastLength = 0;
        Array.Clear(slot.DataBits, 0, slot.DataBits.Length);
        Array.Clear(slot.FecBits, 0, slot.FecBits.Length);
        for (int i = 0; i < slot.ParityBuffers.Length; i++)
            slot.ParityBuffers[i] = null;
        slot.Buffer = ArrayPool<byte>.Shared.Rent(slot.OriginalFrameBytes);
    }

    private static void ReleaseSlotResources(FrameSlot slot)
    {
        byte[]? buffer = slot.Buffer;
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            slot.Buffer = null;
        }
        for (int i = 0; i < slot.ParityBuffers.Length; i++)
        {
            byte[]? parity = slot.ParityBuffers[i];
            if (parity is not null)
            {
                ArrayPool<byte>.Shared.Return(parity);
                slot.ParityBuffers[i] = null;
            }
            slot.ParityLengths[i] = 0;
        }
        Array.Clear(slot.FecBits, 0, slot.FecBits.Length);
        Array.Clear(slot.DataBits, 0, slot.DataBits.Length);
        slot.Active = false;
        slot.HasPendingLast = false;
        slot.PendingLastLength = 0;
    }

    private static void ReleaseParityBuffer(FrameSlot slot, int group)
    {
        byte[]? parity = slot.ParityBuffers[group];
        if (parity is not null)
        {
            ArrayPool<byte>.Shared.Return(parity);
            slot.ParityBuffers[group] = null;
        }
        slot.ParityLengths[group] = 0;
        ClearBit(slot.FecBits, group);
    }

    private FrameSlot? FindFreeSlot()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Active)
                return _slots[i];
        }
        return null;
    }

    private FrameSlot FindOldestSlot()
    {
        FrameSlot oldest = _slots[0];
        for (int i = 1; i < _slots.Length; i++)
        {
            if (IsOlder(_slots[i].FrameId, oldest.FrameId))
                oldest = _slots[i];
        }
        return oldest;
    }

    private static bool MetadataMatches(FrameSlot slot, in VideoShardHeader header)
        => slot.DataShardCount == header.DataShardCount
           && slot.FecShardCount == header.FecShardCount
           && slot.GroupSize == header.GroupSize
           && slot.OriginalFrameBytes == (int)header.OriginalFrameBytes
           && slot.CodecTimestampUs == header.CodecTimestampUs
           && slot.Flags == (header.Flags & ~VideoFrameFlags.FecParity);

    private static bool IsMtuConsistent(int frameBytes, int dataShards, int mtu)
    {
        if (mtu < 1 || mtu > VideoShardCodec.MaxShardDataBytes)
            return false;
        if (frameBytes < 1 || dataShards < 1 || mtu > frameBytes)
            return false;
        long expectedShards = ((long)frameBytes + mtu - 1) / mtu;
        if (expectedShards != dataShards)
            return false;
        long lastLen = frameBytes - (long)(dataShards - 1) * mtu;
        return lastLen >= 1 && lastLen <= mtu;
    }

    private static int ExpectedShardLength(FrameSlot slot, int mtu, int index)
        => index < slot.DataShardCount - 1
            ? mtu
            : slot.OriginalFrameBytes - (slot.DataShardCount - 1) * mtu;

    private static void CommitMtu(FrameSlot slot, int mtu)
    {
        slot.Mtu = mtu;
        if (slot.HasPendingLast)
        {
            int n = slot.DataShardCount;
            slot.LastScratch.AsSpan(0, slot.PendingLastLength)
                .CopyTo(slot.Buffer!.AsSpan((n - 1) * mtu, slot.PendingLastLength));
            slot.HasPendingLast = false;
        }
    }

    private static int CountMissingInGroup(FrameSlot slot, int start, int k)
    {
        int missing = 0;
        for (int j = 0; j < k; j++)
        {
            if (!GetBit(slot.DataBits, start + j))
                missing++;
        }
        return missing;
    }

    private static bool GetBit(ulong[] bits, int index) => (bits[index >> 6] & (1UL << (index & 63))) != 0;
    private static void SetBit(ulong[] bits, int index) => bits[index >> 6] |= 1UL << (index & 63);
    private static void ClearBit(ulong[] bits, int index) => bits[index >> 6] &= ~(1UL << (index & 63));

    // Wrap-safe uint FrameId comparisons (valid as long as competing ids are within 2^31 of each other).
    private static bool IsNewer(uint a, uint b) => unchecked((int)(a - b)) > 0;
    private static bool IsOlder(uint a, uint b) => unchecked((int)(a - b)) < 0;
}
