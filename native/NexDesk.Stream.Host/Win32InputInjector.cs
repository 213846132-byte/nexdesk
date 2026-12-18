using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using NexDesk.Stream.Core;
using Vortice;
using Vortice.DXGI;

namespace NexDesk.Stream.Host;

/// <summary>Win32 INPUT / MOUSEINPUT field layout (winuser.h).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct Win32MouseInput
{
    public int dx;
    public int dy;
    public uint mouseData;
    public uint dwFlags;
    public uint time;
    public IntPtr dwExtraInfo;
}

/// <summary>Win32 KEYBDINPUT field layout (winuser.h).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct Win32KeyboardInput
{
    public ushort wVk;
    public ushort wScan;
    public uint dwFlags;
    public uint time;
    public IntPtr dwExtraInfo;
}

/// <summary>Win32 INPUT union layout (mouse / keyboard share offset 0).</summary>
[StructLayout(LayoutKind.Explicit)]
public struct Win32InputUnion
{
    [FieldOffset(0)] public Win32MouseInput mi;
    [FieldOffset(0)] public Win32KeyboardInput ki;
}

/// <summary>Win32 INPUT structure passed to user32!SendInput.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct Win32Input
{
    public uint type;
    public Win32InputUnion u;
}

/// <summary>Win32 SendInput flag / structure type constants.</summary>
public static class Win32InputConstants
{
    public const uint InputMouse = 0;
    public const uint InputKeyboard = 1;

    public const uint MouseEventMove = 0x0001;
    public const uint MouseEventLeftDown = 0x0002;
    public const uint MouseEventLeftUp = 0x0004;
    public const uint MouseEventRightDown = 0x0008;
    public const uint MouseEventRightUp = 0x0010;
    public const uint MouseEventMiddleDown = 0x0020;
    public const uint MouseEventMiddleUp = 0x0040;
    public const uint MouseEventXDown = 0x0080;
    public const uint MouseEventXUp = 0x0100;
    public const uint MouseEventWheel = 0x0800;
    public const uint MouseEventHWheel = 0x1000;
    public const uint MouseEventVirtualDesk = 0x4000;
    public const uint MouseEventAbsolute = 0x8000;

    public const uint KeyEventExtendedKey = 0x0001;
    public const uint KeyEventKeyUp = 0x0002;
    public const uint KeyEventUnicode = 0x0004;
    public const uint KeyEventScanCode = 0x0008;
}

/// <summary>Physical pixel rectangle of a display or the virtual desktop.</summary>
public readonly struct InputPixelRect : IEquatable<InputPixelRect>
{
    public InputPixelRect(int left, int top, int width, int height)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    public int Left { get; }
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public bool IsValid => Width > 0 && Height > 0;

    public bool Equals(InputPixelRect other)
        => Left == other.Left && Top == other.Top && Width == other.Width && Height == other.Height;

    public override bool Equals(object? obj) => obj is InputPixelRect other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Left, Top, Width, Height);

    public static bool operator ==(InputPixelRect left, InputPixelRect right) => left.Equals(right);
    public static bool operator !=(InputPixelRect left, InputPixelRect right) => !left.Equals(right);

    public override string ToString() => $"({Left},{Top}) {Width}x{Height}";
}

/// <summary>
/// Virtual desktop bounds and physical rectangles of the attached displays in DXGI output order
/// (the same order used by <see cref="DxgiDesktopCapturer"/>'s DisplayIndex).
/// </summary>
public sealed class InputDesktopTopology
{
    private static readonly InputPixelRect[] NoDisplays = Array.Empty<InputPixelRect>();
    private readonly InputPixelRect[] _displays;

    public InputDesktopTopology(InputPixelRect virtualScreen, InputPixelRect[]? displays = null)
    {
        VirtualScreen = virtualScreen;
        _displays = displays ?? NoDisplays;
    }

    public InputPixelRect VirtualScreen { get; }
    public IReadOnlyList<InputPixelRect> Displays => _displays;
    public int DisplayCount => _displays.Length;

