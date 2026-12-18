using System;
using System.Runtime.InteropServices;
using NexDesk.Stream.Core;
using NexDesk.Stream.Host;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class Win32InputMappingTests
{
    private static InputDesktopTopology DualMonitorTopology() => new InputDesktopTopology(
        new InputPixelRect(-1920, 0, 3840, 1080),
        new[]
        {
            new InputPixelRect(0, 0, 1920, 1080),      // display 0: primary
            new InputPixelRect(-1920, 0, 1920, 1080),  // display 1: secondary left of primary
        });

    private static Win32Input BuildSingle(InputEvent ev, InputDesktopTopology topology)
    {
        Span<Win32Input> destination = stackalloc Win32Input[2];
        int count = Win32InputBuilder.BuildNativeInput(in ev, topology, destination);
        Assert.Equal(1, count);
        return destination[0];
    }

    private static void AssertEmptyKeyboard(Win32KeyboardInput ki)
    {
        Assert.Equal((ushort)0, ki.wVk);
        Assert.Equal((uint)0, ki.time);
        Assert.Equal(IntPtr.Zero, ki.dwExtraInfo);
    }

    private static void AssertEmptyMouse(Win32MouseInput mi)
    {
        Assert.Equal((uint)0, mi.time);
        Assert.Equal(IntPtr.Zero, mi.dwExtraInfo);
    }

    [Fact]
    public void NativeStructLayout_MatchesWin32InputSizeAndUnionOffset()
    {
        int expectedSize = IntPtr.Size == 8 ? 40 : 28;
        int expectedUnionOffset = IntPtr.Size == 8 ? 8 : 4;
        Assert.Equal(expectedSize, Marshal.SizeOf<Win32Input>());
        Assert.Equal(expectedUnionOffset, Marshal.OffsetOf<Win32Input>(nameof(Win32Input.u)).ToInt32());
        Assert.Equal((long)expectedUnionOffset, Marshal.OffsetOf<Win32Input>(nameof(Win32Input.type)).ToInt32() + expectedUnionOffset);
        Assert.Equal(IntPtr.Size == 8 ? 32 : 24, Marshal.SizeOf<Win32MouseInput>());
        Assert.Equal(IntPtr.Size == 8 ? 24 : 16, Marshal.SizeOf<Win32KeyboardInput>());
    }

    [Fact]
    public void Key_NormalAndExtended_DownUp_MapToScanCodeAndFlags()
    {
        InputDesktopTopology topology = DualMonitorTopology();

        Win32Input normalDown = BuildSingle(InputEvent.Key(0x1E, false, down: true), topology);
        Assert.Equal(Win32InputConstants.InputKeyboard, normalDown.type);
        AssertEmptyKeyboard(normalDown.u.ki);
        Assert.Equal((ushort)0x1E, normalDown.u.ki.wScan);
        Assert.Equal(Win32InputConstants.KeyEventScanCode, normalDown.u.ki.dwFlags);
        Assert.Equal(0x0008u, normalDown.u.ki.dwFlags);

        Win32Input normalUp = BuildSingle(InputEvent.Key(0x1E, false, down: false), topology);
        Assert.Equal((ushort)0x1E, normalUp.u.ki.wScan);
        Assert.Equal(0x000Au, normalUp.u.ki.dwFlags); // SCANCODE | KEYUP

        Win32Input normalRepeat = BuildSingle(InputEvent.Key(0x1E, false, down: true, repeat: true), topology);
        Assert.Equal(0x0008u, normalRepeat.u.ki.dwFlags);
        Assert.Equal((ushort)0x1E, normalRepeat.u.ki.wScan);

        Win32Input extendedDown = BuildSingle(InputEvent.Key(0x1D, true, down: true), topology);
        Assert.Equal(Win32InputConstants.InputKeyboard, extendedDown.type);
        AssertEmptyKeyboard(extendedDown.u.ki);
        Assert.Equal((ushort)0x1D, extendedDown.u.ki.wScan);
        Assert.Equal(0x0009u, extendedDown.u.ki.dwFlags); // SCANCODE | EXTENDEDKEY

        Win32Input extendedUp = BuildSingle(InputEvent.Key(0x1D, true, down: false), topology);
        Assert.Equal(0x000Bu, extendedUp.u.ki.dwFlags); // SCANCODE | EXTENDEDKEY | KEYUP
        Assert.Equal((ushort)0x1D, extendedUp.u.ki.wScan);

        Win32Input rightAlt = BuildSingle(InputEvent.Key(0x38, true, down: true), topology);
        Assert.Equal((ushort)0x38, rightAlt.u.ki.wScan);
        Assert.Equal(0x0009u, rightAlt.u.ki.dwFlags);
    }

    [Fact]
    public void MouseMoveAbs_MapsSingleDisplayNormalizedIntoVirtualDesktop_IncludingNegativeSecondaryDisplay()
    {
        InputDesktopTopology topology = DualMonitorTopology();
        Assert.Equal(new InputPixelRect(-1920, 0, 3840, 1080), topology.VirtualScreen);
        Assert.Equal(2, topology.DisplayCount);

        // Secondary display at negative virtual-desktop X: normalized (0,0) -> top-left virtual pixel -> absolute 0.
        Win32Input secOrigin = BuildSingle(InputEvent.MouseMoveAbs(0, 0, displayIndex: 1), topology);
        Assert.Equal(Win32InputConstants.InputMouse, secOrigin.type);
        AssertEmptyMouse(secOrigin.u.mi);
        Assert.Equal(0, secOrigin.u.mi.dx);
        Assert.Equal(0, secOrigin.u.mi.dy);
        Assert.Equal(0u, secOrigin.u.mi.mouseData);
        Assert.Equal(0xC001u, secOrigin.u.mi.dwFlags); // MOVE | ABSOLUTE | VIRTUALDESK

        // Secondary display bottom-right physical pixel (-1, 1079) -> virtual normalized (32759, 65535).
        Win32Input secEnd = BuildSingle(InputEvent.MouseMoveAbs(65535, 65535, displayIndex: 1), topology);
        Assert.Equal(32759, secEnd.u.mi.dx);
        Assert.Equal(65535, secEnd.u.mi.dy);
        Assert.Equal(0xC001u, secEnd.u.mi.dwFlags);

        // Secondary center maps to the left half of the virtual desktop space.
        Win32Input secMid = BuildSingle(InputEvent.MouseMoveAbs(32768, 16384, displayIndex: 1), topology);
        Assert.Equal(16388, secMid.u.mi.dx);
        Assert.Equal(16399, secMid.u.mi.dy);

        // Primary display at (0,0) starts at virtual offset 1920 -> absolute ~32776, never 0.
        Win32Input priOrigin = BuildSingle(InputEvent.MouseMoveAbs(0, 0, displayIndex: 0), topology);
        Assert.Equal(32776, priOrigin.u.mi.dx);
        Assert.Equal(0, priOrigin.u.mi.dy);
        Assert.Equal(0xC001u, priOrigin.u.mi.dwFlags);

        Win32Input priEnd = BuildSingle(InputEvent.MouseMoveAbs(65535, 65535, displayIndex: 0), topology);
        Assert.Equal(65535, priEnd.u.mi.dx);
        Assert.Equal(65535, priEnd.u.mi.dy);

        Win32Input priMid = BuildSingle(InputEvent.MouseMoveAbs(32768, 16384, displayIndex: 0), topology);
        Assert.Equal(49164, priMid.u.mi.dx);
        Assert.Equal(16399, priMid.u.mi.dy);

        // Pure mapping helper agrees and clamps out-of-range offsets.
        (int x, int y) = Win32InputBuilder.MapDisplayNormalizedToVirtualDesktop(
            0, 0, new InputPixelRect(-1920, 0, 1920, 1080), new InputPixelRect(-1920, 0, 3840, 1080));
        Assert.Equal(0, x);
        Assert.Equal(0, y);
        (int cx, int cy) = Win32InputBuilder.MapDisplayNormalizedToVirtualDesktop(
            65535, 65535, new InputPixelRect(-5000, -5000, 10, 10), new InputPixelRect(-1920, 0, 3840, 1080));
        Assert.InRange(cx, 0, 65535);
        Assert.InRange(cy, 0, 65535);
    }

    [Fact]
    public void MouseMoveAbs_UnknownDisplayIndex_FallsBackToVirtualDesktopNormalizedPassThrough()
    {
        InputDesktopTopology topology = DualMonitorTopology();
        Win32Input input = BuildSingle(InputEvent.MouseMoveAbs(1234, 5678, displayIndex: 7), topology);
        Assert.Equal(Win32InputConstants.InputMouse, input.type);
        Assert.Equal(1234, input.u.mi.dx);
        Assert.Equal(5678, input.u.mi.dy);
        Assert.Equal(0xC001u, input.u.mi.dwFlags);
        Assert.Equal(2, topology.DisplayCount);
        Assert.Equal(default, topology.GetDisplay(7));
        Assert.Equal(default, topology.GetDisplay(-1));
    }

    [Fact]
    public void MouseMoveRel_PreservesSignedRawDelta_WithMoveOnlyFlag()
    {
        InputDesktopTopology topology = DualMonitorTopology();

        Win32Input negative = BuildSingle(InputEvent.MouseMoveRel(-321, 654), topology);
        Assert.Equal(Win32InputConstants.InputMouse, negative.type);
        AssertEmptyMouse(negative.u.mi);
        Assert.Equal(-321, negative.u.mi.dx);
        Assert.Equal(654, negative.u.mi.dy);
        Assert.Equal(0u, negative.u.mi.mouseData);
        Assert.Equal(0x0001u, negative.u.mi.dwFlags); // raw MOUSEEVENTF_MOVE only

        Win32Input positive = BuildSingle(InputEvent.MouseMoveRel(short.MaxValue, short.MinValue), topology);
        Assert.Equal((int)short.MaxValue, positive.u.mi.dx);
        Assert.Equal((int)short.MinValue, positive.u.mi.dy);
        Assert.Equal(0x0001u, positive.u.mi.dwFlags);
    }

    [Theory]
    [InlineData(MouseButton.Left, 0x0002u, 0x0004u, 0u)]
    [InlineData(MouseButton.Right, 0x0008u, 0x0010u, 0u)]
    [InlineData(MouseButton.Middle, 0x0020u, 0x0040u, 0u)]
    [InlineData(MouseButton.X1, 0x0080u, 0x0100u, 1u)]
    [InlineData(MouseButton.X2, 0x0080u, 0x0100u, 2u)]
    public void MouseButton_DownAndUp_MapAllFiveButtonsAndXData(MouseButton button, uint downFlags, uint upFlags, uint expectedData)
    {
        InputDesktopTopology topology = DualMonitorTopology();

        Win32Input down = BuildSingle(InputEvent.MouseButton(button, down: true), topology);
        Assert.Equal(Win32InputConstants.InputMouse, down.type);
        AssertEmptyMouse(down.u.mi);
        Assert.Equal(0, down.u.mi.dx);
        Assert.Equal(0, down.u.mi.dy);
        Assert.Equal(expectedData, down.u.mi.mouseData);
        Assert.Equal(downFlags, down.u.mi.dwFlags);

        Win32Input up = BuildSingle(InputEvent.MouseButton(button, down: false), topology);
        Assert.Equal(Win32InputConstants.InputMouse, up.type);
        AssertEmptyMouse(up.u.mi);
        Assert.Equal(expectedData, up.u.mi.mouseData);
        Assert.Equal(upFlags, up.u.mi.dwFlags);
    }

    [Fact]
    public void MouseWheel_VerticalAndHorizontal_UseSignedDeltasAndBothAxesEmitTwoInputs()
    {
        InputDesktopTopology topology = DualMonitorTopology();

        Win32Input vertical = BuildSingle(InputEvent.MouseWheel(0, 120), topology);
        Assert.Equal(Win32InputConstants.InputMouse, vertical.type);
        AssertEmptyMouse(vertical.u.mi);
        Assert.Equal(0, vertical.u.mi.dx);
        Assert.Equal(0, vertical.u.mi.dy);
        Assert.Equal(120u, vertical.u.mi.mouseData);
        Assert.Equal(0x0800u, vertical.u.mi.dwFlags); // MOUSEEVENTF_WHEEL

        Win32Input verticalNegative = BuildSingle(InputEvent.MouseWheel(0, -240), topology);
        Assert.Equal(unchecked((uint)-240), verticalNegative.u.mi.mouseData);
        Assert.Equal(0x0800u, verticalNegative.u.mi.dwFlags);

        Win32Input horizontal = BuildSingle(InputEvent.MouseWheel(-120, 0), topology);
        Assert.Equal(unchecked((uint)-120), horizontal.u.mi.mouseData);
        Assert.Equal(0x1000u, horizontal.u.mi.dwFlags); // MOUSEEVENTF_HWHEEL

        Span<Win32Input> zeroDest = stackalloc Win32Input[1];
        Assert.Equal(0, Win32InputBuilder.BuildNativeInput(InputEvent.MouseWheel(0, 0), topology, zeroDest));

        Span<Win32Input> both = stackalloc Win32Input[2];
        int count = Win32InputBuilder.BuildNativeInput(InputEvent.MouseWheel(120, 240), topology, both);
        Assert.Equal(2, count);
        Assert.Equal(0x0800u, both[0].u.mi.dwFlags); // vertical first
        Assert.Equal(240u, both[0].u.mi.mouseData);
        Assert.Equal(0x1000u, both[1].u.mi.dwFlags); // horizontal second
        Assert.Equal(120u, both[1].u.mi.mouseData);
    }

    [Fact]
    public void BatchBuilder_ProducesExactOrderedStructs_AndReleaseAllReleasesTrackedState()
    {
        InputDesktopTopology topology = DualMonitorTopology();
        InputEvent[] events =
        {
            InputEvent.Key(0x1E, false, down: true),
            InputEvent.MouseMoveRel(-10, 20),
            InputEvent.MouseButton(MouseButton.X1, down: true),
            InputEvent.MouseWheel(-120, 240),
            InputEvent.Heartbeat(),
            InputEvent.ReleaseAll(),
        };

        Span<Win32Input> batch = stackalloc Win32Input[16];
        int written = Win32InputBuilder.BuildNativeInput(events, topology, batch);
        Assert.Equal(5, written);
        Assert.Equal(Win32InputConstants.InputKeyboard, batch[0].type);
        Assert.Equal((ushort)0x1E, batch[0].u.ki.wScan);
        Assert.Equal(0x0008u, batch[0].u.ki.dwFlags);

        Assert.Equal(Win32InputConstants.InputMouse, batch[1].type);
        Assert.Equal(-10, batch[1].u.mi.dx);
        Assert.Equal(20, batch[1].u.mi.dy);
        Assert.Equal(0x0001u, batch[1].u.mi.dwFlags);

        Assert.Equal(1u, batch[2].u.mi.mouseData);
        Assert.Equal(0x0080u, batch[2].u.mi.dwFlags);

        Assert.Equal(0x0800u, batch[3].u.mi.dwFlags);
        Assert.Equal(240u, batch[3].u.mi.mouseData);
        Assert.Equal(0x1000u, batch[4].u.mi.dwFlags);
        Assert.Equal(unchecked((uint)-120), batch[4].u.mi.mouseData);

        ushort[] heldKeys =
        {
            InputKeyCode.Pack(0x1E, false),
            InputKeyCode.Pack(0x1D, true),
        };
        byte heldMouse = (byte)(MouseButtonMask.Left | MouseButtonMask.X2);
        Span<Win32Input> release = stackalloc Win32Input[16];
        int releaseCount = Win32InputBuilder.BuildReleaseAllInputs(heldKeys, heldMouse, release);
        Assert.Equal(4, releaseCount);

        // Keys released in reverse tracking order, then mouse buttons Left..X2.
        Assert.Equal(Win32InputConstants.InputKeyboard, release[0].type);
        Assert.Equal((ushort)0x1D, release[0].u.ki.wScan);
        Assert.Equal(0x000Bu, release[0].u.ki.dwFlags); // extended key up
        Assert.Equal((ushort)0x1E, release[1].u.ki.wScan);
        Assert.Equal(0x000Au, release[1].u.ki.dwFlags);

        Assert.Equal(Win32InputConstants.InputMouse, release[2].type);
        Assert.Equal(0x0004u, release[2].u.mi.dwFlags); // LeftUp
        Assert.Equal(0u, release[2].u.mi.mouseData);
        Assert.Equal(Win32InputConstants.InputMouse, release[3].type);
        Assert.Equal(0x0100u, release[3].u.mi.dwFlags); // XUp
        Assert.Equal(2u, release[3].u.mi.mouseData);
    }

    [Fact]
    public void SendInputInjector_StartsEmpty_AndDisposesCleanlyWithoutInjecting()
    {
        using var injector = new Win32SendInputInjector(() => DualMonitorTopology());
        Assert.Equal(0, injector.HeldInputCount);
        Assert.Equal(0, injector.SendInputCalls);
        injector.ReleaseAll();
        Assert.Equal(0, injector.SendInputCalls);
        Assert.Equal(0, injector.SendFailures);
        Assert.Equal(0, injector.EventsInjected);
    }
}
