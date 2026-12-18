using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Viewer;

/// <summary>Raw mouse button / wheel flags carried in RAWMOUSE.usButtonFlags (winuser.h).</summary>
public static class RawMouseFlags
{
    public const ushort LeftDown = 0x0001;
    public const ushort LeftUp = 0x0002;
    public const ushort RightDown = 0x0004;
    public const ushort RightUp = 0x0008;
    public const ushort MiddleDown = 0x0010;
    public const ushort MiddleUp = 0x0020;
    public const ushort X1Down = 0x0040; // BUTTON_4
    public const ushort X1Up = 0x0080;
    public const ushort X2Down = 0x0100; // BUTTON_5
    public const ushort X2Up = 0x0200;
    public const ushort Wheel = 0x0400;
    public const ushort HWheel = 0x0800;

    public const ushort MoveAbsolute = 0x0001; // RAWMOUSE.usFlags: MOUSE_MOVE_ABSOLUTE
    public const ushort MoveVirtualDesktop = 0x0002;
}

/// <summary>Decoded RAWMOUSE payload (one WM_INPUT mouse report).</summary>
public readonly struct RawMouseFrame
{
    /// <summary>True when usFlags has MOUSE_MOVE_ABSOLUTE (absolute pointing devices / tablets).</summary>
    public bool IsAbsolute { get; init; }

    /// <summary>Raw X delta (relative) or absolute X value.</summary>
    public int LastX { get; init; }

    /// <summary>Raw Y delta (relative) or absolute Y value.</summary>
    public int LastY { get; init; }

    /// <summary>RAWMOUSE.usButtonFlags bit mask (<see cref="RawMouseFlags"/>).</summary>
    public ushort ButtonFlags { get; init; }

    /// <summary>Vertical wheel delta when <see cref="RawMouseFlags.Wheel"/> is set.</summary>
    public short WheelDelta { get; init; }

    /// <summary>Horizontal wheel delta when <see cref="RawMouseFlags.HWheel"/> is set.</summary>
    public short HorizontalWheelDelta { get; init; }

    public bool LeftDown => (ButtonFlags & RawMouseFlags.LeftDown) != 0;
    public bool LeftUp => (ButtonFlags & RawMouseFlags.LeftUp) != 0;
    public bool RightDown => (ButtonFlags & RawMouseFlags.RightDown) != 0;
    public bool RightUp => (ButtonFlags & RawMouseFlags.RightUp) != 0;
    public bool MiddleDown => (ButtonFlags & RawMouseFlags.MiddleDown) != 0;
    public bool MiddleUp => (ButtonFlags & RawMouseFlags.MiddleUp) != 0;
    public bool X1Down => (ButtonFlags & RawMouseFlags.X1Down) != 0;
    public bool X1Up => (ButtonFlags & RawMouseFlags.X1Up) != 0;
    public bool X2Down => (ButtonFlags & RawMouseFlags.X2Down) != 0;
    public bool X2Up => (ButtonFlags & RawMouseFlags.X2Up) != 0;
}

/// <summary>
/// Allocation-free decoder for one WM_INPUT <c>RAWINPUT</c> buffer carrying a mouse report.
/// Layout (little-endian, platform pointer size aware):
/// <code>
/// RAWINPUTHEADER: dwType(4=0 mouse) dwSize(4) hDevice(ptr) wParam(ptr)
/// RAWMOUSE:       usFlags(2) pad(2) usButtonFlags(2) usButtonData(2) ulRawButtons(4)
///                 lLastX(4) lLastY(4) ulExtraInformation(4)
/// </code>
/// </summary>
public static class RawMouseDecoder
{
    private const int RawMouseDataSize = 24;
    private static readonly int HeaderSize = Marshal.SizeOf<ViewerNativeMethods.RawInputHeader>();

