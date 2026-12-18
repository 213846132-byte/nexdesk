using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using NexDesk.Stream.Viewer;
using Xunit;
using Xunit.Abstractions;

namespace NexDesk.Stream.Tests;

public sealed class RawMouseAndCursorTests
{
    private readonly ITestOutputHelper _output;

    public RawMouseAndCursorTests(ITestOutputHelper output) => _output = output;

    // =====================================================================
    // ContentRect normalized mapping (letterbox / pillarbox / clamping)
    // =====================================================================

    [Fact]
    public void NormalizeClientPoint_LetterboxBarsAndOutOfBounds_ClampToContentEdges()
    {
        // 16:9 video inside 1280x1024 output -> (0, 152, 1280, 720): black bars top & bottom.
        ContentRect letterbox = ContentRect.Calculate(1920, 1080, 1280, 1024);
        Assert.Equal(new ContentRect(0, 152, 1280, 720), letterbox);

        Assert.True(RawMouseInputController.TryNormalizeClientPoint(0, 152, letterbox, out ushort tlX, out ushort tlY));
        Assert.Equal((ushort)0, tlX);
        Assert.Equal((ushort)0, tlY);

        Assert.True(RawMouseInputController.TryNormalizeClientPoint(1279, 871, letterbox, out ushort brX, out ushort brY));
        Assert.Equal((ushort)65535, brX);
        Assert.Equal((ushort)65535, brY);

        // Center of the content rectangle maps to the normalized center.
        int expectedCenterX = (int)Math.Round(639.0 * 65535.0 / 1279.0, MidpointRounding.AwayFromZero);
        int expectedCenterY = (int)Math.Round(359.0 * 65535.0 / 719.0, MidpointRounding.AwayFromZero);
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(639, 152 + 359, letterbox, out ushort cx, out ushort cy));
        Assert.Equal((ushort)expectedCenterX, cx);
        Assert.Equal((ushort)expectedCenterY, cy);

