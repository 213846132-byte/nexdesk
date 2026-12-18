using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace NexDesk.Stream.Viewer;

/// <summary>
/// Thin Win32 <c>SetWindowsHookEx(WH_KEYBOARD_LL, ...)</c> driver around
/// <see cref="KeyboardTakeoverRouter"/>.
/// <para>
/// Hard real-time rule: the hook callback never performs blocking I/O, HMAC encoding, socket
/// <c>sendto</c>, or waits on the input sender's lock. It extracts KBDLLHOOKSTRUCT, asks the pure
/// router for an O(1) decision, and for forwarded keys / ReleaseAll only enqueues a tiny struct
/// into a bounded queue (lock-free ConcurrentQueue + AutoResetEvent). A dedicated high-priority
/// background input thread drains the queue and calls <see cref="ViewerInputSender"/>.
/// </para>
/// <para>
/// Reserved hotkeys still post <see cref="LocalActionRequested"/> immediately from the callback;
/// the window owner only wraps it in <c>Control.BeginInvoke</c> so it returns at once too. The hook
/// must be installed on the UI thread that pumps window messages; the owner uninstalls it
/// immediately on focus loss / minimize / close.
/// </para>
/// </summary>
public sealed class LowLevelKeyboardHook : IDisposable
{
    private const int MaxQueuedEvents = 4096;

    private enum DispatchKind : byte
    {
        Key = 1,
        ReleaseAll = 2,
    }

    private readonly struct DispatchItem
    {
        public DispatchKind Kind { get; init; }
        public KeyboardRouteDecision Decision { get; init; }
        public bool SendDuplicate { get; init; }
    }

    private readonly KeyboardTakeoverRouter _router;
    private readonly ViewerInputSender? _sender;
    private readonly ViewerNativeMethods.LowLevelKeyboardProc _proc; // kept alive for the native hook
    private readonly ConcurrentQueue<DispatchItem> _dispatchQueue = new();
    private readonly AutoResetEvent _dispatchSignal = new(false);
    private readonly Thread _dispatchThread;
    private IntPtr _hookHandle;
    private volatile bool _disposed;
    private volatile bool _stopDispatch;
    private int _queuedDispatchCount;
    private int _lastWin32Error;
    private long _callbackCount;
    private long _swallowedCount;
    private long _dispatchedCount;
    private long _droppedDispatchCount;
    private long _dispatchErrors;
    private long _localActionErrors;