    public static bool TryDecode(ReadOnlySpan<byte> rawInput, out RawMouseFrame frame)
    {
        frame = default;
        int required = HeaderSize + RawMouseDataSize;
        if (rawInput.Length < required)
            return false;

        uint type = BinaryPrimitives.ReadUInt32LittleEndian(rawInput.Slice(0, 4));
        if (type != ViewerNativeMethods.RIM_TYPEMOUSE)
            return false;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(rawInput.Slice(4, 4));
        if (size < (uint)required)
            return false;

        int o = HeaderSize;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(rawInput.Slice(o, 2));
        ushort buttonFlags = BinaryPrimitives.ReadUInt16LittleEndian(rawInput.Slice(o + 4, 2));
        short buttonData = BinaryPrimitives.ReadInt16LittleEndian(rawInput.Slice(o + 6, 2));
        int lastX = BinaryPrimitives.ReadInt32LittleEndian(rawInput.Slice(o + 12, 4));
        int lastY = BinaryPrimitives.ReadInt32LittleEndian(rawInput.Slice(o + 16, 4));

        short wheel = (buttonFlags & RawMouseFlags.Wheel) != 0 ? buttonData : (short)0;
        short horizontalWheel = (buttonFlags & RawMouseFlags.HWheel) != 0 ? buttonData : (short)0;

        frame = new RawMouseFrame
        {
            IsAbsolute = (flags & RawMouseFlags.MoveAbsolute) != 0,
            LastX = lastX,
            LastY = lastY,
            ButtonFlags = buttonFlags,
            WheelDelta = wheel,
            HorizontalWheelDelta = horizontalWheel,
        };
        return true;
    }
}

/// <summary>
/// WM_INPUT raw mouse controller for the native viewer.
/// <list type="bullet">
/// <item>Registers <c>HID_USAGE_GENERIC_MOUSE</c> (usage page 0x01, usage 0x02) on the viewer
/// window handle via <c>RegisterRawInputDevices</c>; WM_INPUT is consumed through the window's
/// <see cref="NativeViewerWindow.NativeMessageInterceptor"/> path.</item>
/// <item><b>Desktop precise mode</b> (default): converts the local pointer position in client
/// coordinates through the aspect-fit <see cref="ContentRect"/> into a 0..65535 normalized
/// position (letterbox bars and out-of-bounds coordinates clamp to the content edge) and sends
/// <see cref="InputEventType.MouseMoveAbs"/>; Left/Right/Middle/X1/X2 and both wheel axes are
/// forwarded too.</item>
/// <item><b>Game locked mode</b> (<see cref="SmartMouseLockArbiter.IsLocked"/>): clips the system
/// pointer to a small rectangle at the center of the video content with <c>ClipCursor</c>, hides
/// the local cursor, and forwards the native raw <c>lLastX / lLastY</c> deltas (no OS pointer
/// acceleration, 1000 Hz friendly) as <see cref="InputEventType.MouseMoveRel"/>.</item>
/// <item>All lock release paths (focus loss, minimize, move, destroy, takeover off) call
/// <c>ClipCursor(IntPtr.Zero)</c> so the local pointer can never be trapped.</item>
/// </list>
/// </summary>
public sealed class RawMouseInputController : IDisposable
{
    private const int RawBufferBytes = 64; // RAWINPUT mouse is 48 bytes on x64, 40 on x86.

    private readonly ViewerInputSender _sender;
    private readonly SmartMouseLockArbiter _arbiter;
    private readonly object _gate = new();

    private IntPtr _hwnd;
    private Func<ContentRect>? _contentRectProvider;
    private bool _rawInputRegistered;
    private bool _disposed;
    private volatile bool _takeoverActive;
    private volatile bool _systemLockApplied;
    private ushort _lastAbsX;
    private ushort _lastAbsY;
    private bool _hasLastAbs;
    private bool _lastFrameLocked;
    private int _lastRegisterError;
    private int _lastClipError;

    private long _framesHandled;
    private long _forwardedFrames;
    private long _lockAcquireCount;
    private long _lockReleaseCount;

