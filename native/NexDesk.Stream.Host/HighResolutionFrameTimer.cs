using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace NexDesk.Stream.Host;

/// <summary>
/// High resolution waitable timer (CreateWaitableTimerExW with CREATE_WAITABLE_TIMER_HIGH_RESOLUTION)
/// used for frame pacing at 30/60/120/144 fps without changing global system timer resolution.
/// </summary>
internal sealed class HighResolutionFrameTimer : WaitHandle
{
    private const uint HighResolution = 0x00000002;
    private const uint SynchronizeAndModify = 0x00100002;

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle handle, ref long dueTime, int period, IntPtr completionRoutine, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

    public HighResolutionFrameTimer()
    {
        SafeWaitHandle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, SynchronizeAndModify);
    }

    public bool IsValid => !SafeWaitHandle.IsInvalid;

    private bool SetRelative100Ns(long delay)
    {
        if (SafeWaitHandle.IsInvalid)
            return false;
        long due = -Math.Max(1L, delay);
        return SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
    }

    /// <summary>Waits for a duration in Stopwatch ticks. Cancellation is checked in short chunks.</summary>
    public void WaitForTicks(long ticks, CancellationToken cancellationToken)
    {
        if (ticks <= 0 || cancellationToken.IsCancellationRequested)
            return;
        double ms = ticks * 1000.0 / Stopwatch.Frequency;
        WaitForMilliseconds(ms, cancellationToken);
    }

    /// <summary>Waits for a duration in milliseconds with high resolution. Cancellation is checked in short chunks.</summary>
    public void WaitForMilliseconds(double milliseconds, CancellationToken cancellationToken)
    {
        if (milliseconds <= 0 || cancellationToken.IsCancellationRequested)
            return;
        var watch = Stopwatch.StartNew();
        long targetTicks = (long)Math.Ceiling(milliseconds * Stopwatch.Frequency / 1000.0);
        while (!cancellationToken.IsCancellationRequested)
        {
            long remainingTicks = targetTicks - watch.ElapsedTicks;
            if (remainingTicks <= 0)
                break;
            double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
            // Wake at least every 8 ms so cancellation stays responsive even at low frame rates.
            double chunkMs = Math.Min(remainingMs, 8.0);
            long hundredNs = Math.Max(50L, (long)Math.Ceiling(chunkMs * 10_000.0));
            if (!SetRelative100Ns(hundredNs))
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(chunkMs)));
                continue;
            }
            WaitOne(Math.Max(1, (int)Math.Ceiling(chunkMs) + 1));
        }
    }

    /// <summary>Waits until <paramref name="dueTicks"/> (in Stopwatch ticks from <paramref name="watch"/>).</summary>
    public void WaitUntil(long dueTicks, Stopwatch watch, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            long remainingTicks = dueTicks - watch.ElapsedTicks;
            if (remainingTicks <= 0)
                break;
            WaitForTicks(remainingTicks, cancellationToken);
        }
    }
}
