using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NexDesk.Stream.Host;

/// <summary>
/// A fixed pool of NV12 GPU textures paired with their pre-created video-processor output views.
/// Eliminates per-frame CreateTexture2D/CreateVideoProcessorOutputView calls on the capture hot path.
/// A slot is only handed out again once its COM reference count has dropped back to the pool's own
/// base count, which proves that asynchronous Media Foundation encoders have fully released the
/// surface (including any DXGI surface buffers or samples still referencing it).
/// </summary>
public sealed class Nv12SurfacePool : IDisposable
{
    public const int DefaultCapacity = 6;
    public static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromMilliseconds(50);

    private sealed class Slot
    {
        public ID3D11Texture2D Texture = null!;
        public ID3D11VideoProcessorOutputView OutputView = null!;
        public IntPtr NativeTexture;
        public int BaseReferenceCount;
        public bool Leased;
        public long Generation;
        public bool Disposed;
    }

    internal sealed class OverflowSurface : IDisposable
    {
        private readonly Nv12SurfacePool _owner;
        public ID3D11Texture2D Texture = null!;
        public ID3D11VideoProcessorOutputView OutputView = null!;
        private int _disposed;

        public OverflowSurface(Nv12SurfacePool owner) => _owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            OutputView?.Dispose();
            Texture?.Dispose();
            _owner.NotifyOverflowReturned();
        }
    }

    private readonly object _gate = new();
    private readonly ID3D11Device _device;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoProcessorEnumerator _enumerator;
    private readonly Slot[] _slots;
    private readonly int _width;
    private readonly int _height;
    private bool _disposed;

    private long _totalAcquires;
    private long _totalReturns;
    private long _overflowAllocations;
    private long _comBusySkips;
    private int _overflowActive;

    public Nv12SurfacePool(
        ID3D11Device device,
        ID3D11VideoDevice videoDevice,
        ID3D11VideoProcessorEnumerator enumerator,
        int width,
        int height,
        int capacity = DefaultCapacity)
    {
        if (device is null) throw new ArgumentNullException(nameof(device));
        if (videoDevice is null) throw new ArgumentNullException(nameof(videoDevice));
        if (enumerator is null) throw new ArgumentNullException(nameof(enumerator));
        if (width < 2 || width > ushort.MaxValue || (width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width), "NV12 width must be an even value in [2, 65535].");
        if (height < 2 || height > ushort.MaxValue || (height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(height), "NV12 height must be an even value in [2, 65535].");
        if (capacity < 1 || capacity > 64)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Pool capacity must be in [1, 64].");

        _device = device;
        _videoDevice = videoDevice;
        _enumerator = enumerator;
        _width = width;
        _height = height;
        _slots = new Slot[capacity];

        try
        {
            for (int i = 0; i < capacity; i++)
                _slots[i] = CreateSlot();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int Width => _width;
    public int Height => _height;
    public int Capacity => _slots.Length;

    /// <summary>Number of slots that are neither leased nor referenced by external COM holders.</summary>
    public int AvailableCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                for (int i = 0; i < _slots.Length; i++)
                {
                    if (!_slots[i].Disposed && !_slots[i].Leased && IsComIdle(_slots[i]))
                        count++;
                }
                return count;
            }
        }
    }

    /// <summary>Number of logically checked-out slots (including slots whose COM refs are still draining).</summary>
    public int LeasedCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                for (int i = 0; i < _slots.Length; i++)
                {
                    if (_slots[i].Leased)
                        count++;
                }
                return count;
            }
        }
    }

    public long TotalAcquires => Interlocked.Read(ref _totalAcquires);
    public long TotalReturns => Interlocked.Read(ref _totalReturns);
    public long OverflowAllocations => Interlocked.Read(ref _overflowAllocations);
    public int OverflowActive => Volatile.Read(ref _overflowActive);
    public long ComBusySkips => Interlocked.Read(ref _comBusySkips);

    /// <summary>
    /// Returns true when the slot is free both logically and at the COM reference-count level.
    /// </summary>
    public bool IsSlotIdle(int slotIndex)
    {
        lock (_gate)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length)
                return false;
            Slot slot = _slots[slotIndex];
            return !slot.Disposed && !slot.Leased && IsComIdle(slot);
        }
    }

    /// <summary>Current COM reference count of a slot texture (diagnostics/tests only).</summary>
    public int GetSlotReferenceCount(int slotIndex)
    {
        lock (_gate)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length || _slots[slotIndex].Disposed)
                return 0;
            Slot slot = _slots[slotIndex];
            int afterAddRef = Marshal.AddRef(slot.NativeTexture);
            Marshal.Release(slot.NativeTexture);
            return afterAddRef - 1;
        }
    }

    /// <summary>Base COM reference count owned by the pool itself for a slot texture.</summary>
    public int GetSlotBaseReferenceCount(int slotIndex)
    {
        lock (_gate)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length || _slots[slotIndex].Disposed)
                return 0;
            return _slots[slotIndex].BaseReferenceCount;
        }
    }

    /// <summary>
    /// Borrows a truly idle slot, waiting up to <paramref name="timeout"/> for a slot to become
    /// reusable. Only when every slot stays busy (or externally referenced) for the whole timeout
    /// does the pool fall back to a counted overflow surface so capture keeps running instead of
    /// overwriting memory the encoder is still reading.
    /// </summary>
    public Nv12SurfaceLease Acquire(TimeSpan? timeout = null)
    {
        TimeSpan wait = timeout ?? DefaultAcquireTimeout;
        if (wait < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        long startTicks = Stopwatch.GetTimestamp();
        long timeoutTicks = (long)(wait.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            lock (_gate)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(Nv12SurfacePool));
                if (TryAcquireIdleLocked(out Nv12SurfaceLease lease))
                    return lease;

                long elapsed = Stopwatch.GetTimestamp() - startTicks;
                if (elapsed >= timeoutTicks)
                    break;
                // Timed wait: an external COM holder does not pulse the monitor when it releases
                // the texture, so poll at a short interval while also waking immediately on Return.
                Monitor.Wait(_gate, 1);
            }
        }

        return CreateOverflowLease();
    }

    /// <summary>Non-blocking borrow: returns false when no slot is free or COM-idle right now.</summary>
    public bool TryAcquire(out Nv12SurfaceLease lease)
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Nv12SurfacePool));
            return TryAcquireIdleLocked(out lease);
        }
    }

    private bool TryAcquireIdleLocked(out Nv12SurfaceLease lease)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            Slot slot = _slots[i];
            if (slot.Disposed || slot.Leased)
                continue;
            if (!IsComIdle(slot))
            {
                // External holder (async MFT / sample / buffer) still references the texture.
                // Never reuse it until the COM ref count returns to our own base count.
                Interlocked.Increment(ref _comBusySkips);
                continue;
            }
            slot.Leased = true;
            slot.Generation++;
            Interlocked.Increment(ref _totalAcquires);
            lease = new Nv12SurfaceLease(this, i, slot.Generation, slot.Texture, slot.OutputView);
            return true;
        }
        lease = default;
        return false;
    }

    internal void ReturnSlot(int slotIndex, long generation)
    {
        lock (_gate)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length)
                return;
            Slot slot = _slots[slotIndex];
            // Ignore double-dispose of an old lease; the generation guards against a stale lease
            // releasing a slot that has already been handed to a newer caller.
            if (slot.Disposed || !slot.Leased || slot.Generation != generation)
                return;
            slot.Leased = false;
            Interlocked.Increment(ref _totalReturns);
            Monitor.PulseAll(_gate);
        }
    }

    private Nv12SurfaceLease CreateOverflowLease()
    {
        // Last-resort safety valve: allocate a dedicated surface owned by this lease and count it.
        // Steady state should never reach this path.
        var overflow = new OverflowSurface(this);
        Interlocked.Increment(ref _overflowAllocations);
        Interlocked.Increment(ref _overflowActive);
        Interlocked.Increment(ref _totalAcquires);
        try
        {
            CreateResources(out overflow.Texture, out overflow.OutputView);
        }
        catch
        {
            Interlocked.Decrement(ref _overflowAllocations);
            overflow.Dispose();
            throw;
        }
        return new Nv12SurfaceLease(-1, overflow);
    }

    internal void NotifyOverflowReturned()
    {
        Interlocked.Decrement(ref _overflowActive);
        Interlocked.Increment(ref _totalReturns);
    }

    private bool IsComIdle(Slot slot)
    {
        // Marshal.AddRef returns the count after incrementing; if the texture is idle that is
        // exactly base + 1 (our temporary AddRef), so the Release brings it straight back to base.
        int afterAddRef = Marshal.AddRef(slot.NativeTexture);
        Marshal.Release(slot.NativeTexture);
        return afterAddRef == slot.BaseReferenceCount + 1;
    }

    private Slot CreateSlot()
    {
        var slot = new Slot();
        try
        {
            CreateResources(out slot.Texture, out slot.OutputView);
            slot.NativeTexture = slot.Texture.NativePointer;
            int afterAddRef = Marshal.AddRef(slot.NativeTexture);
            int baseline = Marshal.Release(slot.NativeTexture);
            slot.BaseReferenceCount = baseline;
            if (afterAddRef != baseline + 1)
                throw new InvalidOperationException("Unexpected COM reference count while initializing the NV12 texture pool.");
            return slot;
        }
        catch
        {
            slot.OutputView?.Dispose();
            slot.Texture?.Dispose();
            throw;
        }
    }

    private void CreateResources(out ID3D11Texture2D texture, out ID3D11VideoProcessorOutputView outputView)
    {
        texture = _device.CreateTexture2D(new Texture2DDescription(
            Format.NV12, _width, _height, 1, 1, BindFlags.RenderTarget));
        try
        {
            outputView = _videoDevice.CreateVideoProcessorOutputView(texture, _enumerator,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    /// <summary>Releases every pooled texture and output view. Idempotent.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            for (int i = 0; i < _slots.Length; i++)
            {
                Slot slot = _slots[i];
                if (slot is null || slot.Disposed)
                    continue;
                slot.Disposed = true;
                slot.Leased = false;
                slot.OutputView?.Dispose();
                slot.Texture?.Dispose();
                slot.OutputView = null!;
                slot.Texture = null!;
                slot.NativeTexture = IntPtr.Zero;
            }
            Monitor.PulseAll(_gate);
        }
    }
}

