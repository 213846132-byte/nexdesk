using System;
using System.Diagnostics;
using System.Threading;
using NexDesk.Stream.Viewer;
using Xunit;

namespace NexDesk.Stream.Tests;

public sealed class LowLevelKeyboardHookTests
{
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfUp = 0x80;
    private const uint VkLControl = 0xA2;
    private const uint VkLMenu = 0xA4;
    private const uint VkHome = 0x24;
    private const uint VkW = 0x57;

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        long start = Stopwatch.GetTimestamp();
        long timeoutTicks = (long)timeoutMs * Stopwatch.Frequency / 1000;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() - start >= timeoutTicks)
                return false;
            Thread.SpinWait(50);
        }
        return true;
    }

    private static double MeasureMs(Action action)
    {
        long start = Stopwatch.GetTimestamp();
        action();
        return (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
    }

    [Fact]
    public void M3_HookCallback_WithSlow200msSenderDelegate_ReturnsUnder5ms_WithoutBlocking()
    {
        int sendCalls = 0;
        using var sender = new ViewerInputSender(_ =>
        {
            Interlocked.Increment(ref sendCalls);
            Thread.Sleep(200);
            return true;
        }, startHeartbeat: false, moveCoalesceWindowMs: 0);

        var router = new KeyboardTakeoverRouter { TakeoverEnabled = true };
        using var hook = new LowLevelKeyboardHook(router, sender);

        // Warm up the callback path with an injected (pass-through, never queued) key.
        Assert.False(hook.ProcessHookEventForTest(KeyboardHookEvent.Create(VkW, 0x11, LlkhfInjected)));

        // Key-down: the callback only enqueues, while the dispatcher thread enters the 200 ms send.
        bool swallowedDown = false;
        double downMs = MeasureMs(() =>
            swallowedDown = hook.ProcessHookEventForTest(KeyboardHookEvent.Create(VkW, 0x11, 0)));
        Assert.True(swallowedDown);
        Assert.True(downMs < 5.0, $"Hook callback took {downMs:F2} ms on key-down (must stay < 5 ms).");
        Assert.True(WaitUntil(() => Volatile.Read(ref sendCalls) >= 1, 1000), "Dispatcher thread never entered the slow send delegate.");

        // Key-up arrives while the dispatcher is still blocked inside the 200 ms delegate.
        bool swallowedUp = false;
        double upMs = MeasureMs(() =>
            swallowedUp = hook.ProcessHookEventForTest(KeyboardHookEvent.Create(VkW, 0x11, LlkhfUp)));
        Assert.True(swallowedUp);
        Assert.True(upMs < 5.0, $"Hook callback took {upMs:F2} ms on key-up while sender was blocked (must stay < 5 ms).");
        Assert.True(hook.PendingDispatchCount >= 1, "Key-up should be queued while the sender is blocked.");

        // Both events are delivered asynchronously once the slow delegate returns.
        Assert.True(WaitUntil(() => hook.DispatchedCount >= 2 && Volatile.Read(ref sendCalls) >= 2 && sender.HeldKeyCount == 0, 5000),
            $"Expected asynchronous delivery of both key events; dispatched={hook.DispatchedCount}, sendCalls={sendCalls}, held={sender.HeldKeyCount}.");
        Assert.Equal(0, hook.PendingDispatchCount);
        Assert.Equal(0, hook.DroppedDispatchCount);
        Assert.Equal(2, hook.SwallowedCount);
    }

    [Fact]
    public void M9_HookCallback_WhenPostRouteLocalActionThrows_StillSwallowsKeyAndNeverLeaksToLocalApps()
    {
        using var sender = new ViewerInputSender(_ => true, startHeartbeat: false, moveCoalesceWindowMs: 0);
        var router = new KeyboardTakeoverRouter { TakeoverEnabled = true };
        using var hook = new LowLevelKeyboardHook(router, sender)
        {
            LocalActionRequested = _ => throw new InvalidOperationException("simulated UI callback failure"),
        };

        Assert.True(hook.ProcessHookEventForTest(KeyboardHookEvent.Create(VkLControl, 0x1D, 0)));
        Assert.True(hook.ProcessHookEventForTest(KeyboardHookEvent.Create(VkLMenu, 0x38, 0)));

        // Ctrl+Alt+Home decides SwallowLocalAction; the callback handler throws afterwards.
        bool swallowed = hook.ProcessHookEventForTest(KeyboardHookEvent.Create(VkHome, 0x47, 0));
        Assert.True(swallowed, "A swallowed hotkey must stay swallowed even when a later callback throws.");
        Assert.True(router.HotkeyChordActive);
        Assert.Equal(1, hook.LocalActionErrors);
        Assert.Equal(3, hook.SwallowedCount);
    }
}