    public RawMouseInputController(ViewerInputSender sender, SmartMouseLockArbiter? arbiter = null)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _arbiter = arbiter ?? new SmartMouseLockArbiter();
    }

    public SmartMouseLockArbiter LockArbiter => _arbiter;
    public bool TakeoverActive => _takeoverActive;
    public bool IsSystemLockApplied => _systemLockApplied;
    public bool IsRawInputRegistered => _rawInputRegistered;
    public int LastRegisterError => Volatile.Read(ref _lastRegisterError);
    public int LastClipError => Volatile.Read(ref _lastClipError);
    public IntPtr WindowHandle => _hwnd;

    public long FramesHandled => Interlocked.Read(ref _framesHandled);
    public long ForwardedFrames => Interlocked.Read(ref _forwardedFrames);
    public long LockAcquireCount => Interlocked.Read(ref _lockAcquireCount);
    public long LockReleaseCount => Interlocked.Read(ref _lockReleaseCount);

    /// <summary>Raised when the ClipCursor lock state changes (true = locked, false = released).</summary>
    public event Action<bool>? MouseLockChanged;

    // ---------------------------------------------------------------------
    // Registration / geometry
    // ---------------------------------------------------------------------

    public bool Attach(IntPtr windowHandle, Func<ContentRect> contentRectProvider)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(RawMouseInputController));
        _contentRectProvider = contentRectProvider ?? throw new ArgumentNullException(nameof(contentRectProvider));
        return Register(windowHandle);
    }

    public bool Register(IntPtr windowHandle)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(RawMouseInputController));
        if (windowHandle == IntPtr.Zero)
            throw new ArgumentException("Window handle must not be zero.", nameof(windowHandle));
        if (_rawInputRegistered && _hwnd == windowHandle)
            return true;

        var devices = new[]
        {
            new ViewerNativeMethods.RawInputDevice
            {
                UsagePage = ViewerNativeMethods.HidUsagePageGeneric,
                Usage = ViewerNativeMethods.HidUsageGenericMouse,
                Flags = 0,
                Target = windowHandle,
            },
        };
        bool ok = ViewerNativeMethods.RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<ViewerNativeMethods.RawInputDevice>());
        if (ok)
        {
            _hwnd = windowHandle;
            _rawInputRegistered = true;
            Volatile.Write(ref _lastRegisterError, 0);
            return true;
        }
        // Registration failed: never keep a stale window handle around for ClipCursor/geometry math.
        _rawInputRegistered = false;
        _hwnd = IntPtr.Zero;
        Volatile.Write(ref _lastRegisterError, Marshal.GetLastWin32Error());
        if (_systemLockApplied)
            ApplyLockState();
        return false;
    }

    public void Unregister()
    {
        if (!_rawInputRegistered)
            return;
        try
        {
            var devices = new[]
            {
                new ViewerNativeMethods.RawInputDevice
                {
                    UsagePage = ViewerNativeMethods.HidUsagePageGeneric,
                    Usage = ViewerNativeMethods.HidUsageGenericMouse,
                    Flags = ViewerNativeMethods.RIDEV_REMOVE,
                    Target = IntPtr.Zero,
                },
            };
            ViewerNativeMethods.RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<ViewerNativeMethods.RawInputDevice>());
        }
        catch
        {
            // Best-effort unregister during teardown.
        }
        _rawInputRegistered = false;
        _hwnd = IntPtr.Zero;
        _hasLastAbs = false;
        if (_systemLockApplied)
            ApplyLockState();
    }

    // ---------------------------------------------------------------------
    // Takeover / lock state
    // ---------------------------------------------------------------------

    /// <summary>Enables or disables forwarding of raw mouse input and mouse-lock enforcement.</summary>
    public void SetTakeoverActive(bool active)
    {
        if (_takeoverActive == active)
            return;
        _takeoverActive = active;
        if (!active)
            _hasLastAbs = false;
        ApplyLockState();
    }

    /// <summary>Releases any system cursor clip immediately (safe to call from any teardown path).</summary>
    public void ReleaseSystemLock()
    {
        bool was = _systemLockApplied;
        _systemLockApplied = false;
        _hasLastAbs = false;
        try
        {
            ViewerNativeMethods.ClipCursorReset(IntPtr.Zero);
        }
        catch
        {
            // Never let a failed cursor release throw out of window teardown.
        }
        if (was)
        {
            _lockReleaseCount++;
            MouseLockChanged?.Invoke(false);
        }
    }

    /// <summary>
    /// Applies or releases the system ClipCursor lock so it matches the arbiter / takeover state.
    /// Must be called on the UI thread whenever the lock state or window geometry changes.
    /// </summary>
    public void ApplyLockState()
    {
        if (_disposed || !_rawInputRegistered || _hwnd == IntPtr.Zero)
        {
            // No registered raw-input window handle: locking the cursor is forbidden; also make
            // sure any previously applied clip is released.
            ReleaseSystemLock();
            return;
        }
        bool wantLocked = _takeoverActive && _arbiter.IsLocked;
        if (wantLocked == _systemLockApplied)
            return;

        if (!wantLocked)
        {
            ReleaseSystemLock();
            return;
        }

        if (!TryComputeLockRect(out ViewerNativeMethods.Rect rect, out ViewerNativeMethods.Point center))
        {
            ReleaseSystemLock();
            return;
        }

        // Lock state is switching: reset absolute-move dedup so the first unlocked desktop frame
        // after the lock is never swallowed as a duplicate of a pre-lock coordinate.
        _hasLastAbs = false;

        // Park the pointer at the center of the video before confining it.
        ViewerNativeMethods.SetCursorPos(center.X, center.Y);
        bool locked = ViewerNativeMethods.ClipCursor(ref rect);
        if (!locked)
        {
            Volatile.Write(ref _lastClipError, Marshal.GetLastWin32Error());
            _systemLockApplied = false;
            return;
        }
        _systemLockApplied = true;
        _lockAcquireCount++;
        MouseLockChanged?.Invoke(true);
    }

    /// <summary>
    /// Window moved or resized: always drop the old clip rect first, then re-apply at the new
    /// content center if the lock is still requested. Guarantees ClipCursor(IntPtr.Zero) on move.
    /// </summary>
    public void OnWindowGeometryChanged()
    {
        if (_disposed)
            return;
        bool was = _systemLockApplied;
        _systemLockApplied = false;
        ViewerNativeMethods.ClipCursorReset(IntPtr.Zero);
        if (was)
            MouseLockChanged?.Invoke(false);
        if (_takeoverActive && _arbiter.IsLocked)
            ApplyLockState();
    }

    private bool TryComputeLockRect(out ViewerNativeMethods.Rect rect, out ViewerNativeMethods.Point center)
    {
        rect = default;
        center = default;
        if (_hwnd == IntPtr.Zero || _contentRectProvider is null)
            return false;
        ContentRect content = _contentRectProvider();
        if (content.IsEmpty)
            return false;

        var centerClient = new ViewerNativeMethods.Point
        {
            X = content.X + content.Width / 2,
            Y = content.Y + content.Height / 2,
        };
        if (!ViewerNativeMethods.ClientToScreen(_hwnd, ref centerClient))
            return false;
        center = centerClient;
        int half = Math.Clamp(Math.Min(content.Width, content.Height) / 20, 8, 64);
        rect = new ViewerNativeMethods.Rect
        {
            Left = center.X - half,
            Top = center.Y - half,
            Right = center.X + half,
            Bottom = center.Y + half,
        };
        return true;
    }

    // ---------------------------------------------------------------------
    // WM_INPUT consumption
    // ---------------------------------------------------------------------

    /// <summary>
    /// Consumes one window message. Returns true when the message was a WM_INPUT mouse report in
    /// takeover mode and must not be passed to DefWindowProc.
    /// </summary>
    public unsafe bool HandleMessage(Message message)
    {
        if (_disposed || !_takeoverActive)
            return false;
        if (message.Msg != ViewerNativeMethods.WM_INPUT)
            return false;

        try
        {
            byte* buffer = stackalloc byte[RawBufferBytes];
            uint size = RawBufferBytes;
            uint headerSize = (uint)Marshal.SizeOf<ViewerNativeMethods.RawInputHeader>();
            uint result = ViewerNativeMethods.GetRawInputDataPtr(message.LParam, ViewerNativeMethods.RID_INPUT, buffer, ref size, headerSize);
            if (result == uint.MaxValue || result == 0 || result > RawBufferBytes)
                return true; // malformed or non-mouse raw report: swallow.

            var span = new ReadOnlySpan<byte>(buffer, (int)result);
            if (!RawMouseDecoder.TryDecode(span, out RawMouseFrame frame))
                return true;

            Interlocked.Increment(ref _framesHandled);
            bool locked = _takeoverActive && _arbiter.IsLocked;
            int clientX = 0;
            int clientY = 0;
            if (!locked && _hwnd != IntPtr.Zero)
            {
                if (!ViewerNativeMethods.GetCursorPos(out ViewerNativeMethods.Point screen))
                    return true;
                ViewerNativeMethods.ScreenToClient(_hwnd, ref screen);
                clientX = screen.X;
                clientY = screen.Y;
            }
            ContentRect content = _contentRectProvider?.Invoke() ?? ContentRect.Empty;
            if (ProcessFrame(in frame, locked, clientX, clientY, content))
                Interlocked.Increment(ref _forwardedFrames);
        }
        catch
        {
            // Never let a raw-input parsing error escape into the window procedure.
        }
        return true;
    }

    /// <summary>
    /// Pure event translation: turns one decoded RAWMOUSE report into immediate viewer input
    /// packets. Exposed for deterministic unit tests (no window or OS mouse required).
    /// </summary>
    public bool ProcessFrame(in RawMouseFrame frame, bool locked, int clientX, int clientY, ContentRect content)
    {
        if (_disposed)
            return false;
        bool sentAny = false;
        if (locked != _lastFrameLocked)
        {
            _lastFrameLocked = locked;
            _hasLastAbs = false;
        }
        ushort flags = frame.ButtonFlags;

        if (frame.LeftDown) sentAny |= _sender.SendMouseButton(MouseButton.Left, true);
        if (frame.LeftUp) sentAny |= _sender.SendMouseButton(MouseButton.Left, false);
        if (frame.RightDown) sentAny |= _sender.SendMouseButton(MouseButton.Right, true);
        if (frame.RightUp) sentAny |= _sender.SendMouseButton(MouseButton.Right, false);
        if (frame.MiddleDown) sentAny |= _sender.SendMouseButton(MouseButton.Middle, true);
        if (frame.MiddleUp) sentAny |= _sender.SendMouseButton(MouseButton.Middle, false);
        if (frame.X1Down) sentAny |= _sender.SendMouseButton(MouseButton.X1, true);
        if (frame.X1Up) sentAny |= _sender.SendMouseButton(MouseButton.X1, false);
        if (frame.X2Down) sentAny |= _sender.SendMouseButton(MouseButton.X2, true);
        if (frame.X2Up) sentAny |= _sender.SendMouseButton(MouseButton.X2, false);

        if (frame.WheelDelta != 0 || frame.HorizontalWheelDelta != 0)
            sentAny |= _sender.SendMouseWheel(frame.HorizontalWheelDelta, frame.WheelDelta);

        if (locked)
        {
            // Game locked mode: raw hardware deltas (no OS pointer ballistics), supports 1000 Hz mice.
            if (frame.LastX != 0 || frame.LastY != 0)
            {
                sentAny |= _sender.SendMouseMoveRel(ClampToShort(frame.LastX), ClampToShort(frame.LastY));
            }
        }
        else if (TryNormalizeClientPoint(clientX, clientY, content, out ushort nx, out ushort ny))
        {
            if (!_hasLastAbs || nx != _lastAbsX || ny != _lastAbsY)
            {
                _lastAbsX = nx;
                _lastAbsY = ny;
                _hasLastAbs = true;
                sentAny |= _sender.SendMouseMoveAbs(nx, ny, 0);
            }
        }
        return sentAny;
    }

    private static short ClampToShort(int value)
        => (short)Math.Clamp(value, short.MinValue, short.MaxValue);

    /// <summary>
    /// Maps a window client-area point through the aspect-fit <see cref="ContentRect"/> into the
    /// 0..65535 normalized coordinate space expected by <see cref="InputEvent.MouseMoveAbs"/>.
    /// Points in the letterbox / pillarbox bars (or entirely outside the window) clamp to the
    /// nearest content edge. Returns false only when the content rectangle is empty.
    /// </summary>
    public static bool TryNormalizeClientPoint(int clientX, int clientY, ContentRect content, out ushort normX, out ushort normY)
    {
        normX = 0;
        normY = 0;
        if (content.IsEmpty)
            return false;

        int relX = Math.Clamp(clientX - content.X, 0, content.Width - 1);
        int relY = Math.Clamp(clientY - content.Y, 0, content.Height - 1);
        normX = content.Width <= 1 ? (ushort)0 : (ushort)ScaleTo65535(relX, content.Width - 1);
        normY = content.Height <= 1 ? (ushort)0 : (ushort)ScaleTo65535(relY, content.Height - 1);
        return true;
    }

    /// <summary>Round(value * 65535 / maxValue) with halves rounded up (matches the host inverse).</summary>
    private static int ScaleTo65535(int value, int maxValue)
    {
        if (maxValue <= 0)
            return 0;
        long numerator = (long)value * 65535L;
        long result = (2L * numerator + maxValue) / (2L * maxValue);
        return (int)Math.Clamp(result, 0L, 65535L);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        ReleaseSystemLock();
        Unregister();
        _disposed = true;
        _contentRectProvider = null;
        _hwnd = IntPtr.Zero;
        MouseLockChanged = null;
    }
}
