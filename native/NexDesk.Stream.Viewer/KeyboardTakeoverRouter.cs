using System;
using NexDesk.Stream.Core;

namespace NexDesk.Stream.Viewer;

/// <summary>Routing result for one low-level keyboard event.</summary>
public enum KeyboardRouteAction
{
    /// <summary>Do not swallow; let Windows / local applications process the key normally.</summary>
    PassThrough = 0,

    /// <summary>Swallow the key without forwarding or running a local action (hotkey chord tail).</summary>
    Swallow = 1,

    /// <summary>Swallow the key and forward the raw scan code / extended flag to the remote host.</summary>
    SwallowAndSend = 2,

    /// <summary>Swallow the key, run ReleaseAll first and execute a local viewer action.</summary>
    SwallowLocalAction = 3,
}

/// <summary>Local viewer actions triggered by reserved Ctrl+Alt+&lt;key&gt; hotkeys (never sent remotely).</summary>
public enum KeyboardLocalAction
{
    None = 0,
    ToggleTakeover = 1,
    ToggleMouseLock = 2,
    ToggleFullscreen = 3,
}

/// <summary>
/// Normalized low-level keyboard event (extracted from Win32 KBDLLHOOKSTRUCT by the hook, or built
/// directly by unit tests).
/// </summary>
public readonly struct KeyboardHookEvent
{
    /// <summary>Virtual key code (KBDLLHOOKSTRUCT.vkCode).</summary>
    public uint VirtualKey { get; init; }

    /// <summary>Hardware scan code (KBDLLHOOKSTRUCT.scanCode), independent of the local IME layout.</summary>
    public uint ScanCode { get; init; }

    /// <summary>KBDLLHOOKSTRUCT.flags (LLKHF_* bits).</summary>
    public uint Flags { get; init; }

    public bool IsKeyDown => (Flags & ViewerNativeMethods.LLKHF_UP) == 0;
    public bool IsExtended => (Flags & ViewerNativeMethods.LLKHF_EXTENDED) != 0;
    public bool IsInjected => (Flags & (ViewerNativeMethods.LLKHF_INJECTED | ViewerNativeMethods.LLKHF_LOWER_IL_INJECTED)) != 0;

    public static KeyboardHookEvent Create(uint virtualKey, uint scanCode, uint flags = 0)
        => new KeyboardHookEvent { VirtualKey = virtualKey, ScanCode = scanCode, Flags = flags };
}

/// <summary>Pure routing decision produced by <see cref="KeyboardTakeoverRouter"/>.</summary>
public readonly struct KeyboardRouteDecision
{
    public KeyboardRouteAction Action { get; init; }
    public KeyboardLocalAction LocalAction { get; init; }
    public bool ReleaseAllFirst { get; init; }
    public ushort ScanCode { get; init; }
    public bool Extended { get; init; }
    public bool Down { get; init; }

    public bool Swallow => Action != KeyboardRouteAction.PassThrough;
    public bool ForwardToRemote => Action == KeyboardRouteAction.SwallowAndSend;

    public static KeyboardRouteDecision PassThrough => new KeyboardRouteDecision { Action = KeyboardRouteAction.PassThrough };
}

/// <summary>
/// Pure, O(1), allocation-free keyboard takeover routing logic (no Win32 calls, fully unit-testable).
/// <para>
/// While <see cref="TakeoverEnabled"/> is true every non-injected key — ordinary keys, function
/// keys, Win, Alt+Tab, Alt+Esc, Alt+F4, Win+D, Ctrl+Esc, Ctrl+Shift+Esc, CapsLock, PrintScreen,
/// Space/Tab/Alt and IME keys — is swallowed locally and forwarded to the remote host using the raw
/// hardware scan code + extended flag from KBDLLHOOKSTRUCT (so the local IME never intercepts it).
/// </para>
/// <para>
/// Reserved local chords (never forwarded; caller must send ReleaseAll before executing the action):
/// <list type="bullet">
/// <item><c>Ctrl+Alt+Home</c>: toggle keyboard/mouse takeover on/off (works in both states so the
/// user can always escape back to the local machine and re-enter remote control).</item>
/// <item><c>Ctrl+Alt+G</c>: toggle relative game mouse lock (only while takeover is enabled).</item>
/// <item><c>Ctrl+Alt+F</c>: toggle borderless fullscreen (only while takeover is enabled).</item>
/// </list>
/// After a hotkey fires, the rest of the chord (key repeat and the key-up / modifier-up events) is
/// swallowed without forwarding until the trigger key and Ctrl/Alt are all released, so the host
/// never sees an unpaired key-up or a stray character.
/// </para>
/// </summary>
public sealed class KeyboardTakeoverRouter
{
    private const uint VkControl = 0x11;
    private const uint VkLControl = 0xA2;
    private const uint VkRControl = 0xA3;
    private const uint VkMenu = 0x12;
    private const uint VkLMenu = 0xA4;
    private const uint VkRMenu = 0xA5;
    private const uint VkHome = 0x24;
    private const uint VkG = 0x47;
    private const uint VkF = 0x46;

    private readonly object _gate = new();

    private bool _takeoverEnabled;
    // Idempotent modifier bitmaps: key-down sets 1, key-up clears 0. OS auto-repeat sends repeated
    // key-down events, so counters (+1/-1) would drift and leave Ctrl/Alt stuck after release.
    private bool _leftCtrl;
    private bool _rightCtrl;
    private bool _genericCtrl;
    private bool _leftAlt;
    private bool _rightAlt;
    private bool _genericAlt;

