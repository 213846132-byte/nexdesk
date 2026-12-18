using System;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Pure, thread-safe state machine deciding whether the viewer is in relative game mouse-lock
/// mode. Handles both the smart automatic lock and the manual Ctrl+Alt+G override:
/// <list type="bullet">
/// <item><b>Automatic (default on):</b> while active (window focused + takeover enabled), the host
/// reporting <c>CursorPosMessage.Visible == false</c> (FPS / right-drag camera rotation) engages
/// relative lock; <c>Visible == true</c> releases it automatically.</item>
/// <item><b>Manual toggle:</b> Ctrl+Alt+G flips <see cref="ManualLocked"/>. While manually locked
/// the viewer stays locked regardless of remote cursor visibility until Ctrl+Alt+G is pressed
/// again or the manual lock is cleared by Ctrl+Alt+Home / focus loss.</item>
/// <item><b>Safety:</b> deactivating the arbiter (focus loss, minimize, close, takeover off)
/// clears the manual lock and makes <see cref="IsLocked"/> false immediately, so the system
/// cursor clip is always released.</item>
/// </list>
/// </summary>
public sealed class SmartMouseLockArbiter
{
    private readonly object _gate = new();
    private bool _autoLockEnabled = true;
    private bool _manualLocked;
    private bool _remoteCursorHidden;
    private bool _active;

    public bool AutoLockEnabled
    {
        get { lock (_gate) return _autoLockEnabled; }
        set { lock (_gate) _autoLockEnabled = value; }
    }

    public bool ManualLocked
    {
        get { lock (_gate) return _manualLocked; }
    }

    public bool RemoteCursorHidden
    {
        get { lock (_gate) return _remoteCursorHidden; }
    }

    /// <summary>True while the window is focused and keyboard/mouse takeover is enabled.</summary>
    public bool Active
    {
        get { lock (_gate) return _active; }
    }

    /// <summary>Effective lock decision; drives ClipCursor + relative mouse deltas.</summary>
    public bool IsLocked
    {
        get { lock (_gate) return IsLockedLocked(); }
    }

    private bool IsLockedLocked()
        => _active && (_manualLocked || (_autoLockEnabled && _remoteCursorHidden));

    /// <summary>
    /// Activates / deactivates the arbiter. Deactivation clears the manual lock so a lost focus can
    /// never leave a sticky manual lock behind; the remote-hidden auto state is preserved so
    /// refocusing into a game re-engages relative lock automatically.
    /// </summary>
    public bool SetActive(bool active)
    {
        lock (_gate)
        {
            if (_active == active)
                return IsLockedLocked();
            _active = active;
            if (!active)
                _manualLocked = false;
            return IsLockedLocked();
        }
    }

    /// <summary>Flips the manual game lock (Ctrl+Alt+G) and returns the new effective lock state.</summary>
    public bool ToggleManualLock()
    {
        lock (_gate)
        {
            _manualLocked = !_manualLocked;
            return IsLockedLocked();
        }
    }

    public bool ClearManualLock()
    {
        lock (_gate)
        {
            _manualLocked = false;
            return IsLockedLocked();
        }
    }

    /// <summary>Updates remote cursor visibility; returns the new effective lock state.</summary>
    public bool SetRemoteCursorVisible(bool visible)
    {
        lock (_gate)
        {
            _remoteCursorHidden = !visible;
            return IsLockedLocked();
        }
    }

    /// <summary>Enables / disables the smart automatic lock; returns the new effective lock state.</summary>
    public bool SetAutoLockEnabled(bool enabled)
    {
        lock (_gate)
        {
            _autoLockEnabled = enabled;
            return IsLockedLocked();
        }
    }

    /// <summary>Resets every state field (auto lock stays at its configured value).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _manualLocked = false;
            _remoteCursorHidden = false;
            _active = false;
        }
    }
}