    /// <summary>Returns the display's physical rect or an empty rect when the index is unavailable.</summary>
    public InputPixelRect GetDisplay(int displayIndex)
        => (uint)displayIndex < (uint)_displays.Length ? _displays[displayIndex] : default;
}

/// <summary>Queries the live Windows virtual desktop and attached DXGI outputs.</summary>
public static class WindowsDesktopTopology
{
    public const int SmXVirtualScreen = 76;
    public const int SmYVirtualScreen = 77;
    public const int SmCxVirtualScreen = 78;
    public const int SmCyVirtualScreen = 79;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    public static InputDesktopTopology Query()
    {
        int left = GetSystemMetrics(SmXVirtualScreen);
        int top = GetSystemMetrics(SmYVirtualScreen);
        int width = GetSystemMetrics(SmCxVirtualScreen);
        int height = GetSystemMetrics(SmCyVirtualScreen);

        var displays = new List<InputPixelRect>();
        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (int i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1 adapter).Success; i++)
            {
                using (adapter)
                {
                    for (int j = 0; adapter.EnumOutputs(j, out IDXGIOutput output).Success; j++)
                    {
                        using (output)
                        {
                            OutputDescription description = output.Description;
                            if (!description.AttachedToDesktop)
                                continue;
                            RawRect rect = description.DesktopCoordinates;
                            int w = rect.Right - rect.Left;
                            int h = rect.Bottom - rect.Top;
                            if (w > 0 && h > 0)
                                displays.Add(new InputPixelRect(rect.Left, rect.Top, w, h));
                        }
                    }
                }
            }
        }
        catch
        {
            // DXGI enumeration is best effort; fall back to system metrics / monitor union below.
        }

        if (width <= 0 || height <= 0)
        {
            if (displays.Count > 0)
            {
                int minLeft = int.MaxValue, minTop = int.MaxValue, maxRight = int.MinValue, maxBottom = int.MinValue;
                for (int i = 0; i < displays.Count; i++)
                {
                    InputPixelRect d = displays[i];
                    minLeft = Math.Min(minLeft, d.Left);
                    minTop = Math.Min(minTop, d.Top);
                    maxRight = Math.Max(maxRight, d.Right);
                    maxBottom = Math.Max(maxBottom, d.Bottom);
                }
                left = minLeft;
                top = minTop;
                width = maxRight - minLeft;
                height = maxBottom - minTop;
            }
            else
            {
                left = 0;
                top = 0;
                width = 1;
                height = 1;
            }
        }

        return new InputDesktopTopology(new InputPixelRect(left, top, width, height), displays.ToArray());
    }
}

/// <summary>
/// Pure, allocation-free mapping from protocol <see cref="InputEvent"/> values to Win32
/// <see cref="Win32Input"/> structures. Kept separate from the SendInput call so unit tests can
/// verify every field without moving the real desktop mouse or pressing keys.
/// </summary>
public static class Win32InputBuilder
{
    public const int MaxInputsPerEvent = 2; // MouseWheel with both axes emits vertical + horizontal

    /// <summary>
    /// Converts a 0..65535 normalized coordinate on one physical display into the 0..65535
    /// coordinate space of the Windows virtual desktop (multi-monitor, including displays with
    /// negative desktop coordinates). When the display rect is unknown, the normalized value is
    /// passed through unchanged (already virtual-desktop normalized).
    /// </summary>
    public static (int AbsoluteX, int AbsoluteY) MapDisplayNormalizedToVirtualDesktop(
        ushort normX, ushort normY, InputPixelRect display, InputPixelRect virtualScreen)
    {
        if (!display.IsValid || !virtualScreen.IsValid)
            return (normX, normY);

        // First map the single-display normalized value onto the display's physical pixels,
        // then map that virtual-desktop pixel onto 0..65535 using the virtual desktop bounds.
        int pixelX = display.Left + RoundScale(normX, display.Width - 1, 65535);
        int pixelY = display.Top + RoundScale(normY, display.Height - 1, 65535);
        int absX = RoundScale(pixelX - virtualScreen.Left, 65535, virtualScreen.Width - 1);
        int absY = RoundScale(pixelY - virtualScreen.Top, 65535, virtualScreen.Height - 1);
        return (Math.Clamp(absX, 0, 65535), Math.Clamp(absY, 0, 65535));
    }