    private bool _hotkeyChordActive;
    private uint _hotkeyTriggerVk;
    private bool _hotkeyTriggerDown;

    private long _forwardedKeyCount;
    private long _hotkeyTriggerCount;
    private long _suppressedKeyCount;

    /// <summary>
    /// When true, non-injected keys are swallowed and forwarded to the remote host (except reserved
    /// hotkeys). When false, keys pass through locally except Ctrl+Alt+Home which re-enables takeover.
    /// The caller updates this after executing a <see cref="KeyboardLocalAction.ToggleTakeover"/>.
    /// </summary>
    public bool TakeoverEnabled
    {
        get { lock (_gate) return _takeoverEnabled; }
        set { lock (_gate) _takeoverEnabled = value; }
    }

    public bool CtrlDown { get { lock (_gate) return CtrlDownLocked; } }
    public bool AltDown { get { lock (_gate) return AltDownLocked; } }
    public bool HotkeyChordActive { get { lock (_gate) return _hotkeyChordActive; } }

    public long ForwardedKeyCount => System.Threading.Interlocked.Read(ref _forwardedKeyCount);
    public long HotkeyTriggerCount => System.Threading.Interlocked.Read(ref _hotkeyTriggerCount);
    public long SuppressedKeyCount => System.Threading.Interlocked.Read(ref _suppressedKeyCount);

    private bool CtrlDownLocked => _leftCtrl || _rightCtrl || _genericCtrl;
    private bool AltDownLocked => _leftAlt || _rightAlt || _genericAlt;

    /// <summary>
    /// Clears tracked modifier / chord state. Call whenever the low-level hook is installed or
    /// removed (focus changes can drop key-up events, so stale modifiers must never leak).
    /// </summary>
    public void ResetState()
    {
        lock (_gate)
        {
            _leftCtrl = _rightCtrl = _genericCtrl = false;
            _leftAlt = _rightAlt = _genericAlt = false;
            _hotkeyChordActive = false;
            _hotkeyTriggerVk = 0;
            _hotkeyTriggerDown = false;
        }
    }

    /// <summary>Routes one low-level keyboard event in O(1) with zero allocations.</summary>
    public KeyboardRouteDecision Route(in KeyboardHookEvent ev)
    {
        lock (_gate)
        {
            // Injected keys (SendInput / macro / automation) are ignored completely to prevent loops.
            if (ev.IsInjected)
                return KeyboardRouteDecision.PassThrough;

            uint vk = ev.VirtualKey;
            bool down = ev.IsKeyDown;
            UpdateModifiersLocked(vk, down);

            // Tail of an already-triggered hotkey chord: swallow everything until released.
            if (_hotkeyChordActive)
            {
                if (!down && vk == _hotkeyTriggerVk)
                    _hotkeyTriggerDown = false;
                if (!_hotkeyTriggerDown && !CtrlDownLocked && !AltDownLocked)
                    _hotkeyChordActive = false;
                System.Threading.Interlocked.Increment(ref _suppressedKeyCount);
                return new KeyboardRouteDecision { Action = KeyboardRouteAction.Swallow };
            }

            ushort scanCode = (ushort)(ev.ScanCode & InputKeyCode.ScanCodeMask);
            bool extended = ev.IsExtended;

            // Reserved escape / control hotkeys (never forwarded).
            if (down && CtrlDownLocked && AltDownLocked)
            {
                if (vk == VkHome)
                    return TriggerHotkeyLocked(vk, KeyboardLocalAction.ToggleTakeover, scanCode, extended);
                if (_takeoverEnabled && vk == VkG)
                    return TriggerHotkeyLocked(vk, KeyboardLocalAction.ToggleMouseLock, scanCode, extended);
                if (_takeoverEnabled && vk == VkF)
                    return TriggerHotkeyLocked(vk, KeyboardLocalAction.ToggleFullscreen, scanCode, extended);
            }

            if (!_takeoverEnabled)
                return KeyboardRouteDecision.PassThrough;

            System.Threading.Interlocked.Increment(ref _forwardedKeyCount);
            return new KeyboardRouteDecision
            {
                Action = KeyboardRouteAction.SwallowAndSend,
                ScanCode = scanCode,
                Extended = extended,
                Down = down,
            };
        }
    }

    private KeyboardRouteDecision TriggerHotkeyLocked(uint triggerVk, KeyboardLocalAction action, ushort scanCode, bool extended)
    {
        _hotkeyChordActive = true;
        _hotkeyTriggerVk = triggerVk;
        _hotkeyTriggerDown = true;
        System.Threading.Interlocked.Increment(ref _hotkeyTriggerCount);
        return new KeyboardRouteDecision
        {
            Action = KeyboardRouteAction.SwallowLocalAction,
            LocalAction = action,
            ReleaseAllFirst = true,
            ScanCode = scanCode,
            Extended = extended,
            Down = true,
        };
    }

    private void UpdateModifiersLocked(uint vk, bool down)
    {
        switch (vk)
        {
            case VkLControl: _leftCtrl = down; break;
            case VkRControl: _rightCtrl = down; break;
            case VkControl: _genericCtrl = down; break;
            case VkLMenu: _leftAlt = down; break;
            case VkRMenu: _rightAlt = down; break;
            case VkMenu: _genericAlt = down; break;
        }
    }
}
