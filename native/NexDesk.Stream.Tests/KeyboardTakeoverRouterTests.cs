using System;
using NexDesk.Stream.Viewer;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class KeyboardTakeoverRouterTests
{
    private const uint LlkhfExtended = 0x01;
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfLowerIlInjected = 0x02;
    private const uint LlkhfUp = 0x80;

    private const uint VkEscape = 0x1B;
    private const uint VkTab = 0x09;
    private const uint VkSpace = 0x20;
    private const uint VkHome = 0x24;
    private const uint VkLeft = 0x25;
    private const uint VkPrintScreen = 0x2C;
    private const uint VkDelete = 0x2E;
    private const uint VkF4 = 0x73;
    private const uint VkF1 = 0x70;
    private const uint VkF12 = 0x7B;
    private const uint VkG = 0x47;
    private const uint VkF = 0x46;
    private const uint VkD = 0x44;
    private const uint VkW = 0x57;
    private const uint VkCapsLock = 0x14;
    private const uint VkLShift = 0xA0;
    private const uint VkLControl = 0xA2;
    private const uint VkRControl = 0xA3;
    private const uint VkLMenu = 0xA4;
    private const uint VkRMenu = 0xA5;
    private const uint VkLWin = 0x5B;
    private const uint VkRWin = 0x5C;

    private static KeyboardHookEvent Down(uint vk, uint scan, bool extended = false)
        => KeyboardHookEvent.Create(vk, scan, extended ? LlkhfExtended : 0u);

    private static KeyboardHookEvent Up(uint vk, uint scan, bool extended = false)
        => KeyboardHookEvent.Create(vk, scan, (extended ? LlkhfExtended : 0u) | LlkhfUp);

    private static KeyboardTakeoverRouter CreateEnabledRouter()
    {
        var router = new KeyboardTakeoverRouter { TakeoverEnabled = true };
        return router;
    }

    private static void AssertForwarded(KeyboardRouteDecision decision, ushort scanCode, bool extended, bool down)
    {
        Assert.Equal(KeyboardRouteAction.SwallowAndSend, decision.Action);
        Assert.True(decision.Swallow);
        Assert.True(decision.ForwardToRemote);
        Assert.Equal(scanCode, decision.ScanCode);
        Assert.Equal(extended, decision.Extended);
        Assert.Equal(down, decision.Down);
        Assert.Equal(KeyboardLocalAction.None, decision.LocalAction);
        Assert.False(decision.ReleaseAllFirst);
    }

    private static void AssertSwallowedLocalAction(KeyboardRouteDecision decision, KeyboardLocalAction action)
    {
        Assert.Equal(KeyboardRouteAction.SwallowLocalAction, decision.Action);
        Assert.True(decision.Swallow);
        Assert.False(decision.ForwardToRemote);
        Assert.True(decision.ReleaseAllFirst);
        Assert.Equal(action, decision.LocalAction);
    }

    // ---------------------------------------------------------------------
    // Core takeover forwarding
    // ---------------------------------------------------------------------

    [Fact]
    public void Takeover_WinKeys_AreSwallowedAndForwardedWithRawScanCodes()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        KeyboardRouteDecision leftDown = router.Route(Down(VkLWin, 0x5B));
        AssertForwarded(leftDown, 0x5B, extended: false, down: true);
        KeyboardRouteDecision leftUp = router.Route(Up(VkLWin, 0x5B));
        AssertForwarded(leftUp, 0x5B, extended: false, down: false);

        KeyboardRouteDecision rightDown = router.Route(Down(VkRWin, 0x5C, extended: true));
        AssertForwarded(rightDown, 0x5C, extended: true, down: true);
        KeyboardRouteDecision rightUp = router.Route(Up(VkRWin, 0x5C, extended: true));
        AssertForwarded(rightUp, 0x5C, extended: true, down: false);

        Assert.Equal(4, router.ForwardedKeyCount);
        Assert.Equal(0, router.HotkeyTriggerCount);
    }

    [Fact]
    public void Takeover_SystemHotkeys_AltTab_AltF4_WinD_CtrlEsc_CtrlShiftEsc_AreForwardedNotConsumedLocally()
    {
        // Alt+Tab
        var router = CreateEnabledRouter();
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertForwarded(router.Route(Down(VkTab, 0x0F)), 0x0F, false, true);
        AssertForwarded(router.Route(Up(VkTab, 0x0F)), 0x0F, false, false);
        AssertForwarded(router.Route(Up(VkLMenu, 0x38)), 0x38, false, false);
        Assert.Equal(0, router.HotkeyTriggerCount);

        // Alt+F4
        router = CreateEnabledRouter();
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertForwarded(router.Route(Down(VkF4, 0x3E)), 0x3E, false, true);
        AssertForwarded(router.Route(Up(VkF4, 0x3E)), 0x3E, false, false);
        AssertForwarded(router.Route(Up(VkLMenu, 0x38)), 0x38, false, false);
        Assert.Equal(0, router.HotkeyTriggerCount);

        // Win+D
        router = CreateEnabledRouter();
        AssertForwarded(router.Route(Down(VkLWin, 0x5B)), 0x5B, false, true);
        AssertForwarded(router.Route(Down(VkD, 0x20)), 0x20, false, true);
        AssertForwarded(router.Route(Up(VkD, 0x20)), 0x20, false, false);
        AssertForwarded(router.Route(Up(VkLWin, 0x5B)), 0x5B, false, false);

        // Ctrl+Esc
        router = CreateEnabledRouter();
        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        AssertForwarded(router.Route(Down(VkEscape, 0x01)), 0x01, false, true);
        AssertForwarded(router.Route(Up(VkEscape, 0x01)), 0x01, false, false);
        AssertForwarded(router.Route(Up(VkLControl, 0x1D)), 0x1D, false, false);

        // Ctrl+Shift+Esc
        router = CreateEnabledRouter();
        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        AssertForwarded(router.Route(Down(VkLShift, 0x2A)), 0x2A, false, true);
        AssertForwarded(router.Route(Down(VkEscape, 0x01)), 0x01, false, true);
        AssertForwarded(router.Route(Up(VkEscape, 0x01)), 0x01, false, false);
        AssertForwarded(router.Route(Up(VkLShift, 0x2A)), 0x2A, false, false);
        AssertForwarded(router.Route(Up(VkLControl, 0x1D)), 0x1D, false, false);
        Assert.Equal(0, router.HotkeyTriggerCount);
    }

    [Fact]
    public void Takeover_OrdinaryKeys_SpaceTabAltCapsLockPrintScreen_AreForwarded()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();
        AssertForwarded(router.Route(Down(VkSpace, 0x39)), 0x39, false, true);
        AssertForwarded(router.Route(Down(VkTab, 0x0F)), 0x0F, false, true);
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertForwarded(router.Route(Down(VkRMenu, 0x38, extended: true)), 0x38, true, true);
        AssertForwarded(router.Route(Down(VkCapsLock, 0x3A)), 0x3A, false, true);
        AssertForwarded(router.Route(Down(VkPrintScreen, 0x37)), 0x37, false, true);
        AssertForwarded(router.Route(Down(VkW, 0x11)), 0x11, false, true);
        // IME-related physical key (e.g. Hanja / conversion) is forwarded by raw scan code, never
        // intercepted by the local Chinese IME.
        AssertForwarded(router.Route(Down(0x19, 0x72)), 0x72, false, true);
    }

    [Fact]
    public void Takeover_ExtendedKeys_PreserveExtendedFlagAndScanCode()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        AssertForwarded(router.Route(Down(VkDelete, 0x53, extended: true)), 0x53, true, true);
        AssertForwarded(router.Route(Up(VkDelete, 0x53, extended: true)), 0x53, true, false);
        AssertForwarded(router.Route(Down(VkLeft, 0x4B, extended: true)), 0x4B, true, true);
        AssertForwarded(router.Route(Up(VkLeft, 0x4B, extended: true)), 0x4B, true, false);
        AssertForwarded(router.Route(Down(VkRControl, 0x1D, extended: true)), 0x1D, true, true);
        AssertForwarded(router.Route(Up(VkRControl, 0x1D, extended: true)), 0x1D, true, false);
        // Same scan code without the extended flag (left Ctrl) must stay non-extended.
        AssertForwarded(router.Route(Down(VkLControl, 0x1D, extended: false)), 0x1D, false, true);
        AssertForwarded(router.Route(Up(VkLControl, 0x1D, extended: false)), 0x1D, false, false);

        // All function keys F1..F12 are forwarded (not reserved locally).
        for (uint vk = VkF1; vk <= VkF12; vk++)
        {
            ushort scan = (ushort)(0x3B + (vk - VkF1));
            AssertForwarded(router.Route(Down(vk, scan)), scan, false, true);
            AssertForwarded(router.Route(Up(vk, scan)), scan, false, false);
        }
    }

    [Fact]
    public void InjectedKeys_AreIgnored_EvenWhenTakeoverEnabled_AndNeverTriggerHotkeys()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        KeyboardRouteDecision winInjected = router.Route(KeyboardHookEvent.Create(VkLWin, 0x5B, LlkhfInjected));
        Assert.Equal(KeyboardRouteAction.PassThrough, winInjected.Action);
        Assert.False(winInjected.Swallow);

        KeyboardRouteDecision gInjected = router.Route(KeyboardHookEvent.Create(VkG, 0x22, LlkhfInjected));
        Assert.Equal(KeyboardRouteAction.PassThrough, gInjected.Action);

        // Lower-integrity injected flag is also ignored.
        KeyboardRouteDecision lowerIl = router.Route(KeyboardHookEvent.Create(VkW, 0x11, LlkhfLowerIlInjected));
        Assert.Equal(KeyboardRouteAction.PassThrough, lowerIl.Action);

        // An injected Ctrl+Alt+Home chain must not toggle anything.
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(KeyboardHookEvent.Create(VkLControl, 0x1D, LlkhfInjected)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(KeyboardHookEvent.Create(VkLMenu, 0x38, LlkhfInjected)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(KeyboardHookEvent.Create(VkHome, 0x47, LlkhfInjected)).Action);

        Assert.Equal(0, router.HotkeyTriggerCount);
        Assert.Equal(0, router.ForwardedKeyCount);
        Assert.False(router.CtrlDown);
        Assert.False(router.AltDown);
    }

    // ---------------------------------------------------------------------
    // Reserved escape / control hotkeys
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(VkHome, 0x47, KeyboardLocalAction.ToggleTakeover)]
    [InlineData(VkG, 0x22, KeyboardLocalAction.ToggleMouseLock)]
    [InlineData(VkF, 0x21, KeyboardLocalAction.ToggleFullscreen)]
    public void Hotkeys_CtrlAltPlusKey_TriggerLocalActionWithReleaseAllFirst_AndNeverForwardTheHotkey(uint triggerVk, uint triggerScan, KeyboardLocalAction expectedAction)
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        // Ctrl and Alt themselves are ordinary held modifiers and are forwarded normally.
        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        Assert.True(router.CtrlDown && router.AltDown);

        KeyboardRouteDecision trigger = router.Route(Down(triggerVk, triggerScan));
        AssertSwallowedLocalAction(trigger, expectedAction);
        Assert.Equal((ushort)triggerScan, trigger.ScanCode);
        Assert.True(router.HotkeyChordActive);
        Assert.Equal(1, router.HotkeyTriggerCount);
        long forwardedAfterTrigger = router.ForwardedKeyCount;

        // Auto-repeat of the trigger key is swallowed, not forwarded, and does not re-trigger.
        KeyboardRouteDecision repeat = router.Route(Down(triggerVk, triggerScan));
        Assert.Equal(KeyboardRouteAction.Swallow, repeat.Action);
        Assert.False(repeat.ForwardToRemote);
        Assert.Equal(1, router.HotkeyTriggerCount);

        // Chord tail: trigger up, Alt up, Ctrl up are all swallowed without forwarding.
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(triggerVk, triggerScan)).Action);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLMenu, 0x38)).Action);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLControl, 0x1D)).Action);
        Assert.False(router.HotkeyChordActive);
        Assert.Equal(forwardedAfterTrigger, router.ForwardedKeyCount);

        // Next normal key forwards again.
        AssertForwarded(router.Route(Down(VkW, 0x11)), 0x11, false, true);
        Assert.Equal(forwardedAfterTrigger + 1, router.ForwardedKeyCount);
    }

    [Fact]
    public void Hotkeys_RequireBothCtrlAndAlt_OtherwiseKeysForwardNormally()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        // Ctrl + Home (no Alt) is a normal forward.
        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        AssertForwarded(router.Route(Down(VkHome, 0x47)), 0x47, false, true);
        AssertForwarded(router.Route(Up(VkHome, 0x47)), 0x47, false, false);
        AssertForwarded(router.Route(Up(VkLControl, 0x1D)), 0x1D, false, false);
        Assert.Equal(0, router.HotkeyTriggerCount);

        // Alt + G (no Ctrl) is a normal forward.
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertForwarded(router.Route(Down(VkG, 0x22)), 0x22, false, true);
        AssertForwarded(router.Route(Up(VkG, 0x22)), 0x22, false, false);
        AssertForwarded(router.Route(Up(VkLMenu, 0x38)), 0x38, false, false);
        Assert.Equal(0, router.HotkeyTriggerCount);

        // Right Alt (extended) + Ctrl also forms the chord.
        AssertForwarded(router.Route(Down(VkRControl, 0x1D, extended: true)), 0x1D, true, true);
        AssertForwarded(router.Route(Down(VkRMenu, 0x38, extended: true)), 0x38, true, true);
        AssertSwallowedLocalAction(router.Route(Down(VkG, 0x22)), KeyboardLocalAction.ToggleMouseLock);
    }

    [Fact]
    public void Hotkey_CtrlAltHome_TogglesTakeoverOff_ThenBackOn_FromDisabledPassThroughState()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        // Disable takeover as the window would after Ctrl+Alt+Home ToggleTakeover.
        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertSwallowedLocalAction(router.Route(Down(VkHome, 0x47)), KeyboardLocalAction.ToggleTakeover);
        router.TakeoverEnabled = false;
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkHome, 0x47)).Action);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLMenu, 0x38)).Action);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLControl, 0x1D)).Action);

        // Takeover disabled: ordinary keys and system shortcuts pass through to the local machine.
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Down(VkLWin, 0x5B)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Up(VkLWin, 0x5B)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Down(VkW, 0x11)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Up(VkW, 0x11)).Action);

        // Ctrl+Alt+G / Ctrl+Alt+F are not reserved while takeover is off (local apps receive them).
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Down(VkLControl, 0x1D)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Down(VkLMenu, 0x38)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Down(VkG, 0x22)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Up(VkG, 0x22)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Up(VkLMenu, 0x38)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Up(VkLControl, 0x1D)).Action);

        // Ctrl+Alt+Home still works while takeover is off and re-enables it.
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Down(VkLControl, 0x1D)).Action);
        Assert.Equal(KeyboardRouteAction.PassThrough, router.Route(Down(VkLMenu, 0x38)).Action);
        KeyboardRouteDecision reEnable = router.Route(Down(VkHome, 0x47));
        AssertSwallowedLocalAction(reEnable, KeyboardLocalAction.ToggleTakeover);
        router.TakeoverEnabled = true;
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkHome, 0x47)).Action);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLMenu, 0x38)).Action);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLControl, 0x1D)).Action);

        long forwardedBefore = router.ForwardedKeyCount;
        AssertForwarded(router.Route(Down(VkW, 0x11)), 0x11, false, true);
        Assert.Equal(forwardedBefore + 1, router.ForwardedKeyCount);
    }

    [Fact]
    public void ResetState_ClearsStaleModifiersAfterFocusChange()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        // Ctrl pressed, then the window loses focus (key-up never arrives).
        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        Assert.True(router.CtrlDown);
        router.ResetState();
        Assert.False(router.CtrlDown);
        Assert.False(router.AltDown);
        Assert.False(router.HotkeyChordActive);

        // After refocus, Alt+Home (without Ctrl) must forward, not trigger ToggleTakeover.
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertForwarded(router.Route(Down(VkHome, 0x47)), 0x47, false, true);
        Assert.Equal(0, router.HotkeyTriggerCount);
    }

    [Theory]
    [InlineData(VkLControl, 0x1D, false)]
    [InlineData(VkRControl, 0x1D, true)]
    [InlineData(0x11u, 0x1D, false)] // generic VK_CONTROL
    public void M2_CtrlAutoRepeatDown_ThenSingleUp_ClearsCtrlDown(uint modifierVk, uint scanCode, bool extended)
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();
        for (int i = 0; i < 5; i++)
            AssertForwarded(router.Route(Down(modifierVk, scanCode, extended)), (ushort)scanCode, extended, true);
        Assert.True(router.CtrlDown);
        Assert.False(router.AltDown);

        AssertForwarded(router.Route(Up(modifierVk, scanCode, extended)), (ushort)scanCode, extended, false);
        Assert.False(router.CtrlDown);
        Assert.False(router.AltDown);

        // Alt+Home must not be mistaken for Ctrl+Alt+Home after Ctrl was released.
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertForwarded(router.Route(Down(VkHome, 0x47)), 0x47, false, true);
        AssertForwarded(router.Route(Up(VkHome, 0x47)), 0x47, false, false);
        AssertForwarded(router.Route(Up(VkLMenu, 0x38)), 0x38, false, false);
        Assert.Equal(0, router.HotkeyTriggerCount);
    }

    [Theory]
    [InlineData(VkLMenu, 0x38, false)]
    [InlineData(VkRMenu, 0x38, true)]
    [InlineData(0x12u, 0x38, false)] // generic VK_MENU
    public void M2_AltAutoRepeatDown_ThenSingleUp_ClearsAltDown(uint modifierVk, uint scanCode, bool extended)
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();
        for (int i = 0; i < 5; i++)
            AssertForwarded(router.Route(Down(modifierVk, scanCode, extended)), (ushort)scanCode, extended, true);
        Assert.True(router.AltDown);
        Assert.False(router.CtrlDown);

        AssertForwarded(router.Route(Up(modifierVk, scanCode, extended)), (ushort)scanCode, extended, false);
        Assert.False(router.AltDown);
        Assert.False(router.CtrlDown);

        // Ctrl+Home (no Alt) must not trigger ToggleTakeover after Alt was released.
        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        AssertForwarded(router.Route(Down(VkHome, 0x47)), 0x47, false, true);
        AssertForwarded(router.Route(Up(VkHome, 0x47)), 0x47, false, false);
        AssertForwarded(router.Route(Up(VkLControl, 0x1D)), 0x1D, false, false);
        Assert.Equal(0, router.HotkeyTriggerCount);
    }

    [Fact]
    public void M2_ActiveHotkeyChord_WithAutoRepeatedModifiers_ReleasesAfterAllKeysUp_AndWForwardsAgain()
    {
        KeyboardTakeoverRouter router = CreateEnabledRouter();

        AssertForwarded(router.Route(Down(VkLControl, 0x1D)), 0x1D, false, true);
        AssertForwarded(router.Route(Down(VkLMenu, 0x38)), 0x38, false, true);
        AssertSwallowedLocalAction(router.Route(Down(VkHome, 0x47)), KeyboardLocalAction.ToggleTakeover);
        Assert.True(router.HotkeyChordActive);

        // OS auto-repeat on both modifiers while the chord is active.
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Down(VkLControl, 0x1D)).Action);
            Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Down(VkLMenu, 0x38)).Action);
        }
        Assert.True(router.HotkeyChordActive);
        Assert.True(router.CtrlDown);
        Assert.True(router.AltDown);

        // Releasing the trigger and each modifier once must end the chord even after repeats.
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkHome, 0x47)).Action);
        Assert.True(router.HotkeyChordActive);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLMenu, 0x38)).Action);
        Assert.True(router.HotkeyChordActive);
        Assert.Equal(KeyboardRouteAction.Swallow, router.Route(Up(VkLControl, 0x1D)).Action);
        Assert.False(router.HotkeyChordActive);
        Assert.False(router.CtrlDown);
        Assert.False(router.AltDown);
        Assert.Equal(1, router.HotkeyTriggerCount);

        // Ordinary keys forward normally afterwards (W down/up).
        AssertForwarded(router.Route(Down(VkW, 0x11)), 0x11, false, true);
        AssertForwarded(router.Route(Up(VkW, 0x11)), 0x11, false, false);
    }

    [Fact]
    public void Decision_Flags_AreMutuallyConsistent()
    {
        KeyboardRouteDecision passThrough = KeyboardRouteDecision.PassThrough;
        Assert.False(passThrough.Swallow);
        Assert.False(passThrough.ForwardToRemote);
        Assert.Equal(KeyboardRouteAction.PassThrough, passThrough.Action);
    }
}