/// <summary>
/// A borrowed NV12 surface. For pooled slots the lease only holds indices; for the rare overflow
/// slot it owns the extra resources and releases them on Dispose. Disposing the lease returns the
/// slot to the pool; the pool still refuses to reuse it until all external COM references are gone.
/// </summary>
public readonly struct Nv12SurfaceLease : IDisposable
{
    private readonly Nv12SurfacePool? _pool;
    private readonly int _slotIndex;
    private readonly long _generation;
    private readonly Nv12SurfacePool.OverflowSurface? _overflow;
    private readonly ID3D11Texture2D? _texture;
    private readonly ID3D11VideoProcessorOutputView? _view;

    internal Nv12SurfaceLease(Nv12SurfacePool pool, int slotIndex, long generation, ID3D11Texture2D texture, ID3D11VideoProcessorOutputView view)
    {
        _pool = pool;
        _slotIndex = slotIndex;
        _generation = generation;
        _overflow = null;
        _texture = texture;
        _view = view;
    }

    internal Nv12SurfaceLease(int slotIndex, Nv12SurfacePool.OverflowSurface overflow)
    {
        _pool = null;
        _slotIndex = slotIndex;
        _generation = 0;
        _overflow = overflow;
        _texture = overflow.Texture;
        _view = overflow.OutputView;
    }

    public bool IsValid => _texture is not null && _view is not null;
    public bool IsOverflow => _overflow is not null;
    public int SlotIndex => _slotIndex;
    public ID3D11Texture2D Texture => _texture ?? throw new InvalidOperationException("The surface lease is empty.");
    public ID3D11VideoProcessorOutputView OutputView => _view ?? throw new InvalidOperationException("The surface lease is empty.");

    public void Dispose()
    {
        if (_pool is not null)
            _pool.ReturnSlot(_slotIndex, _generation);
        else
            _overflow?.Dispose();
    }
}
