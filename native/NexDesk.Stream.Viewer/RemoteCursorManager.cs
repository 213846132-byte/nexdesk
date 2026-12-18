using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Consumes host cursor messages and renders the remote cursor as a real local Windows hardware
/// cursor (<c>HCURSOR</c>) with zero added latency (no overlay compositing, the OS draws it).
/// <list type="bullet">
/// <item><see cref="CursorFormat.Mono"/>: 1-bpp AND/XOR masks (DXGI layout: AND rows then XOR rows)
/// are repacked into a top-down 1-bpp DIB passed as ICONINFO.hbmMask with hbmColor = NULL, giving
/// native monochrome inversion semantics.</item>
/// <item><see cref="CursorFormat.Color"/>: 32-bpp BGRA pixels with straight alpha plus a derived
/// 1-bpp AND mask (transparent where alpha == 0).</item>
/// <item><see cref="CursorFormat.MaskedColor"/>: 32-bpp BGRA where the high byte is the DXGI alpha
/// mask (0xFF opaque, 0x00 transparent), plus the matching AND mask.</item>
/// </list>
/// Icons are built with <c>CreateIconIndirect</c>; temporary DIB sections are always deleted after
/// creation. A bounded LRU cache keyed by <see cref="CursorShapeMessage.CursorHash"/> (default 32
/// entries) makes repeated shapes a zero-GDI-work pointer swap. Eviction and <see cref="Dispose"/>
/// always call <c>DestroyIcon</c>, so the process GDI handle count stays flat.
/// </summary>
public sealed class RemoteCursorManager : IDisposable
{
    public const int DefaultCacheCapacity = 32;
    public const int MaxRetiredHandles = 32;
    private const int MaxCursorDimension = 512;

    private sealed class CacheEntry
    {
        public uint Hash;
        public CursorFormat Format;
        public int Width;
        public int Height;
        public int HotspotX;
        public int HotspotY;
        public int PixelLength;
        public byte[] Pixels = Array.Empty<byte>();
        public IntPtr Handle;
    }

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Dictionary<uint, LinkedListNode<CacheEntry>> _map = new();
    private readonly LinkedList<CacheEntry> _lru = new(); // First = most recently used.
    // Handles replaced while they might still be the OS thread cursor (hash-collision rebuild) are
    // retired here and only destroyed on Dispose, never while Windows may still be rendering them.
    private readonly List<IntPtr> _retiredHandles = new();

    private IntPtr _currentHandle;
    private bool _hasCursor;
    private bool _shapeVisible = true;
    private bool _positionVisible = true;
    private bool _disposed;
    private CursorPosMessage? _lastPosition;

    private long _created;
    private long _cacheHits;
    private long _evictions;
    private long _destroyed;
    private long _rejected;