        // Top black bar (y < 152) clamps to the top edge of the video (normY = 0), x unchanged.
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(640, 10, letterbox, out ushort barX, out ushort barY));
        int expectedX = (int)Math.Round(640.0 * 65535.0 / 1279.0, MidpointRounding.AwayFromZero);
        Assert.Equal((ushort)expectedX, barX);
        Assert.Equal((ushort)0, barY);

        // Bottom black bar (y > 871) clamps to the bottom edge (normY = 65535).
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(100, 1000, letterbox, out ushort bottomX, out ushort bottomY));
        int expectedBottomX = (int)Math.Round(100.0 * 65535.0 / 1279.0, MidpointRounding.AwayFromZero);
        Assert.Equal((ushort)expectedBottomX, bottomX);
        Assert.Equal((ushort)65535, bottomY);

        // Completely outside the window clamps to the nearest corner.
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(-500, -500, letterbox, out ushort offX, out ushort offY));
        Assert.Equal((ushort)0, offX);
        Assert.Equal((ushort)0, offY);
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(99999, 99999, letterbox, out ushort farX, out ushort farY));
        Assert.Equal((ushort)65535, farX);
        Assert.Equal((ushort)65535, farY);
    }

    [Fact]
    public void NormalizeClientPoint_PillarboxBars_ClampToLeftAndRightEdges()
    {
        // 4:3 video inside 1920x1080 output -> (240, 0, 1440, 1080): black bars left & right.
        ContentRect pillarbox = ContentRect.Calculate(1024, 768, 1920, 1080);
        Assert.Equal(new ContentRect(240, 0, 1440, 1080), pillarbox);

        // Left bar (x < 240) clamps to normX = 0, y is preserved.
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(50, 540, pillarbox, out ushort leftX, out ushort leftY));
        Assert.Equal((ushort)0, leftX);
        int expectedY = (int)Math.Round(540.0 * 65535.0 / 1079.0, MidpointRounding.AwayFromZero);
        Assert.Equal((ushort)expectedY, leftY);

        // Right bar (x > 1679) clamps to normX = 65535.
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(1900, 0, pillarbox, out ushort rightX, out ushort rightY));
        Assert.Equal((ushort)65535, rightX);
        Assert.Equal((ushort)0, rightY);

        // Content top-left & bottom-right.
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(240, 0, pillarbox, out ushort c0x, out ushort c0y));
        Assert.Equal((ushort)0, c0x);
        Assert.Equal((ushort)0, c0y);
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(1679, 1079, pillarbox, out ushort c1x, out ushort c1y));
        Assert.Equal((ushort)65535, c1x);
        Assert.Equal((ushort)65535, c1y);
    }

    [Fact]
    public void NormalizeClientPoint_EmptyAndDegenerateContentRect_BehaveSafely()
    {
        Assert.False(RawMouseInputController.TryNormalizeClientPoint(10, 10, ContentRect.Empty, out ushort x, out ushort y));
        Assert.Equal((ushort)0, x);
        Assert.Equal((ushort)0, y);

        // 1-pixel content rectangle must not divide by zero.
        var single = new ContentRect(5, 5, 1, 1);
        Assert.True(RawMouseInputController.TryNormalizeClientPoint(5, 5, single, out ushort sx, out ushort sy));
        Assert.Equal((ushort)0, sx);
        Assert.Equal((ushort)0, sy);
    }

    [Fact]
    public void NormalizeClientPoint_RoundTripsThroughHostVirtualDesktopMapping()
    {
        const int width = 1920;
        const int height = 1080;
        var content = new ContentRect(0, 0, width, height);
        var topology = new InputDesktopTopology(new InputPixelRect(0, 0, width, height), new[] { new InputPixelRect(0, 0, width, height) });

        foreach ((int px, int py) in new[] { (0, 0), (1, 1), (960, 540), (1234, 567), (width - 2, height - 2), (width - 1, height - 1) })
        {
            Assert.True(RawMouseInputController.TryNormalizeClientPoint(px, py, content, out ushort nx, out ushort ny));
            InputEvent ev = InputEvent.MouseMoveAbs(nx, ny, 0);
            (int absX, int absY) = Win32InputBuilder.MapDisplayNormalizedToVirtualDesktop(nx, ny, topology.Displays[0], topology.VirtualScreen);
            Assert.Equal((nx, ny), (absX, absY));
            // The host maps the normalized coordinate back onto the exact same physical pixel.
            Span<Win32Input> inputs = stackalloc Win32Input[1];
            int written = Win32InputBuilder.BuildNativeInput(in ev, topology, inputs);
            Assert.Equal(1, written);
            Assert.Equal(px, RoundTripPixel(inputs[0].u.mi.dx, width));
            Assert.Equal(py, RoundTripPixel(inputs[0].u.mi.dy, height));
        }

        static int RoundTripPixel(int abs16, int dimension)
        {
            // Host: abs16 = round(pixel * 65535 / (dimension - 1)).
            // Viewer: pixel = round(abs16 * (dimension - 1) / 65535).
            long numerator = (long)abs16 * (dimension - 1);
            return (int)((2 * numerator + 65535) / (2 * 65535));
        }
    }

    // =====================================================================
    // RAWMOUSE parsing (5 buttons, X1/X2, dual-axis wheel, relative deltas)
    // =====================================================================

    private static byte[] BuildRawInputMouse(ushort flags, ushort buttonFlags, short buttonData, int lastX, int lastY, uint type = 0, uint? sizeOverride = null)
    {
        int headerSize = Marshal.SizeOf<ViewerNativeMethods.RawInputHeader>();
        var buffer = new byte[headerSize + 24];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), sizeOverride ?? (uint)(headerSize + 24));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(headerSize, 2), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(headerSize + 4, 2), buttonFlags);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(headerSize + 6, 2), buttonData);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(headerSize + 8, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(headerSize + 12, 4), lastX);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(headerSize + 16, 4), lastY);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(headerSize + 20, 4), 0);
        return buffer;
    }

    [Fact]
    public void RawMouseDecoder_FiveButtons_AndX1X2_MapToFlags()
    {
        // Left, Right, Middle, X1 (Button 4), X2 (Button 5) down flags.
        (ushort flag, string name)[] downFlags =
        {
            (RawMouseFlags.LeftDown, "LeftDown"),
            (RawMouseFlags.RightDown, "RightDown"),
            (RawMouseFlags.MiddleDown, "MiddleDown"),
            (RawMouseFlags.X1Down, "X1Down"),
            (RawMouseFlags.X2Down, "X2Down"),
        };
        foreach ((ushort flag, string name) in downFlags)
        {
            byte[] raw = BuildRawInputMouse(0, flag, 0, 0, 0);
            Assert.True(RawMouseDecoder.TryDecode(raw, out RawMouseFrame frame), name);
            Assert.Equal(flag, frame.ButtonFlags);
            Assert.False(frame.IsAbsolute);
            bool actualDown = name switch
            {
                "LeftDown" => frame.LeftDown,
                "RightDown" => frame.RightDown,
                "MiddleDown" => frame.MiddleDown,
                "X1Down" => frame.X1Down,
                _ => frame.X2Down,
            };
            Assert.True(actualDown, name);
        }

        (ushort flag, string name)[] upFlags =
        {
            (RawMouseFlags.LeftUp, "LeftUp"),
            (RawMouseFlags.RightUp, "RightUp"),
            (RawMouseFlags.MiddleUp, "MiddleUp"),
            (RawMouseFlags.X1Up, "X1Up"),
            (RawMouseFlags.X2Up, "X2Up"),
        };
        foreach ((ushort flag, string name) in upFlags)
        {
            byte[] raw = BuildRawInputMouse(0, flag, 0, 0, 0);
            Assert.True(RawMouseDecoder.TryDecode(raw, out RawMouseFrame frame), name);
            Assert.True(name switch
            {
                "LeftUp" => frame.LeftUp,
                "RightUp" => frame.RightUp,
                "MiddleUp" => frame.MiddleUp,
                "X1Up" => frame.X1Up,
                _ => frame.X2Up,
            }, name);
        }
    }

    [Fact]
    public void RawMouseDecoder_DualAxisWheel_MapsVerticalAndHorizontalDeltas()
    {
        // Vertical wheel: RI_MOUSE_WHEEL + 120 (one notch up).
        byte[] vertical = BuildRawInputMouse(0, RawMouseFlags.Wheel, 120, 0, 0);
        Assert.True(RawMouseDecoder.TryDecode(vertical, out RawMouseFrame vFrame));
        Assert.Equal((short)120, vFrame.WheelDelta);
        Assert.Equal((short)0, vFrame.HorizontalWheelDelta);

        // Horizontal wheel: RI_MOUSE_HWHEEL + -240 (two notches left).
        byte[] horizontal = BuildRawInputMouse(0, RawMouseFlags.HWheel, -240, 0, 0);
        Assert.True(RawMouseDecoder.TryDecode(horizontal, out RawMouseFrame hFrame));
        Assert.Equal((short)0, hFrame.WheelDelta);
        Assert.Equal((short)-240, hFrame.HorizontalWheelDelta);

        // Wheel data without the wheel flag must not leak into deltas.
        byte[] noWheelFlag = BuildRawInputMouse(0, RawMouseFlags.LeftDown, 120, 0, 0);
        Assert.True(RawMouseDecoder.TryDecode(noWheelFlag, out RawMouseFrame nFrame));
        Assert.Equal((short)0, nFrame.WheelDelta);
        Assert.Equal((short)0, nFrame.HorizontalWheelDelta);
    }

    [Fact]
    public void RawMouseDecoder_RelativeDeltas_AndAbsoluteFlag_AreDecoded()
    {
        byte[] raw = BuildRawInputMouse(0, 0, 0, -15, 27);
        Assert.True(RawMouseDecoder.TryDecode(raw, out RawMouseFrame frame));
        Assert.Equal(-15, frame.LastX);
        Assert.Equal(27, frame.LastY);
        Assert.False(frame.IsAbsolute);

        byte[] absolute = BuildRawInputMouse(RawMouseFlags.MoveAbsolute, RawMouseFlags.LeftDown, 0, 40000, 20000);
        Assert.True(RawMouseDecoder.TryDecode(absolute, out RawMouseFrame absFrame));
        Assert.True(absFrame.IsAbsolute);
        Assert.Equal(40000, absFrame.LastX);
        Assert.Equal(20000, absFrame.LastY);
        Assert.True(absFrame.LeftDown);
    }

    [Fact]
    public void RawMouseDecoder_RejectsMalformedOrNonMouseReports()
    {
        Assert.False(RawMouseDecoder.TryDecode(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(RawMouseDecoder.TryDecode(new byte[10], out _));

        // Non-mouse type (keyboard = 1) is rejected.
        byte[] keyboard = BuildRawInputMouse(0, 0, 0, 0, 0, type: 1);
        Assert.False(RawMouseDecoder.TryDecode(keyboard, out _));

        // Undersized dwSize is rejected.
        byte[] badSize = BuildRawInputMouse(0, 0, 0, 0, 0, sizeOverride: 8);
        Assert.False(RawMouseDecoder.TryDecode(badSize, out _));
    }

    // =====================================================================
    // RawMouseInputController frame translation -> ViewerInputSender
    // =====================================================================

    private sealed class PacketCollector
    {
        private readonly object _gate = new();
        private readonly List<InputPacket> _packets = new();

        public bool Send(ReadOnlySpan<byte> payload)
        {
            Assert.True(InputProtocol.TryDeserialize(payload, out InputPacket? packet), "ViewerInputSender emitted an invalid Ch1 payload.");
            lock (_gate)
                _packets.Add(packet!);
            return true;
        }

        public InputPacket[] Snapshot()
        {
            lock (_gate)
                return _packets.ToArray();
        }

        public InputEvent[] Events() => Snapshot().SelectMany(p => p.Events).ToArray();
    }

    [Fact]
    public void Controller_ProcessFrame_FiveButtonsAndX1X2_TranslateToMouseButtonEventsWithHeldSnapshot()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);
        using var controller = new RawMouseInputController(sender, new SmartMouseLockArbiter());

        ushort allButtons = (ushort)(RawMouseFlags.LeftDown | RawMouseFlags.LeftUp |
                                     RawMouseFlags.RightDown | RawMouseFlags.RightUp |
                                     RawMouseFlags.MiddleDown | RawMouseFlags.MiddleUp |
                                     RawMouseFlags.X1Down | RawMouseFlags.X1Up |
                                     RawMouseFlags.X2Down | RawMouseFlags.X2Up);
        var frame = new RawMouseFrame { ButtonFlags = allButtons };
        // Empty content rect isolates the button translation (no MouseMoveAbs mixed into the packet list).
        Assert.True(controller.ProcessFrame(in frame, locked: false, clientX: 0, clientY: 0, ContentRect.Empty));

        InputEvent[] events = collector.Events();
        Assert.Equal(10, events.Length);
        (MouseButton button, bool down, byte heldAfter)[] expected =
        {
            (MouseButton.Left, true, 1 << 0),
            (MouseButton.Left, false, 0),
            (MouseButton.Right, true, 1 << 1),
            (MouseButton.Right, false, 0),
            (MouseButton.Middle, true, 1 << 2),
            (MouseButton.Middle, false, 0),
            (MouseButton.X1, true, 1 << 3),
            (MouseButton.X1, false, 0),
            (MouseButton.X2, true, 1 << 4),
            (MouseButton.X2, false, 0),
        };
        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(expected.Length, packets.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(InputEventType.MouseButton, events[i].Type);
            Assert.Equal((byte)expected[i].button, events[i].Button);
            Assert.Equal(expected[i].down, events[i].Down);
            // The held-button snapshot in every packet reflects the exact state at send time.
            Assert.Equal(expected[i].heldAfter, packets[i].HeldMouseButtons);
        }
        Assert.Equal(0, sender.HeldMouseButtons);
    }

    [Fact]
    public void Controller_ProcessFrame_DualAxisWheel_TranslatesToMouseWheelEvent()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);
        using var controller = new RawMouseInputController(sender, new SmartMouseLockArbiter());

        // One report with both wheel flags (ButtonData = -60) -> DeltaX = -60, DeltaY = -60.
        var combined = new RawMouseFrame { ButtonFlags = (ushort)(RawMouseFlags.Wheel | RawMouseFlags.HWheel), WheelDelta = -60, HorizontalWheelDelta = -60 };
        Assert.True(controller.ProcessFrame(in combined, locked: false, 0, 0, ContentRect.Empty));
        // Vertical-only report.
        var vertical = new RawMouseFrame { ButtonFlags = RawMouseFlags.Wheel, WheelDelta = 120 };
        Assert.True(controller.ProcessFrame(in vertical, locked: false, 0, 0, ContentRect.Empty));
        // Horizontal-only report.
        var horizontal = new RawMouseFrame { ButtonFlags = RawMouseFlags.HWheel, HorizontalWheelDelta = 240 };
        Assert.True(controller.ProcessFrame(in horizontal, locked: false, 0, 0, ContentRect.Empty));

        InputEvent[] events = collector.Events();
        Assert.Equal(3, events.Length);
        Assert.Equal(InputEventType.MouseWheel, events[0].Type);
        Assert.Equal((short)-60, events[0].DeltaX);
        Assert.Equal((short)-60, events[0].DeltaY);
        Assert.Equal((short)0, events[1].DeltaX);
        Assert.Equal((short)120, events[1].DeltaY);
        Assert.Equal((short)240, events[2].DeltaX);
        Assert.Equal((short)0, events[2].DeltaY);
    }

    [Fact]
    public void Controller_ProcessFrame_LockedModeSendsRelativeDelta_DesktopModeSendsNormalizedAbsolute()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);
        using var controller = new RawMouseInputController(sender, new SmartMouseLockArbiter());
        var content = new ContentRect(0, 152, 1280, 720);

        // Locked: native raw delta is forwarded; client position / content rect are ignored.
        var relFrame = new RawMouseFrame { LastX = -15, LastY = 27 };
        Assert.True(controller.ProcessFrame(in relFrame, locked: true, clientX: 9999, clientY: 9999, content));
        InputEvent[] relEvents = collector.Events();
        Assert.Single(relEvents);
        Assert.Equal(InputEventType.MouseMoveRel, relEvents[0].Type);
        Assert.Equal((short)-15, relEvents[0].Dx);
        Assert.Equal((short)27, relEvents[0].Dy);

        // Desktop mode: absolute normalized from the client point through the content rect.
        var moveFrame = new RawMouseFrame();
        Assert.True(controller.ProcessFrame(in moveFrame, locked: false, clientX: 0, clientY: 152, content));
        Assert.True(controller.ProcessFrame(in moveFrame, locked: false, clientX: 1279, clientY: 871, content));
        // Same normalized position again is deduplicated (no redundant UDP packet).
        Assert.False(controller.ProcessFrame(in moveFrame, locked: false, clientX: 1279, clientY: 871, content));
        // Letterbox bar point clamps to the top edge.
        Assert.True(controller.ProcessFrame(in moveFrame, locked: false, clientX: 640, clientY: 5, content));

        InputPacket[] packets = collector.Snapshot();
        Assert.Equal(4, packets.Length); // rel + abs(0,0) + abs(max,max) + clamped (no duplicate)
        Assert.Equal(InputEventType.MouseMoveAbs, packets[1].Events[0].Type);
        Assert.Equal((ushort)0, packets[1].Events[0].NormX);
        Assert.Equal((ushort)0, packets[1].Events[0].NormY);
        Assert.Equal((ushort)65535, packets[2].Events[0].NormX);
        Assert.Equal((ushort)65535, packets[2].Events[0].NormY);
        ushort expectedClampedX = (ushort)Math.Round(640.0 * 65535.0 / 1279.0, MidpointRounding.AwayFromZero);
        Assert.Equal(expectedClampedX, packets[3].Events[0].NormX);
        Assert.Equal((ushort)0, packets[3].Events[0].NormY);
    }

    [Fact]
    public void Controller_ProcessFrame_ClampsHugeRelativeDeltasToWireRange()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);
        using var controller = new RawMouseInputController(sender, new SmartMouseLockArbiter());

        var huge = new RawMouseFrame { LastX = 100000, LastY = -100000 };
        Assert.True(controller.ProcessFrame(in huge, locked: true, 0, 0, ContentRect.Empty));
        InputEvent ev = collector.Events()[0];
        Assert.Equal(short.MaxValue, ev.Dx);
        Assert.Equal(short.MinValue, ev.Dy);
    }

    [Fact]
    public void Controller_RegisterFailure_ClearsWindowHandle_AndApplyLockStateRefusesToLock()
    {
        using var sender = new ViewerInputSender(_ => true, startHeartbeat: false, moveCoalesceWindowMs: 0);
        var arbiter = new SmartMouseLockArbiter();
        using var controller = new RawMouseInputController(sender, arbiter);

        // An invalid window handle makes RegisterRawInputDevices fail.
        bool registered = controller.Register(new IntPtr(0x7FFF0000));
        Assert.False(registered);
        Assert.False(controller.IsRawInputRegistered);
        Assert.Equal(IntPtr.Zero, controller.WindowHandle);
        Assert.NotEqual(0, controller.LastRegisterError);

        // Even when takeover + manual lock are requested, no ClipCursor lock may be applied.
        arbiter.SetActive(true);
        Assert.True(arbiter.ToggleManualLock());
        controller.SetTakeoverActive(true);
        controller.ApplyLockState();
        Assert.False(controller.IsSystemLockApplied);
        Assert.Equal(0, controller.LockAcquireCount);
    }

    [Fact]
    public void Controller_LockStateSwitch_ResetsAbsoluteDedup_FirstUnlockedFrameIsNeverDropped()
    {
        var collector = new PacketCollector();
        using var sender = new ViewerInputSender(collector.Send, startHeartbeat: false, moveCoalesceWindowMs: 0);
        using var controller = new RawMouseInputController(sender, new SmartMouseLockArbiter());
        var content = new ContentRect(0, 0, 1920, 1080);
        var absMove = new RawMouseFrame();

        Assert.True(controller.ProcessFrame(in absMove, locked: false, clientX: 100, clientY: 200, content));
        // Same absolute coordinate while still unlocked is deduplicated (existing behavior).
        Assert.False(controller.ProcessFrame(in absMove, locked: false, clientX: 100, clientY: 200, content));

        // Switch to locked mode: relative delta sent.
        var rel = new RawMouseFrame { LastX = 5, LastY = -6 };
        Assert.True(controller.ProcessFrame(in rel, locked: true, clientX: 0, clientY: 0, content));

        // Switch back to unlocked mode: the first absolute frame must not be swallowed as a
        // duplicate of the pre-lock coordinate.
        Assert.True(controller.ProcessFrame(in absMove, locked: false, clientX: 100, clientY: 200, content));
    }

    // =====================================================================
    // Smart auto mouse lock state machine
    // =====================================================================

    [Fact]
    public void SmartAutoLock_DefaultOn_FollowsRemoteCursorVisibility()
    {
        var arbiter = new SmartMouseLockArbiter();
        Assert.True(arbiter.AutoLockEnabled);
        Assert.False(arbiter.IsLocked); // inactive and visible

        arbiter.SetActive(true);
        Assert.False(arbiter.IsLocked);

        // Remote hides cursor (FPS / right-drag camera) -> automatic relative lock.
        Assert.True(arbiter.SetRemoteCursorVisible(false));
        Assert.True(arbiter.IsLocked);
        Assert.True(arbiter.RemoteCursorHidden);

        // Remote restores cursor visibility -> automatic release back to desktop absolute mode.
        Assert.False(arbiter.SetRemoteCursorVisible(true));
        Assert.False(arbiter.IsLocked);
        Assert.False(arbiter.RemoteCursorHidden);

        // Repeated updates are idempotent.
        Assert.False(arbiter.SetRemoteCursorVisible(true));
        Assert.False(arbiter.IsLocked);
    }

    [Fact]
    public void SmartAutoLock_CanBeDisabled_ThenRemoteHideDoesNotLock()
    {
        var arbiter = new SmartMouseLockArbiter();
        arbiter.SetActive(true);
        Assert.False(arbiter.SetAutoLockEnabled(false));
        Assert.False(arbiter.SetRemoteCursorVisible(false));
        Assert.False(arbiter.IsLocked);

        // Re-enabling auto lock while the remote cursor is still hidden engages immediately.
        Assert.True(arbiter.SetAutoLockEnabled(true));
        Assert.True(arbiter.IsLocked);
    }

    [Fact]
    public void SmartAutoLock_ManualCtrlAltG_IsStickyUntilToggledOffOrCleared()
    {
        var arbiter = new SmartMouseLockArbiter();
        arbiter.SetActive(true);

        // Manual lock on while the remote cursor is visible.
        Assert.True(arbiter.ToggleManualLock());
        Assert.True(arbiter.ManualLocked);
        Assert.True(arbiter.IsLocked);

        // Sticky: remote cursor showing/hiding does not release the manual lock.
        Assert.True(arbiter.SetRemoteCursorVisible(false));
        Assert.True(arbiter.IsLocked);
        Assert.True(arbiter.SetRemoteCursorVisible(true));
        Assert.True(arbiter.IsLocked);

        // Second Ctrl+Alt+G releases it (remote cursor visible -> fully unlocked).
        Assert.False(arbiter.ToggleManualLock());
        Assert.False(arbiter.ManualLocked);
        Assert.False(arbiter.IsLocked);

        // Ctrl+Alt+Home style clear also releases a manual lock.
        Assert.True(arbiter.ToggleManualLock());
        Assert.False(arbiter.ClearManualLock());
        Assert.False(arbiter.IsLocked);
    }

    [Fact]
    public void SmartAutoLock_FocusLossOrTakeoverOff_ForcesUnlockAndClearsManualLock()
    {
        var arbiter = new SmartMouseLockArbiter();
        arbiter.SetActive(true);
        Assert.True(arbiter.ToggleManualLock());
        Assert.True(arbiter.SetRemoteCursorVisible(false));
        Assert.True(arbiter.IsLocked);

        // Window deactivates / minimizes / takeover off -> never stay clipped.
        Assert.False(arbiter.SetActive(false));
        Assert.False(arbiter.IsLocked);
        Assert.False(arbiter.ManualLocked);
        Assert.False(arbiter.Active);

        // Remote cursor is still hidden; refocusing re-engages automatic lock but not manual lock.
        Assert.True(arbiter.SetActive(true));
        Assert.True(arbiter.IsLocked);
        Assert.False(arbiter.ManualLocked);
        Assert.True(arbiter.RemoteCursorHidden);

        // Remote shows cursor again -> unlocked.
        Assert.False(arbiter.SetRemoteCursorVisible(true));
        Assert.False(arbiter.IsLocked);
    }

    [Fact]
    public void SmartAutoLock_Reset_ClearsAllStateKeepsAutoSetting()
    {
        var arbiter = new SmartMouseLockArbiter();
        arbiter.SetActive(true);
        arbiter.SetRemoteCursorVisible(false);
        arbiter.ToggleManualLock();
        arbiter.SetAutoLockEnabled(false);

        arbiter.Reset();
        Assert.False(arbiter.IsLocked);
        Assert.False(arbiter.Active);
        Assert.False(arbiter.ManualLocked);
        Assert.False(arbiter.RemoteCursorHidden);
        Assert.False(arbiter.AutoLockEnabled);
    }

    // =====================================================================
    // RemoteCursorManager: real Win32 CreateIconIndirect HCURSOR + LRU cache
    // =====================================================================

    private static CursorShapeMessage MakeColorShape(uint hash, int width = 16, int height = 16, short hotX = 3, short hotY = 4, bool visible = true, CursorFormat format = CursorFormat.Color)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int o = i * 4;
            pixels[o] = (byte)((i * 13 + (int)hash) & 0xFF);
            pixels[o + 1] = (byte)((i * 7 + 31) & 0xFF);
            pixels[o + 2] = (byte)((i * 3 + 11) & 0xFF);
            bool transparent = format == CursorFormat.MaskedColor ? (i % 4 == 0) : (i % 5 == 0);
            pixels[o + 3] = (byte)(transparent ? 0x00 : 0xFF);
        }
        return new CursorShapeMessage
        {
            CursorHash = hash,
            Width = (ushort)width,
            Height = (ushort)height,
            HotspotX = hotX,
            HotspotY = hotY,
            Format = format,
            Visible = visible,
            PixelData = pixels,
        };
    }

    private static CursorShapeMessage MakeMonoShape(uint hash, int width = 24, int height = 16, short hotX = 5, short hotY = 7, bool visible = true)
    {
        // Non-4-byte-aligned pitch (24 px -> 3 bytes/row) exercises DIB row repacking.
        int pitch = (width + 7) / 8;
        var pixels = new byte[pitch * height * 2];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((i * 37 + 5) & 0xFF);
        return new CursorShapeMessage
        {
            CursorHash = hash,
            Width = (ushort)width,
            Height = (ushort)height,
            HotspotX = hotX,
            HotspotY = hotY,
            Format = CursorFormat.Mono,
            Visible = visible,
            PixelData = pixels,
        };
    }

    private static void AssertValidIcon(IntPtr icon, int expectedHotspotX, int expectedHotspotY)
    {
        Assert.NotEqual(IntPtr.Zero, icon);
        Assert.True(ViewerNativeMethods.GetIconInfo(icon, out ViewerNativeMethods.IconInfo info), $"GetIconInfo failed: {Marshal.GetLastWin32Error()}");
        try
        {
            Assert.Equal(expectedHotspotX, info.HotspotX);
            Assert.Equal(expectedHotspotY, info.HotspotY);
            Assert.NotEqual(IntPtr.Zero, info.MaskBitmap);
        }
        finally
        {
            if (info.MaskBitmap != IntPtr.Zero)
                ViewerNativeMethods.DeleteObject(info.MaskBitmap);
            if (info.ColorBitmap != IntPtr.Zero)
                ViewerNativeMethods.DeleteObject(info.ColorBitmap);
        }
    }

    [Fact]
    public void CursorManager_ColorCursor_BuildsRealHIconWithHotspotAndAlpha()
    {
        using var manager = new RemoteCursorManager();
        CursorShapeMessage shape = MakeColorShape(0xC0100001u, 16, 16, hotX: 3, hotY: 4);

        Assert.True(manager.ApplyCursorShape(shape));
        Assert.True(manager.HasCursor);
        Assert.True(manager.IsCursorVisible);
        IntPtr handle = manager.CurrentCursorHandle;
        AssertValidIcon(handle, 3, 4);
        Assert.Equal(1, manager.CreatedCount);
        Assert.Equal(0, manager.CacheHitCount);
        Assert.Equal(1, manager.CacheCount);
    }

    [Fact]
    public void CursorManager_MonoCursor_RepacksAndXorRows_BuildsRealMonochromeHIcon()
    {
        using var manager = new RemoteCursorManager();
        CursorShapeMessage shape = MakeMonoShape(0x000A0001u, 24, 16, hotX: 5, hotY: 7);

        Assert.True(manager.ApplyCursorShape(shape));
        IntPtr handle = manager.CurrentCursorHandle;
        AssertValidIcon(handle, 5, 7);
        Assert.Equal(1, manager.CreatedCount);
        Assert.True(manager.IsCursorVisible);
    }

    [Fact]
    public void CursorManager_MaskedColorCursor_UsesHighByteAlphaMask_BuildsRealHIcon()
    {
        using var manager = new RemoteCursorManager();
        CursorShapeMessage shape = MakeColorShape(0x00A50001u, 16, 16, hotX: 1, hotY: 2, format: CursorFormat.MaskedColor);

        Assert.True(manager.ApplyCursorShape(shape));
        IntPtr handle = manager.CurrentCursorHandle;
        AssertValidIcon(handle, 1, 2);
        Assert.Equal(1, manager.CreatedCount);
    }

    [Fact]
    public void CursorManager_CacheHit_ReturnsSameHandleWithoutCreatingGdiObjects()
    {
        using var manager = new RemoteCursorManager();
        CursorShapeMessage color = MakeColorShape(0x11110001u, 16, 16, 2, 2);
        CursorShapeMessage mono = MakeMonoShape(0x11110002u, 24, 16, 5, 7);

        Assert.True(manager.ApplyCursorShape(color));
        IntPtr colorHandle = manager.CurrentCursorHandle;
        Assert.True(manager.ApplyCursorShape(mono));
        IntPtr monoHandle = manager.CurrentCursorHandle;
        Assert.NotEqual(colorHandle, monoHandle);
        Assert.Equal(2, manager.CreatedCount);

        // Switching back to the first shape is a pure cache hit (same handle, zero new icons).
        long gdiBefore = ViewerNativeMethods.GetGuiResources(ViewerNativeMethods.GetCurrentProcess(), ViewerNativeMethods.GrGdiObjects);
        Assert.True(manager.ApplyCursorShape(MakeColorShape(0x11110001u, 16, 16, 2, 2)));
        Assert.Equal(colorHandle, manager.CurrentCursorHandle);
        Assert.Equal(2, manager.CreatedCount);
        Assert.Equal(1, manager.CacheHitCount);
        Assert.Equal(2, manager.CacheCount);
        long gdiAfter = ViewerNativeMethods.GetGuiResources(ViewerNativeMethods.GetCurrentProcess(), ViewerNativeMethods.GrGdiObjects);
        Assert.Equal(gdiBefore, gdiAfter);

        // Repeated identical shape hits again.
        Assert.True(manager.ApplyCursorShape(MakeColorShape(0x11110001u, 16, 16, 2, 2)));
        Assert.Equal(2, manager.CacheHitCount);
        Assert.Equal(2, manager.CreatedCount);
    }

    [Fact]
    public void CursorManager_LruEviction_KeepsRecencyOrder_AndDestroysEvictedIcons()
    {
        using var manager = new RemoteCursorManager(capacity: 2);
        CursorShapeMessage a = MakeColorShape(0xA0000001u, 16, 16, 1, 1);
        CursorShapeMessage b = MakeColorShape(0xA0000002u, 16, 16, 1, 1);
        CursorShapeMessage c = MakeColorShape(0xA0000003u, 16, 16, 1, 1);

        Assert.True(manager.ApplyCursorShape(a));
        Assert.True(manager.ApplyCursorShape(b));
        Assert.True(manager.ApplyCursorShape(a)); // hit -> A becomes most recently used, B is LRU
        Assert.Equal(2, manager.CreatedCount);
        Assert.Equal(1, manager.CacheHitCount);

        Assert.True(manager.ApplyCursorShape(c)); // evicts B
        Assert.Equal(3, manager.CreatedCount);
        Assert.Equal(1, manager.EvictedCount);
        Assert.Equal(1, manager.DestroyedCount);
        Assert.Equal(2, manager.CacheCount);

        Assert.True(manager.ApplyCursorShape(a)); // A still cached -> hit
        Assert.Equal(3, manager.CreatedCount);
        Assert.Equal(2, manager.CacheHitCount);

        Assert.True(manager.ApplyCursorShape(b)); // B was evicted -> rebuild, evicts C
        Assert.Equal(4, manager.CreatedCount);
        Assert.Equal(2, manager.EvictedCount);
        Assert.Equal(2, manager.DestroyedCount);
        Assert.Equal(2, manager.CacheCount);
    }

    [Fact]
    public void CursorManager_SameHashDifferentMetadata_RebuildsInsteadOfAliasing()
    {
        var manager = new RemoteCursorManager();
        try
        {
            Assert.True(manager.ApplyCursorShape(MakeColorShape(0xC0FFEE01u, 16, 16, 1, 1)));
            Assert.Equal(1, manager.CreatedCount);
            Assert.True(manager.ApplyCursorShape(MakeColorShape(0xC0FFEE01u, 24, 24, 6, 8)));
            Assert.Equal(2, manager.CreatedCount);
            // The replaced handle is retired (never destroyed while it may be the OS cursor).
            Assert.Equal(0, manager.DestroyedCount);
            Assert.Equal(1, manager.CacheCount);
            AssertValidIcon(manager.CurrentCursorHandle, 6, 8);
        }
        finally
        {
            manager.Dispose();
        }
        // Both icons (current + retired) are destroyed on Dispose.
        Assert.Equal(2, manager.DestroyedCount);
        Assert.Equal(IntPtr.Zero, manager.CurrentCursorHandle);
    }

    [Fact]
    public void CursorManager_Visibility_ShowsHideAndRestoreHandle()
    {
        using var manager = new RemoteCursorManager();
        Assert.True(manager.ApplyCursorShape(MakeColorShape(0x51510001u, 16, 16, 4, 4)));
        IntPtr handle = manager.CurrentCursorHandle;
        Assert.NotEqual(IntPtr.Zero, handle);
        Assert.True(manager.IsCursorVisible);

        // Remote cursor hidden -> WM_SETCURSOR should receive IntPtr.Zero.
        manager.ApplyCursorPosition(new CursorPosMessage { X = 100, Y = 200, Visible = false });
        Assert.Equal(IntPtr.Zero, manager.CurrentCursorHandle);
        Assert.False(manager.IsCursorVisible);
        Assert.Equal(100, manager.LastPosition!.X);
        Assert.Equal(200, manager.LastPosition.Y);

        // Remote cursor restored -> same cached handle, 0 ms switch.
        manager.ApplyCursorPosition(new CursorPosMessage { X = 101, Y = 201, Visible = true });
        Assert.Equal(handle, manager.CurrentCursorHandle);
        Assert.True(manager.IsCursorVisible);

        // Shape with Visible=false also hides.
        Assert.True(manager.ApplyCursorShape(MakeColorShape(0x51510002u, 16, 16, 4, 4, visible: false)));
        Assert.Equal(IntPtr.Zero, manager.CurrentCursorHandle);
        Assert.False(manager.IsCursorVisible);
    }

    [Fact]
    public void CursorManager_InvalidShapes_AreRejectedWithoutCreatingIcons()
    {
        using var manager = new RemoteCursorManager();
        Assert.False(manager.ApplyCursorShape(new CursorShapeMessage { CursorHash = 1, Width = 0, Height = 0, Format = CursorFormat.Color, PixelData = new byte[64] }));
        Assert.False(manager.ApplyCursorShape(new CursorShapeMessage { CursorHash = 2, Width = 16, Height = 16, Format = CursorFormat.Color, PixelData = new byte[10] }));
        Assert.False(manager.ApplyCursorShape(new CursorShapeMessage { CursorHash = 3, Width = 16, Height = 16, Format = CursorFormat.Mono, PixelData = new byte[17] }));
        Assert.False(manager.ApplyCursorShape(new CursorShapeMessage { CursorHash = 4, Width = 16, Height = 16, Format = (CursorFormat)9, PixelData = new byte[1024] }));
        Assert.False(manager.ApplyCursorShape(new CursorShapeMessage { CursorHash = 5, Width = 16, Height = 16, Format = CursorFormat.Color, PixelData = null! }));

        Assert.Equal(5, manager.RejectedCount);
        Assert.Equal(0, manager.CreatedCount);
        Assert.Equal(0, manager.CacheCount);
        Assert.Equal(IntPtr.Zero, manager.CurrentCursorHandle);
        Assert.False(manager.HasCursor);
    }

    [Fact]
    public void CursorManager_200DistinctCursorsWithEviction_ZeroGdiHandleLeak()
    {
        IntPtr process = ViewerNativeMethods.GetCurrentProcess();
        uint gdiBaseline = ViewerNativeMethods.GetGuiResources(process, ViewerNativeMethods.GrGdiObjects);
        var manager = new RemoteCursorManager(capacity: RemoteCursorManager.DefaultCacheCapacity);
        uint gdiDuringCacheFull;
        long evictedAtEnd;
        long destroyedAtEnd;
        try
        {
            const int total = 200;
            for (int i = 0; i < total; i++)
            {
                uint hash = 0x70000000u + (uint)i;
                CursorShapeMessage shape = (i % 3) switch
                {
                    0 => MakeColorShape(hash, 16, 16, (short)(i % 16), (short)(i % 15)),
                    1 => MakeMonoShape(hash, 24, 16, 5, 7),
                    _ => MakeColorShape(hash, 16, 16, (short)(i % 16), (short)(i % 15), format: CursorFormat.MaskedColor),
                };
                Assert.True(manager.ApplyCursorShape(shape), $"shape {i} failed");
                Assert.InRange(manager.CacheCount, 1, RemoteCursorManager.DefaultCacheCapacity);
                Assert.True(manager.HasCursor);
                Assert.NotEqual(IntPtr.Zero, manager.CurrentCursorHandle);
            }

            Assert.Equal(RemoteCursorManager.DefaultCacheCapacity, manager.CacheCount);
            Assert.Equal(total, manager.CreatedCount);
            Assert.Equal(total - RemoteCursorManager.DefaultCacheCapacity, manager.EvictedCount);
            Assert.Equal(total - RemoteCursorManager.DefaultCacheCapacity, manager.DestroyedCount);

            gdiDuringCacheFull = ViewerNativeMethods.GetGuiResources(process, ViewerNativeMethods.GrGdiObjects);
            evictedAtEnd = manager.EvictedCount;
            destroyedAtEnd = manager.DestroyedCount;
        }
        finally
        {
            manager.Dispose();
        }

        // All remaining cached icons are destroyed on Dispose.
        Assert.Equal(0, manager.CacheCount);
        Assert.Equal(200, manager.DestroyedCount);
        Assert.Equal(IntPtr.Zero, manager.CurrentCursorHandle);

        Thread.Sleep(20);
        uint gdiAfterDispose = ViewerNativeMethods.GetGuiResources(process, ViewerNativeMethods.GrGdiObjects);
        long liveDuringFull = (long)gdiDuringCacheFull - gdiBaseline;
        long leakedAfterDispose = (long)gdiAfterDispose - gdiBaseline;

        _output.WriteLine(
            $"cursor GDI: baseline={gdiBaseline} cacheFull32={gdiDuringCacheFull} (+{liveDuringFull} for 32 live cursors) " +
            $"afterDispose={gdiAfterDispose} (delta={leakedAfterDispose}) created={manager.CreatedCount} evicted={evictedAtEnd} destroyed={destroyedAtEnd}");

        Metrics.Record("viewer.cursor.gdiBaseline", gdiBaseline.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("viewer.cursor.gdiWith32Cached", gdiDuringCacheFull.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("viewer.cursor.gdiAfterDispose200", gdiAfterDispose.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("viewer.cursor.gdiLeakAfterDispose", leakedAfterDispose.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("viewer.cursor.rotations200.created", manager.CreatedCount.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("viewer.cursor.rotations200.evicted", evictedAtEnd.ToString(CultureInfo.InvariantCulture));
        Metrics.Record("viewer.cursor.rotations200.destroyed", destroyedAtEnd.ToString(CultureInfo.InvariantCulture));

        // 32 live cursors legitimately hold GDI bitmaps; after disposing the manager the process
        // GDI object count must return to the baseline (allow tiny noise from OS/test infrastructure).
        Assert.True(liveDuringFull > 0, "Expected cached cursors to hold real GDI objects while alive.");
        Assert.True(liveDuringFull < 200, $"Too many GDI handles for 32 cached cursors: +{liveDuringFull}.");
        Assert.True(leakedAfterDispose <= 2, $"GDI handle leak after 200 cursor rotations: baseline={gdiBaseline}, afterDispose={gdiAfterDispose}, delta={leakedAfterDispose}.");
    }

    [Fact]
    public void CursorManager_InvalidShape_DoesNotMutateShapeVisibility()
    {
        using var manager = new RemoteCursorManager();
        Assert.True(manager.ApplyCursorShape(MakeColorShape(0x51510010u, 16, 16, 4, 4, visible: true)));
        IntPtr handle = manager.CurrentCursorHandle;
        Assert.NotEqual(IntPtr.Zero, handle);
        Assert.True(manager.IsCursorVisible);

        // Invalid shape with Visible=false must be rejected without hiding the valid cursor.
        Assert.False(manager.ApplyCursorShape(new CursorShapeMessage
        {
            CursorHash = 0x0BAD0001u,
            Width = 0,
            Height = 0,
            Format = CursorFormat.Color,
            Visible = false,
            PixelData = new byte[64],
        }));

        Assert.True(manager.IsCursorVisible);
        Assert.Equal(handle, manager.CurrentCursorHandle);
        Assert.Equal(1, manager.RejectedCount);
    }

    [Fact]
    public void CursorManager_SameHashSameMetadata_DifferentPixels_RebuildsInsteadOfFalseCacheHit()
    {
        var manager = new RemoteCursorManager();
        try
        {
            CursorShapeMessage first = MakeColorShape(0xC0FFEE10u, 16, 16, 2, 2);
            Assert.True(manager.ApplyCursorShape(first));
            IntPtr firstHandle = manager.CurrentCursorHandle;

            CursorShapeMessage mutated = MakeColorShape(0xC0FFEE10u, 16, 16, 2, 2);
            mutated.PixelData[0] ^= 0xFF; // same hash + metadata, different pixel content
            Assert.True(manager.ApplyCursorShape(mutated));
            IntPtr secondHandle = manager.CurrentCursorHandle;

            Assert.NotEqual(firstHandle, secondHandle);
            Assert.Equal(2, manager.CreatedCount);
            Assert.Equal(0, manager.CacheHitCount);
            Assert.Equal(1, manager.CacheCount);
            Assert.Equal(1, manager.RetiredHandleCount);

            // Identical pixel content to the rebuilt cursor is a genuine cache hit.
            CursorShapeMessage sameAsMutated = MakeColorShape(0xC0FFEE10u, 16, 16, 2, 2);
            sameAsMutated.PixelData[0] = mutated.PixelData[0];
            Assert.True(manager.ApplyCursorShape(sameAsMutated));
            Assert.Equal(secondHandle, manager.CurrentCursorHandle);
            Assert.Equal(2, manager.CreatedCount);
            Assert.Equal(1, manager.CacheHitCount);
        }
        finally
        {
            manager.Dispose();
        }
        // Current + retired handle are both destroyed on Dispose.
        Assert.Equal(2, manager.DestroyedCount);
    }

    [Fact]
    public void CursorManager_RetiredHandles_AreBoundedAndCleanedUpBeyondCap()
    {
        var manager = new RemoteCursorManager();
        int total = RemoteCursorManager.MaxRetiredHandles + 12;
        long destroyedDuring = 0;
        try
        {
            for (int i = 0; i < total; i++)
            {
                CursorShapeMessage shape = MakeColorShape(0xD00D0001u, 16, 16, 2, 2);
                shape.PixelData[0] = (byte)i; // forces rebuild: same hash/metadata, new content
                Assert.True(manager.ApplyCursorShape(shape));
                Assert.True(manager.RetiredHandleCount <= RemoteCursorManager.MaxRetiredHandles,
                    $"Retired handle list grew to {manager.RetiredHandleCount} (cap {RemoteCursorManager.MaxRetiredHandles}).");
            }
            Assert.Equal(RemoteCursorManager.MaxRetiredHandles, manager.RetiredHandleCount);
            Assert.Equal(1, manager.CacheCount);
            Assert.Equal(total, manager.CreatedCount);
            destroyedDuring = manager.DestroyedCount;
            Assert.Equal(total - 1 - RemoteCursorManager.MaxRetiredHandles, destroyedDuring);
        }
        finally
        {
            manager.Dispose();
        }
        Assert.Equal(total, manager.DestroyedCount);
    }
}