    /// <summary>Returns round(value * numerator / denominator) with halves rounded up.</summary>
    private static int RoundScale(long value, long numerator, long denominator)
    {
        if (numerator <= 0 || denominator <= 0)
            return 0;
        long scaled = value * numerator;
        if (scaled >= 0)
            return (int)((2 * scaled + denominator) / (2 * denominator));
        return -(int)((-2 * scaled + denominator) / (2 * denominator));
    }

    /// <summary>
    /// Builds the native Win32 input(s) for one protocol event. Returns the number of
    /// <see cref="Win32Input"/> entries written (0 for ReleaseAll / heartbeat, 1 for normal events,
    /// 2 for a MouseWheel carrying both DeltaY and DeltaX in the order vertical then horizontal).
    /// </summary>
    public static int BuildNativeInput(in InputEvent ev, InputDesktopTopology topology, Span<Win32Input> destination)
    {
        if (topology is null)
            throw new ArgumentNullException(nameof(topology));

        switch (ev.Type)
        {
            case InputEventType.Key:
                EnsureCapacity(destination, 1);
                destination[0] = CreateKeyInput(ev.ScanCode, ev.Extended, ev.Down);
                return 1;

            case InputEventType.MouseMoveAbs:
            {
                EnsureCapacity(destination, 1);
                InputPixelRect display = topology.GetDisplay(ev.DisplayIndex);
                (int absX, int absY) = MapDisplayNormalizedToVirtualDesktop(ev.NormX, ev.NormY, display, topology.VirtualScreen);
                destination[0] = CreateAbsoluteMove(absX, absY);
                return 1;
            }

            case InputEventType.MouseMoveRel:
                EnsureCapacity(destination, 1);
                destination[0] = CreateRelativeMove(ev.Dx, ev.Dy);
                return 1;

            case InputEventType.MouseButton:
                EnsureCapacity(destination, 1);
                destination[0] = CreateMouseButton((MouseButton)ev.Button, ev.Down);
                return 1;

            case InputEventType.MouseWheel:
            {
                int count = (ev.DeltaY != 0 ? 1 : 0) + (ev.DeltaX != 0 ? 1 : 0);
                EnsureCapacity(destination, count);
                int written = 0;
                if (ev.DeltaY != 0)
                    destination[written++] = CreateMouseWheel(ev.DeltaY, horizontal: false);
                if (ev.DeltaX != 0)
                    destination[written++] = CreateMouseWheel(ev.DeltaX, horizontal: true);
                return written;
            }

            case InputEventType.ReleaseAll:
            case InputEventType.InputHeartbeat:
                return 0;

            default:
                return 0;
        }
    }

    /// <summary>Builds a batch of non-ReleaseAll events in order into <paramref name="destination"/>.</summary>
    public static int BuildNativeInput(ReadOnlySpan<InputEvent> events, InputDesktopTopology topology, Span<Win32Input> destination)
    {
        if (topology is null)
            throw new ArgumentNullException(nameof(topology));
        int written = 0;
        for (int i = 0; i < events.Length; i++)
        {
            InputEvent ev = events[i];
            if (ev.Type == InputEventType.ReleaseAll || ev.Type == InputEventType.InputHeartbeat)
                continue;
            int count = BuildNativeInput(in ev, topology, destination.Slice(written));
            written += count;
        }
        return written;
    }

    /// <summary>
    /// Builds key-up and button-up inputs for every tracked held key/button. Keys are released in
    /// reverse tracking order, then mouse buttons Left..X2.
    /// </summary>
    public static int BuildReleaseAllInputs(ReadOnlySpan<ushort> heldKeys, byte heldMouseButtons, Span<Win32Input> destination)
    {
        int written = 0;
        for (int i = heldKeys.Length - 1; i >= 0; i--)
        {
            EnsureCapacity(destination, written + 1);
            ushort packed = heldKeys[i];
            destination[written++] = CreateKeyInput(InputKeyCode.GetScanCode(packed), InputKeyCode.IsExtended(packed), down: false);
        }
        for (int b = 0; b < 5; b++)
        {
            byte bit = (byte)(1 << b);
            if ((heldMouseButtons & bit) == 0)
                continue;
            EnsureCapacity(destination, written + 1);
            destination[written++] = CreateMouseButton((MouseButton)b, down: false);
        }
        return written;
    }