    public RemoteCursorManager(int capacity = DefaultCacheCapacity)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Cursor cache capacity must be positive.");
        _capacity = capacity;
    }

    public int Capacity => _capacity;

    public int CacheCount
    {
        get { lock (_gate) return _map.Count; }
    }

    public bool HasCursor
    {
        get { lock (_gate) return _hasCursor; }
    }

    /// <summary>True only when a cursor shape exists and both shape and position report visible.</summary>
    public bool IsCursorVisible
    {
        get { lock (_gate) return !_disposed && _hasCursor && _shapeVisible && _positionVisible; }
    }

    /// <summary>
    /// Native HCURSOR for the current remote cursor, or <see cref="IntPtr.Zero"/> when disposed,
    /// no shape has arrived yet, or the remote cursor is hidden. The handle stays owned by this
    /// manager and is valid until the entry is evicted or the manager is disposed.
    /// </summary>
    public IntPtr CurrentCursorHandle
    {
        get
        {
            lock (_gate)
            {
                if (_disposed || !_hasCursor || !_shapeVisible || !_positionVisible)
                    return IntPtr.Zero;
                return _currentHandle;
            }
        }
    }

    public CursorPosMessage? LastPosition
    {
        get { lock (_gate) return _lastPosition; }
    }

    public long CreatedCount { get { lock (_gate) return _created; } }
    public long CacheHitCount { get { lock (_gate) return _cacheHits; } }
    public long EvictedCount { get { lock (_gate) return _evictions; } }
    public long DestroyedCount { get { lock (_gate) return _destroyed; } }
    public long RejectedCount { get { lock (_gate) return _rejected; } }
    internal int RetiredHandleCount { get { lock (_gate) return _retiredHandles.Count; } }

    /// <summary>
    /// Applies a remote cursor shape. Returns true when a valid shape is now current (cache hit
    /// or newly created); false for invalid payloads.
    /// </summary>
    public bool ApplyCursorShape(CursorShapeMessage shape)
    {
        if (shape is null)
            throw new ArgumentNullException(nameof(shape));

        lock (_gate)
        {
            if (_disposed)
                return false;

            if (!TryValidateShape(shape))
            {
                _rejected++;
                return false;
            }
            // Only valid shapes may update visibility; a malformed payload must not hide/show.
            _shapeVisible = shape.Visible;

            if (_map.TryGetValue(shape.CursorHash, out LinkedListNode<CacheEntry>? node))
            {
                CacheEntry cached = node.Value;
                if (MetadataMatches(cached, shape) && PixelsMatch(cached, shape))
                {
                    // Cache hit: zero GDI work, just mark most-recently-used and switch instantly.
                    _cacheHits++;
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    _currentHandle = cached.Handle;
                    _hasCursor = true;
                    return true;
                }

                // Same hash but different metadata or pixel content (hash collision): retire the
                // stale icon (it is likely still the OS cursor until the owner pushes the
                // replacement) and rebuild.
                _map.Remove(shape.CursorHash);
                _lru.Remove(node);
                RetireHandleLocked(cached.Handle);
                cached.Handle = IntPtr.Zero;
            }

            IntPtr handle = CreateCursorFromShape(shape);
            if (handle == IntPtr.Zero)
            {
                _rejected++;
                return false;
            }
            _created++;

            var entry = new CacheEntry
            {
                Hash = shape.CursorHash,
                Format = shape.Format,
                Width = shape.Width,
                Height = shape.Height,
                HotspotX = shape.HotspotX,
                HotspotY = shape.HotspotY,
                PixelLength = shape.PixelData.Length,
                Pixels = (byte[])shape.PixelData.Clone(),
                Handle = handle,
            };
            var fresh = new LinkedListNode<CacheEntry>(entry);
            _lru.AddFirst(fresh);
            _map[shape.CursorHash] = fresh;
            _currentHandle = handle;
            _hasCursor = true;

            while (_map.Count > _capacity && _lru.Last is not null)
            {
                LinkedListNode<CacheEntry> tail = _lru.Last;
                _lru.RemoveLast();
                _map.Remove(tail.Value.Hash);
                DestroyEntry(tail.Value);
                _evictions++;
            }
            return true;
        }
    }

    /// <summary>Records a CursorPos update; toggling Visible also drives hide/show of the cursor.</summary>
    public void ApplyCursorPosition(CursorPosMessage position)
    {
        if (position is null)
            throw new ArgumentNullException(nameof(position));
        lock (_gate)
        {
            if (_disposed)
                return;
            _lastPosition = position;
            _positionVisible = position.Visible;
        }
    }

    private static bool MetadataMatches(CacheEntry entry, CursorShapeMessage shape)
        => entry.Format == shape.Format
           && entry.Width == shape.Width
           && entry.Height == shape.Height
           && entry.HotspotX == shape.HotspotX
           && entry.HotspotY == shape.HotspotY
           && entry.PixelLength == shape.PixelData.Length;

    private static bool PixelsMatch(CacheEntry entry, CursorShapeMessage shape)
        => entry.Pixels.Length == shape.PixelData.Length
           && entry.Pixels.AsSpan().SequenceEqual(shape.PixelData);

    private void RetireHandleLocked(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
            return;
        _retiredHandles.Add(handle);
        // Bound the retired-handle list: once the cap is exceeded, destroy the oldest retired
        // icons (the OS has long since moved on to a newer cursor handle).
        while (_retiredHandles.Count > MaxRetiredHandles)
        {
            IntPtr oldest = _retiredHandles[0];
            _retiredHandles.RemoveAt(0);
            ViewerNativeMethods.DestroyIcon(oldest);
            _destroyed++;
        }
    }

    private static bool TryValidateShape(CursorShapeMessage shape)
    {
        int w = shape.Width;
        int h = shape.Height;
        if (w <= 0 || h <= 0 || w > MaxCursorDimension || h > MaxCursorDimension)
            return false;
        byte[]? pixels = shape.PixelData;
        if (pixels is null || pixels.Length == 0)
            return false;

        switch (shape.Format)
        {
            case CursorFormat.Mono:
            {
                int totalRows = h * 2;
                if (pixels.Length % totalRows != 0)
                    return false;
                int pitch = pixels.Length / totalRows;
                return pitch >= (w + 7) / 8;
            }
            case CursorFormat.Color:
            case CursorFormat.MaskedColor:
                return pixels.Length >= w * h * 4;
            default:
                return false;
        }
    }

    private void DestroyEntry(CacheEntry entry)
    {
        if (entry.Handle != IntPtr.Zero)
        {
            ViewerNativeMethods.DestroyIcon(entry.Handle);
            entry.Handle = IntPtr.Zero;
            _destroyed++;
        }
    }

    // ---------------------------------------------------------------------
    // Win32 icon construction
    // ---------------------------------------------------------------------

    private static IntPtr CreateCursorFromShape(CursorShapeMessage shape)
    {
        try
        {
            return shape.Format == CursorFormat.Mono
                ? CreateMonochromeCursor(shape)
                : CreateColorCursor(shape);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// DXGI monochrome cursor: PixelData = AND mask rows followed by XOR mask rows, each
    /// Height rows of <c>pitch = PixelData.Length / (2 * Height)</c> bytes. Windows expects a
    /// single 1-bpp bitmap of 2 * Height rows (top half AND, bottom half XOR) as ICONINFO.hbmMask
    /// with hbmColor = NULL.
    /// </summary>
    private static unsafe IntPtr CreateMonochromeCursor(CursorShapeMessage shape)
    {
        int width = shape.Width;
        int height = shape.Height;
        byte[] pixels = shape.PixelData;
        int pitch = pixels.Length / (2 * height);
        int dibStride = ((width + 31) / 32) * 4;
        int totalRows = 2 * height;
        int totalBytes = dibStride * totalRows;

        var bmi = new ViewerNativeMethods.BitmapInfo
        {
            Header = new ViewerNativeMethods.BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<ViewerNativeMethods.BitmapInfoHeader>(),
                Width = width,
                Height = -totalRows, // top-down DIB: rows are stored top to bottom
                Planes = 1,
                BitCount = 1,
                Compression = ViewerNativeMethods.BiRgb,
            },
        };
        IntPtr hbm = ViewerNativeMethods.CreateDIBSection(IntPtr.Zero, ref bmi, ViewerNativeMethods.DibRgbColors, out IntPtr bits, IntPtr.Zero, 0);
        if (hbm == IntPtr.Zero)
            return IntPtr.Zero;

        try
        {
            if (bits == IntPtr.Zero)
                return IntPtr.Zero;

            new Span<byte>((void*)bits, totalBytes).Clear();
            int copyPerRow = Math.Min(pitch, dibStride);
            for (int y = 0; y < totalRows; y++)
            {
                Marshal.Copy(pixels, y * pitch, IntPtr.Add(bits, y * dibStride), copyPerRow);
            }

            var info = new ViewerNativeMethods.IconInfo
            {
                // ICONINFO.fIcon = FALSE means "this is a cursor", so the hotspot is honoured.
                IsIcon = false,
                HotspotX = ClampHotspot(shape.HotspotX, width),
                HotspotY = ClampHotspot(shape.HotspotY, height),
                MaskBitmap = hbm,
                ColorBitmap = IntPtr.Zero,
            };
            return ViewerNativeMethods.CreateIconIndirect(ref info);
        }
        finally
        {
            ViewerNativeMethods.DeleteObject(hbm);
        }
    }

    /// <summary>
    /// Color / masked-color cursor: 32-bpp top-down BGRA DIB (alpha = pixel alpha for Color, high
    /// byte mask for MaskedColor) plus a 1-bpp AND mask marking fully transparent pixels.
    /// </summary>
    private static unsafe IntPtr CreateColorCursor(CursorShapeMessage shape)
    {
        int width = shape.Width;
        int height = shape.Height;
        byte[] pixels = shape.PixelData;
        int pixelCount = width * height;
        int colorBytes = pixelCount * 4;
        int maskStride = ((width + 31) / 32) * 4;
        int maskBytes = maskStride * height;
        bool maskedColor = shape.Format == CursorFormat.MaskedColor;

        var colorBmi = new ViewerNativeMethods.BitmapInfo
        {
            Header = new ViewerNativeMethods.BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<ViewerNativeMethods.BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
                Compression = ViewerNativeMethods.BiRgb,
            },
        };
        IntPtr hColor = ViewerNativeMethods.CreateDIBSection(IntPtr.Zero, ref colorBmi, ViewerNativeMethods.DibRgbColors, out IntPtr colorBits, IntPtr.Zero, 0);
        if (hColor == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr hMask = IntPtr.Zero;
        try
        {
            if (colorBits == IntPtr.Zero)
                return IntPtr.Zero;

            var maskBmi = new ViewerNativeMethods.BitmapInfo
            {
                Header = new ViewerNativeMethods.BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<ViewerNativeMethods.BitmapInfoHeader>(),
                    Width = width,
                    Height = -height,
                    Planes = 1,
                    BitCount = 1,
                    Compression = ViewerNativeMethods.BiRgb,
                },
            };
            hMask = ViewerNativeMethods.CreateDIBSection(IntPtr.Zero, ref maskBmi, ViewerNativeMethods.DibRgbColors, out IntPtr maskBits, IntPtr.Zero, 0);
            if (hMask == IntPtr.Zero || maskBits == IntPtr.Zero)
                return IntPtr.Zero;

            Span<byte> dstColor = new Span<byte>((void*)colorBits, colorBytes);
            Span<byte> dstMask = new Span<byte>((void*)maskBits, maskBytes);
            dstMask.Clear();

            for (int i = 0; i < pixelCount; i++)
            {
                int o = i * 4;
                byte b = pixels[o];
                byte g = pixels[o + 1];
                byte r = pixels[o + 2];
                byte a = pixels[o + 3];
                // Color: straight alpha byte. MaskedColor: high byte is the DXGI mask (0xFF opaque / 0x00 transparent).
                byte alpha = a;
                dstColor[o] = b;
                dstColor[o + 1] = g;
                dstColor[o + 2] = r;
                dstColor[o + 3] = alpha;

                if (alpha == 0)
                {
                    // 1-bpp AND mask bit 1 = keep screen (transparent), 0 = draw the color pixel.
                    int y = i / width;
                    int x = i - y * width;
                    dstMask[y * maskStride + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }
            }

            var info = new ViewerNativeMethods.IconInfo
            {
                // ICONINFO.fIcon = FALSE means "this is a cursor", so the hotspot is honoured.
                IsIcon = false,
                HotspotX = ClampHotspot(shape.HotspotX, width),
                HotspotY = ClampHotspot(shape.HotspotY, height),
                MaskBitmap = hMask,
                ColorBitmap = hColor,
            };
            return ViewerNativeMethods.CreateIconIndirect(ref info);
        }
        finally
        {
            if (hMask != IntPtr.Zero)
                ViewerNativeMethods.DeleteObject(hMask);
            ViewerNativeMethods.DeleteObject(hColor);
        }
    }

    private static int ClampHotspot(short hotspot, int dimension)
        => Math.Clamp((int)hotspot, 0, Math.Max(0, dimension - 1));

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _currentHandle = IntPtr.Zero;
            _hasCursor = false;
            foreach (CacheEntry entry in _lru)
                DestroyEntry(entry);
            _lru.Clear();
            _map.Clear();
            for (int i = 0; i < _retiredHandles.Count; i++)
            {
                ViewerNativeMethods.DestroyIcon(_retiredHandles[i]);
                _destroyed++;
            }
            _retiredHandles.Clear();
        }
    }
}