    public LowLevelKeyboardHook(KeyboardTakeoverRouter router, ViewerInputSender? sender = null)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _sender = sender;
        _proc = HookProc;
        _dispatchThread = new Thread(DispatchLoop)
        {
            IsBackground = true,
            Name = "NexDesk.Stream.Viewer.InputDispatch",
            Priority = ThreadPriority.AboveNormal,
        };
        _dispatchThread.Start();
    }

    public bool IsInstalled => _hookHandle != IntPtr.Zero;
    public int LastWin32Error => Volatile.Read(ref _lastWin32Error);
    public long CallbackCount => Interlocked.Read(ref _callbackCount);
    public long SwallowedCount => Interlocked.Read(ref _swallowedCount);
    public long DispatchedCount => Interlocked.Read(ref _dispatchedCount);
    public long DroppedDispatchCount => Interlocked.Read(ref _droppedDispatchCount);
    public long DispatchErrors => Interlocked.Read(ref _dispatchErrors);
    public long LocalActionErrors => Interlocked.Read(ref _localActionErrors);
    public int PendingDispatchCount => Volatile.Read(ref _queuedDispatchCount);

    /// <summary>
    /// Invoked synchronously inside the hook callback for reserved hotkeys. The owner must only
    /// post work (for example Control.BeginInvoke) and return at once; the actual ReleaseAll is
    /// queued to the background input dispatcher.
    /// </summary>
    public Action<KeyboardLocalAction>? LocalActionRequested { get; set; }

    /// <summary>Optional observer invoked on the dispatcher thread for each forwarded key decision.</summary>
    public Action<KeyboardRouteDecision>? KeyForwarded { get; set; }

    /// <summary>Installs the WH_KEYBOARD_LL hook on the calling (UI) thread. Idempotent.</summary>
    public bool Install()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(LowLevelKeyboardHook));
        if (_hookHandle != IntPtr.Zero)
            return true;

        IntPtr module = ViewerNativeMethods.GetModuleHandle(null);
        IntPtr handle = ViewerNativeMethods.SetWindowsHookEx(ViewerNativeMethods.WH_KEYBOARD_LL, _proc, module, 0);
        if (handle == IntPtr.Zero)
        {
            Volatile.Write(ref _lastWin32Error, Marshal.GetLastWin32Error());
            return false;
        }
        Volatile.Write(ref _lastWin32Error, 0);
        _hookHandle = handle;
        return true;
    }

    /// <summary>Uninstalls the hook immediately (idempotent, never blocks).</summary>
    public void Uninstall()
    {
        IntPtr handle = _hookHandle;
        if (handle == IntPtr.Zero)
            return;
        _hookHandle = IntPtr.Zero;
        try
        {
            ViewerNativeMethods.UnhookWindowsHookEx(handle);
        }
        catch
        {
            // Unhook failures must never break window teardown.
        }
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            try
            {
                int msg = wParam.ToInt32();
                bool isDown = msg == ViewerNativeMethods.WM_KEYDOWN || msg == ViewerNativeMethods.WM_SYSKEYDOWN;
                bool isUp = msg == ViewerNativeMethods.WM_KEYUP || msg == ViewerNativeMethods.WM_SYSKEYUP;
                if (isDown || isUp)
                {
                    Interlocked.Increment(ref _callbackCount);
                    ViewerNativeMethods.KbdLlHookStruct data = Marshal.PtrToStructure<ViewerNativeMethods.KbdLlHookStruct>(lParam);
                    var ev = new KeyboardHookEvent
                    {
                        VirtualKey = data.VkCode,
                        ScanCode = data.ScanCode,
                        Flags = data.Flags,
                    };
                    if (ProcessHookEvent(in ev))
                        return (IntPtr)1;
                }
            }
            catch
            {
                // A hook callback must never throw into user32: fall through to the next hook.
            }
        }
        return ViewerNativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    /// <summary>Test seam: feeds one synthetic event through the exact callback decision path.</summary>
    internal bool ProcessHookEventForTest(in KeyboardHookEvent ev) => ProcessHookEvent(in ev);

    /// <summary>
    /// O(1) callback body: route the key, and when swallowed only enqueue (never send inline).
    /// Returns true when the key must be swallowed.
    /// </summary>
    private bool ProcessHookEvent(in KeyboardHookEvent ev)
    {
        KeyboardRouteDecision decision = _router.Route(in ev);
        if (!decision.Swallow)
            return false;

        // Once Route decided to swallow, this key must stay swallowed even if a later callback,
        // enqueue or local-action notification throws (m9: never silently leak it to local apps).
        Interlocked.Increment(ref _swallowedCount);
        switch (decision.Action)
        {
            case KeyboardRouteAction.SwallowAndSend:
                try
                {
                    EnqueueDispatch(new DispatchItem
                    {
                        Kind = DispatchKind.Key,
                        Decision = decision,
                    });
                }
                catch
                {
                    Interlocked.Increment(ref _dispatchErrors);
                }
                break;

            case KeyboardRouteAction.SwallowLocalAction:
                if (decision.ReleaseAllFirst)
                {
                    try
                    {
                        EnqueueDispatch(new DispatchItem
                        {
                            Kind = DispatchKind.ReleaseAll,
                            SendDuplicate = true,
                        });
                    }
                    catch
                    {
                        Interlocked.Increment(ref _dispatchErrors);
                    }
                }
                try
                {
                    LocalActionRequested?.Invoke(decision.LocalAction);
                }
                catch
                {
                    Interlocked.Increment(ref _localActionErrors);
                }
                break;

            case KeyboardRouteAction.Swallow:
            default:
                break;
        }
        return true;
    }

    private void EnqueueDispatch(in DispatchItem item)
    {
        if (_stopDispatch)
            return;
        int queued = Interlocked.Increment(ref _queuedDispatchCount);
        if (queued > MaxQueuedEvents)
        {
            Interlocked.Decrement(ref _queuedDispatchCount);
            Interlocked.Increment(ref _droppedDispatchCount);
            return;
        }
        _dispatchQueue.Enqueue(item);
        try
        {
            _dispatchSignal.Set();
        }
        catch (ObjectDisposedException)
        {
            // Hook is being disposed.
        }
    }

    private void DispatchLoop()
    {
        while (true)
        {
            while (_dispatchQueue.TryDequeue(out DispatchItem item))
            {
                Interlocked.Decrement(ref _queuedDispatchCount);
                if (_stopDispatch)
                    continue;
                ExecuteDispatch(in item);
                if (_stopDispatch)
                    return;
            }
            if (_stopDispatch)
                return;
            try
            {
                _dispatchSignal.WaitOne();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }

    private void ExecuteDispatch(in DispatchItem item)
    {
        try
        {
            if (item.Kind == DispatchKind.ReleaseAll)
            {
                _sender?.ReleaseAll(sendDuplicate: item.SendDuplicate);
            }
            else
            {
                KeyboardRouteDecision decision = item.Decision;
                KeyForwarded?.Invoke(decision);
                _sender?.SendKey(decision.ScanCode, decision.Extended, decision.Down);
            }
            Interlocked.Increment(ref _dispatchedCount);
        }
        catch
        {
            // Never let a sender / observer exception kill the dispatcher thread.
            Interlocked.Increment(ref _dispatchErrors);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Uninstall();
        LocalActionRequested = null;
        KeyForwarded = null;
        _stopDispatch = true;
        try
        {
            _dispatchSignal.Set();
        }
        catch (ObjectDisposedException)
        {
            // Already signaled / disposed.
        }
        if (Thread.CurrentThread != _dispatchThread)
        {
            try
            {
                _dispatchThread.Join(200);
            }
            catch
            {
                // Ignore join failures during teardown.
            }
        }
        try
        {
            _dispatchSignal.Dispose();
        }
        catch
        {
            // Ignore signal teardown races.
        }
    }
}