    public static Win32Input CreateKeyInput(ushort scanCode, bool extended, bool down)
    {
        uint flags = Win32InputConstants.KeyEventScanCode;
        if (extended)
            flags |= Win32InputConstants.KeyEventExtendedKey;
        if (!down)
            flags |= Win32InputConstants.KeyEventKeyUp;
        return new Win32Input
        {
            type = Win32InputConstants.InputKeyboard,
            u = new Win32InputUnion
            {
                ki = new Win32KeyboardInput
                {
                    wVk = 0,
                    wScan = scanCode,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    public static Win32Input CreateAbsoluteMove(int absoluteX, int absoluteY)
    {
        return new Win32Input
        {
            type = Win32InputConstants.InputMouse,
            u = new Win32InputUnion
            {
                mi = new Win32MouseInput
                {
                    dx = absoluteX,
                    dy = absoluteY,
                    mouseData = 0,
                    dwFlags = Win32InputConstants.MouseEventMove
                        | Win32InputConstants.MouseEventAbsolute
                        | Win32InputConstants.MouseEventVirtualDesk,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    public static Win32Input CreateRelativeMove(int dx, int dy)
    {
        return new Win32Input
        {
            type = Win32InputConstants.InputMouse,
            u = new Win32InputUnion
            {
                mi = new Win32MouseInput
                {
                    dx = dx,
                    dy = dy,
                    mouseData = 0,
                    dwFlags = Win32InputConstants.MouseEventMove,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    public static Win32Input CreateMouseButton(MouseButton button, bool down)
    {
        uint flags;
        uint data = 0;
        switch (button)
        {
            case MouseButton.Left:
                flags = down ? Win32InputConstants.MouseEventLeftDown : Win32InputConstants.MouseEventLeftUp;
                break;
            case MouseButton.Right:
                flags = down ? Win32InputConstants.MouseEventRightDown : Win32InputConstants.MouseEventRightUp;
                break;
            case MouseButton.Middle:
                flags = down ? Win32InputConstants.MouseEventMiddleDown : Win32InputConstants.MouseEventMiddleUp;
                break;
            case MouseButton.X1:
                flags = down ? Win32InputConstants.MouseEventXDown : Win32InputConstants.MouseEventXUp;
                data = 1;
                break;
            case MouseButton.X2:
                flags = down ? Win32InputConstants.MouseEventXDown : Win32InputConstants.MouseEventXUp;
                data = 2;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(button), $"Unknown mouse button {(byte)button}.");
        }

        return new Win32Input
        {
            type = Win32InputConstants.InputMouse,
            u = new Win32InputUnion
            {
                mi = new Win32MouseInput
                {
                    dx = 0,
                    dy = 0,
                    mouseData = data,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    public static Win32Input CreateMouseWheel(short delta, bool horizontal)
    {
        return new Win32Input
        {
            type = Win32InputConstants.InputMouse,
            u = new Win32InputUnion
            {
                mi = new Win32MouseInput
                {
                    dx = 0,
                    dy = 0,
                    mouseData = unchecked((uint)(int)delta),
                    dwFlags = horizontal ? Win32InputConstants.MouseEventHWheel : Win32InputConstants.MouseEventWheel,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    private static void EnsureCapacity(Span<Win32Input> destination, int required)
    {
        if (destination.Length < required)
            throw new ArgumentException($"Destination span has {destination.Length} entries but {required} were required.", nameof(destination));
    }
}

/// <summary>
/// Host-side native input sink. The UDP host feeds every accepted reconciled input batch into an
/// injector in order; a mock implementation is used in end-to-end tests.
/// </summary>
public interface IHostInputInjector : IDisposable
{
    /// <summary>
    /// Injects one ordered batch of events (assembled into as few native SendInput calls as
    /// possible). Returns false when the OS rejected part or all of the batch.
    /// </summary>
    bool Inject(ReadOnlySpan<InputEvent> events);

    /// <summary>Releases every key/mouse button currently tracked as held by this injector.</summary>
    void ReleaseAll();

    /// <summary>Number of keys and mouse buttons currently tracked as held.</summary>
    int HeldInputCount { get; }
}

/// <summary>Test seam for replacing user32!SendInput with a deterministic fake.</summary>
internal delegate uint Win32SendInputHandler(ReadOnlySpan<Win32Input> inputs, out int lastError);

/// <summary>
/// Direct in-process Win32 SendInput injector (no Node.js, no WinBridge pipe). Tracks held keys and
/// mouse buttons so ReleaseAll / Dispose / disconnect lease expiry can always release them, and
/// batches every input packet into a single SendInput call built on the stack.
/// </summary>
public sealed class Win32SendInputInjector : IHostInputInjector
{
    private const int MaxHeldKeys = 32;
    private static readonly InputDesktopTopology EmptyTopology =
        new InputDesktopTopology(default, Array.Empty<InputPixelRect>());

    private readonly object _gate = new object();
    private readonly Win32SendInputHandler _sendInput;
    private readonly Func<InputDesktopTopology> _topologyProvider;
    private readonly long _topologyRefreshTicks;
    private readonly ushort[] _heldKeys = new ushort[MaxHeldKeys];
    private int _heldKeyCount;
    private byte _heldMouseButtons;
    private InputDesktopTopology? _cachedTopology;
    private long _topologyQueriedTicks;
    private bool _disposed;

    private long _sendInputCalls;
    private long _inputsSent;
    private long _sendFailures;
    private long _partialSendFailures;
    private long _eventsInjected;
    private int _lastWin32Error;

    public Win32SendInputInjector(Func<InputDesktopTopology>? topologyProvider = null, double topologyRefreshMs = 500.0)
        : this(topologyProvider, topologyRefreshMs, null)
    {
    }

    internal Win32SendInputInjector(Win32SendInputHandler sendInputHandler)
        : this(null, 500.0, sendInputHandler ?? throw new ArgumentNullException(nameof(sendInputHandler)))
    {
    }

    private Win32SendInputInjector(
        Func<InputDesktopTopology>? topologyProvider,
        double topologyRefreshMs,
        Win32SendInputHandler? sendInputHandler)
    {
        if (double.IsNaN(topologyRefreshMs) || topologyRefreshMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(topologyRefreshMs));
        _topologyProvider = topologyProvider ?? WindowsDesktopTopology.Query;
        _topologyRefreshTicks = Math.Max(1L, (long)(Stopwatch.Frequency * topologyRefreshMs / 1000.0));
        _sendInput = sendInputHandler ?? DefaultSendInput;
    }

    public long SendInputCalls => Interlocked.Read(ref _sendInputCalls);
    public long InputsSent => Interlocked.Read(ref _inputsSent);
    public long SendFailures => Interlocked.Read(ref _sendFailures);
    public long PartialSendFailures => Interlocked.Read(ref _partialSendFailures);
    public long EventsInjected => Interlocked.Read(ref _eventsInjected);
    public int LastWin32Error => Volatile.Read(ref _lastWin32Error);

    public int HeldInputCount
    {
        get
        {
            lock (_gate)
            {
                int count = _heldKeyCount;
                for (int b = 0; b < 5; b++)
                {
                    if ((_heldMouseButtons & (1 << b)) != 0)
                        count++;
                }
                return count;
            }
        }
    }

    public bool Inject(ReadOnlySpan<InputEvent> events)
    {
        if (events.IsEmpty)
            return true;

        lock (_gate)
        {
            if (_disposed)
                return false;

            int capacity = events.Length * Win32InputBuilder.MaxInputsPerEvent + MaxHeldKeys + 5;
            Win32Input[]? rented = null;
            Span<Win32Input> buffer = capacity <= 128
                ? stackalloc Win32Input[128]
                : (rented = ArrayPool<Win32Input>.Shared.Rent(capacity));
            try
            {
                // Track state in a local copy and commit only after SendInput fully succeeds so a
                // rejected batch can never leave tracked keys out of sync with the OS.
                Span<ushort> nextKeys = stackalloc ushort[MaxHeldKeys];
                _heldKeys.AsSpan(0, _heldKeyCount).CopyTo(nextKeys);
                int nextKeyCount = _heldKeyCount;
                byte nextMouseButtons = _heldMouseButtons;
                Span<ushort> touchedKeys = stackalloc ushort[32];
                int touchedKeyCount = 0;
                byte touchedMouseButtons = 0;

                int written = 0;
                InputDesktopTopology? topology = null;
                for (int i = 0; i < events.Length; i++)
                {
                    InputEvent ev = events[i];
                    if (ev.Type == InputEventType.InputHeartbeat)
                        continue;
                    if (ev.Type == InputEventType.ReleaseAll)
                    {
                        written += Win32InputBuilder.BuildReleaseAllInputs(
                            nextKeys.Slice(0, nextKeyCount), nextMouseButtons, buffer.Slice(written));
                        nextKeyCount = 0;
                        nextMouseButtons = 0;
                        continue;
                    }
                    if (ev.Type == InputEventType.MouseMoveAbs)
                        topology = GetTopologyLocked();
                    int count = Win32InputBuilder.BuildNativeInput(in ev, topology ?? EmptyTopology, buffer.Slice(written));
                    if (ev.Type == InputEventType.Key)
                    {
                        if (ev.Down)
                            AddUniqueHeldKey(touchedKeys, ref touchedKeyCount, InputKeyCode.Pack(ev.ScanCode, ev.Extended));
                        UpdateHeldKey(nextKeys, ref nextKeyCount, ev.ScanCode, ev.Extended, ev.Down);
                    }
                    else if (ev.Type == InputEventType.MouseButton)
                    {
                        if (ev.Down && ev.Button < 5)
                            touchedMouseButtons |= (byte)(1 << ev.Button);
                        UpdateHeldMouse(ref nextMouseButtons, ev.Button, ev.Down);
                    }
                    written += count;
                }

                if (written == 0)
                {
                    CommitHeldLocked(nextKeys, nextKeyCount, nextMouseButtons);
                    _eventsInjected += events.Length;
                    return true;
                }

                uint sent = SendBatchLocked(buffer.Slice(0, written));
                if (sent == (uint)written)
                {
                    CommitHeldLocked(nextKeys, nextKeyCount, nextMouseButtons);
                    _eventsInjected += events.Length;
                    return true;
                }
                if (sent == 0)
                {
                    // Whole batch rejected (typically UIPI/UAC): keep the previous tracked held
                    // state untouched, matching what the OS actually has pressed.
                    return false;
                }

                // Partial native send (0 < sent < written): an unknown subset of this batch reached
                // the OS, including same-batch down+up pairs where down succeeded and up was rejected.
                // Release every key/button tracked before, remaining after, or pressed in this batch.
                Span<ushort> releaseKeys = stackalloc ushort[MaxHeldKeys + 32];
                int releaseKeyCount = 0;
                for (int i = 0; i < _heldKeyCount; i++)
                    AddUniqueHeldKey(releaseKeys, ref releaseKeyCount, _heldKeys[i]);
                for (int i = 0; i < nextKeyCount; i++)
                    AddUniqueHeldKey(releaseKeys, ref releaseKeyCount, nextKeys[i]);
                for (int i = 0; i < touchedKeyCount; i++)
                    AddUniqueHeldKey(releaseKeys, ref releaseKeyCount, touchedKeys[i]);
                byte releaseMouseButtons = (byte)(_heldMouseButtons | nextMouseButtons | touchedMouseButtons);
                Span<Win32Input> releaseInputs = stackalloc Win32Input[MaxHeldKeys + 32 + 5];
                int releaseWritten = Win32InputBuilder.BuildReleaseAllInputs(
                    releaseKeys.Slice(0, releaseKeyCount), releaseMouseButtons, releaseInputs);
                if (releaseWritten > 0)
                    SendBatchLocked(releaseInputs.Slice(0, releaseWritten));
                ClearHeldLocked();
                return false;
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<Win32Input>.Shared.Return(rented);
            }
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            ReleaseAllLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            ReleaseAllLocked();
            _disposed = true;
        }
    }

    private void ReleaseAllLocked()
    {
        if (_heldKeyCount == 0 && _heldMouseButtons == 0)
            return;
        Span<Win32Input> buffer = stackalloc Win32Input[MaxHeldKeys + 5];
        int written = Win32InputBuilder.BuildReleaseAllInputs(
            _heldKeys.AsSpan(0, _heldKeyCount), _heldMouseButtons, buffer);
        if (written > 0 && SendBatchLocked(buffer.Slice(0, written)) == (uint)written)
            ClearHeldLocked();
    }

    private static void AddUniqueHeldKey(Span<ushort> keys, ref int count, ushort packed)
    {
        for (int i = 0; i < count; i++)
        {
            if (keys[i] == packed)
                return;
        }
        if (count < keys.Length)
            keys[count++] = packed;
    }

    private void ClearHeldLocked()
    {
        _heldKeyCount = 0;
        _heldMouseButtons = 0;
        Array.Clear(_heldKeys, 0, _heldKeys.Length);
    }

    private void CommitHeldLocked(ReadOnlySpan<ushort> nextKeys, int nextKeyCount, byte nextMouseButtons)
    {
        _heldKeyCount = nextKeyCount;
        _heldMouseButtons = nextMouseButtons;
        Array.Clear(_heldKeys, 0, _heldKeys.Length);
        nextKeys.Slice(0, nextKeyCount).CopyTo(_heldKeys);
    }

    private static void UpdateHeldKey(Span<ushort> keys, ref int count, ushort scanCode, bool extended, bool down)
    {
        ushort packed = InputKeyCode.Pack(scanCode, extended);
        int index = -1;
        for (int i = 0; i < count; i++)
        {
            if (keys[i] == packed)
            {
                index = i;
                break;
            }
        }
        if (down)
        {
            if (index < 0 && count < keys.Length)
                keys[count++] = packed;
        }
        else if (index >= 0)
        {
            int last = --count;
            keys[index] = keys[last];
            keys[last] = 0;
        }
    }

    private static void UpdateHeldMouse(ref byte heldMouseButtons, byte button, bool down)
    {
        if (button >= 5)
            return;
        byte bit = (byte)(1 << button);
        if (down)
            heldMouseButtons |= bit;
        else
            heldMouseButtons &= (byte)~bit;
    }

    private InputDesktopTopology GetTopologyLocked()
    {
        long now = Stopwatch.GetTimestamp();
        if (_cachedTopology is null || now - _topologyQueriedTicks >= _topologyRefreshTicks)
        {
            _cachedTopology = _topologyProvider();
            _topologyQueriedTicks = now;
        }
        return _cachedTopology;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern unsafe uint SendInput(uint nInputs, Win32Input* pInputs, int cbSize);

    private static unsafe uint DefaultSendInput(ReadOnlySpan<Win32Input> inputs, out int lastError)
    {
        fixed (Win32Input* pInputs = inputs)
        {
            uint sent = SendInput((uint)inputs.Length, pInputs, Marshal.SizeOf<Win32Input>());
            lastError = sent == (uint)inputs.Length ? 0 : Marshal.GetLastWin32Error();
            return sent;
        }
    }

    /// <summary>
    /// Sends one native batch and returns the exact number of INPUT entries accepted by the OS.
    /// Any mismatch increments SendFailures; a partial send (0 &lt; sent &lt; written) additionally
    /// increments PartialSendFailures and records the Win32 error.
    /// </summary>
    private uint SendBatchLocked(ReadOnlySpan<Win32Input> inputs)
    {
        if (inputs.IsEmpty)
            return 0;
        uint sent = _sendInput(inputs, out int lastError);
        Interlocked.Increment(ref _sendInputCalls);
        Interlocked.Add(ref _inputsSent, sent);
        uint expected = (uint)inputs.Length;
        if (sent != expected)
        {
            Volatile.Write(ref _lastWin32Error, lastError);
            Interlocked.Increment(ref _sendFailures);
            if (sent > 0)
                Interlocked.Increment(ref _partialSendFailures);
        }
        return sent;
    }
}
