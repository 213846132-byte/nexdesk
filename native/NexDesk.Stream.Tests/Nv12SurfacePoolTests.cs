using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NexDesk.Stream.Host;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

[Trait("Category", "HardwareGpu")]
public sealed class Nv12SurfacePoolTests
{
    private readonly ITestOutputHelper _output;

    public Nv12SurfacePoolTests(ITestOutputHelper output) => _output = output;

    private sealed class PoolGpuFixture : IDisposable
    {
        private readonly IDXGIAdapter1 _adapter;
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly ID3D11Multithread _multithread;
        private readonly ID3D11VideoDevice _videoDevice;
        private readonly ID3D11VideoContext _videoContext;
        private readonly ID3D11VideoProcessorEnumerator _enumerator;
        private readonly ID3D11VideoProcessor _processor;

        public Nv12SurfacePool Pool { get; }

        public PoolGpuFixture(int capacity, int width = 320, int height = 180)
        {
            _adapter = GpuDeviceHelper.FindBestHardwareAdapter();
            GpuDeviceHelper.CreateDevice(_adapter, out _device, out _context);
            _multithread = _context.QueryInterface<ID3D11Multithread>();
            _multithread.SetMultithreadProtected(true);
            _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
            _videoContext = _context.QueryInterface<ID3D11VideoContext>();
            var rate = new Rational(60, 1);
            _enumerator = _videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = rate,
                OutputFrameRate = rate,
                InputWidth = width,
                InputHeight = height,
                OutputWidth = width,
                OutputHeight = height,
                Usage = VideoUsage.PlaybackNormal,
            });
            _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);
            _videoContext.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
            Pool = new Nv12SurfacePool(_device, _videoDevice, _enumerator, width, height, capacity);
        }

        public void Dispose()
        {
            Pool.Dispose();
            _processor.Dispose();
            _enumerator.Dispose();
            _videoContext.Dispose();
            _videoDevice.Dispose();
            _multithread.Dispose();
            _context.Dispose();
            _device.Dispose();
            _adapter.Dispose();
        }
    }

    [Fact]
    public void Acquire_Return_ReusesSlot_AndTracksCounts()
    {
        using var gpu = new PoolGpuFixture(capacity: 6);
        var pool = gpu.Pool;

        Assert.Equal(6, pool.Capacity);
        Assert.Equal(6, pool.AvailableCount);
        Assert.Equal(0, pool.OverflowAllocations);

        var first = pool.Acquire(TimeSpan.FromMilliseconds(5));
        Assert.True(first.IsValid);
        Assert.False(first.IsOverflow);
        IntPtr firstPointer = first.Texture.NativePointer;
        Assert.Equal(1, pool.LeasedCount);
        Assert.Equal(5, pool.AvailableCount);
        first.Dispose();

        Assert.Equal(0, pool.LeasedCount);
        Assert.Equal(6, pool.AvailableCount);

        var second = pool.Acquire(TimeSpan.FromMilliseconds(5));
        Assert.False(second.IsOverflow);
        Assert.Equal(firstPointer, second.Texture.NativePointer);
        second.Dispose();

        Assert.Equal(2, pool.TotalAcquires);
        Assert.Equal(2, pool.TotalReturns);
        Assert.Equal(0, pool.OverflowAllocations);
    }

    [Fact]
    public void Acquire_SkipsSlotWithExternalComReference_UntilReleased()
    {
        using var gpu = new PoolGpuFixture(capacity: 1);
        var pool = gpu.Pool;
        var lease = pool.Acquire(TimeSpan.FromMilliseconds(5));
        IntPtr pointer = lease.Texture.NativePointer;
        int baseCount = pool.GetSlotBaseReferenceCount(0);
        Assert.Equal(baseCount, pool.GetSlotReferenceCount(0));

        // Simulate an async hardware MFT / DXGI surface buffer holding its own COM reference.
        int afterExternalAddRef = Marshal.AddRef(pointer);
        Assert.Equal(baseCount + 1, afterExternalAddRef);
        lease.Dispose();

        // The slot is logically returned but must never be handed out while externally referenced.
        Assert.False(pool.IsSlotIdle(0));
        Assert.False(pool.TryAcquire(out _));
        Assert.Equal(1, pool.ComBusySkips);

        var overflow = pool.Acquire(TimeSpan.FromMilliseconds(10));
        Assert.True(overflow.IsOverflow);
        Assert.NotEqual(pointer, overflow.Texture.NativePointer);
        Assert.Equal(1, pool.OverflowAllocations);
        Assert.Equal(1, pool.OverflowActive);

        overflow.Dispose();
        Assert.Equal(0, pool.OverflowActive);
        Assert.Equal(1, pool.OverflowAllocations); // counted, not reused silently

        // Encoder drops its reference: the original slot becomes immediately reusable.
        Marshal.Release(pointer);
        Assert.True(pool.IsSlotIdle(0));
        Assert.True(pool.TryAcquire(out var reused));
        Assert.False(reused.IsOverflow);
        Assert.Equal(pointer, reused.Texture.NativePointer);
        reused.Dispose();
        Assert.Equal(1, pool.OverflowAllocations);
    }

    [Fact]
    public void SteadyState_120Frames_WithInFlightComReferences_ZeroOverflow()
    {
        using var gpu = new PoolGpuFixture(capacity: 6);
        var pool = gpu.Pool;
        var inFlight = new Queue<(Nv12SurfaceLease Lease, IntPtr Pointer)>();
        var distinctTextures = new HashSet<IntPtr>();

        for (int frame = 0; frame < 120; frame++)
        {
            var lease = pool.Acquire(TimeSpan.FromMilliseconds(10));
            Assert.False(lease.IsOverflow, $"Frame {frame} unexpectedly needed an overflow surface.");
            IntPtr pointer = lease.Texture.NativePointer;
            distinctTextures.Add(pointer);

            // Simulate the async encoder/buffer keeping the texture alive while in flight.
            Marshal.AddRef(pointer);
            inFlight.Enqueue((lease, pointer));

            // Encoder completes the oldest frame and releases both wrapper and COM reference.
            if (inFlight.Count > 3)
            {
                var done = inFlight.Dequeue();
                done.Lease.Dispose();
                Marshal.Release(done.Pointer);
            }
        }

        while (inFlight.Count > 0)
        {
            var done = inFlight.Dequeue();
            done.Lease.Dispose();
            Marshal.Release(done.Pointer);
        }

        Assert.Equal(120, pool.TotalAcquires);
        Assert.Equal(120, pool.TotalReturns);
        Assert.Equal(0, pool.OverflowAllocations);
        Assert.Equal(0, pool.OverflowActive);
        Assert.InRange(distinctTextures.Count, 3, 6);
        Assert.Equal(6, pool.AvailableCount);
        Assert.Equal(0, pool.LeasedCount);
        _output.WriteLine($"frames=120 distinctSurfaceSlots={distinctTextures.Count} overflowAllocations={pool.OverflowAllocations}");
    }

    [Fact]
    public void Dispose_ReleasesEveryPoolComReference()
    {
        var gpu = new PoolGpuFixture(capacity: 2);
        var pool = gpu.Pool;
        var lease0 = pool.Acquire(TimeSpan.FromMilliseconds(5));
        var lease1 = pool.Acquire(TimeSpan.FromMilliseconds(5));
        IntPtr p0 = lease0.Texture.NativePointer;
        IntPtr p1 = lease1.Texture.NativePointer;
        Assert.NotEqual(p0, p1);

        // Keep one external reference on each texture so we can observe the final count after
        // the pool drops its own texture + view references.
        Marshal.AddRef(p0);
        Marshal.AddRef(p1);
        lease0.Dispose();
        lease1.Dispose();
        pool.Dispose();

        Assert.Equal(0, Marshal.Release(p0));
        Assert.Equal(0, Marshal.Release(p1));
        Assert.Throws<ObjectDisposedException>(() => pool.Acquire(TimeSpan.Zero));
        gpu.Dispose();
    }
}
