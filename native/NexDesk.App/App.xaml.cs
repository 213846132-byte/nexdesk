using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using NexDesk.Mesh.Core;

namespace NexDesk.App;

public partial class App : Application
{
    private const string InstanceName = @"Global\NexDesk.Unified.SingleInstance.v1";
    private const string LocalInstanceName = @"Local\NexDesk.Unified.SingleInstance.v1";
    private const string WakeName = @"Local\NexDesk.App.ShowWindow.v1";

    private Mutex? _instance;
    private EventWaitHandle? _wake;
    private RegisteredWaitHandle? _wakeRegistration;
    private bool _ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            MessageBox.Show("NexDesk 需要 Windows 10 1809 或更高版本。", "NexDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        if (!TryAcquireSingleInstance())
        {
            WakeExistingInstance();
            Shutdown(0);
            return;
        }

        // Stop any legacy standalone NexDesk.Mesh.exe process so two EasyTier/WinTun engines never collide.
        StopLegacyMeshProcesses();

        var window = new MainWindow();
        MainWindow = window;
        Action restore = window.RestoreFromTray;
        if (_wake != null)
        {
            _wakeRegistration = ThreadPool.RegisterWaitForSingleObject(
                _wake, (_, _) => Dispatcher.BeginInvoke(restore), null,
                Timeout.Infinite, executeOnlyOnce: false);
        }
        window.Show();
    }

    private bool TryAcquireSingleInstance()
    {
        // Fast check: if another NexDesk.exe process is already alive, defer immediately.
        if (HasOtherNexDeskProcess())
        {
            return false;
        }

        // Try Global mutex first (works across sessions), falling back to Local if restricted.
        string[] candidates = { InstanceName, LocalInstanceName };
        foreach (string name in candidates)
        {
            try
            {
                bool createdNew;
                var mutex = new Mutex(initiallyOwned: true, name, out createdNew);
                if (!createdNew)
                {
                    // Wait briefly in case the previous instance is mid-exit.
                    bool acquired = false;
                    try
                    {
                        acquired = mutex.WaitOne(150);
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                    }
                    if (!acquired)
                    {
                        mutex.Dispose();
                        return false;
                    }
                }
                _instance = mutex;
                _ownsInstance = true;
                break;
            }
            catch (UnauthorizedAccessException)
            {
                // Another (elevated) NexDesk instance already owns this named mutex.
                return false;
            }
            catch
            {
                // Try the next scope name.
            }
        }

        if (!_ownsInstance)
        {
            return false;
        }

        try
        {
            _wake = new EventWaitHandle(false, EventResetMode.AutoReset, WakeName);
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated instance owns the wake handle — treat as already running.
            ReleaseMutexSafely();
            return false;
        }
        catch
        {
            _wake = null;
        }

        return true;
    }

    private static bool HasOtherNexDeskProcess()
    {
        try
        {
            int currentId = Environment.ProcessId;
            string currentName = Process.GetCurrentProcess().ProcessName;
            foreach (var proc in Process.GetProcessesByName(currentName))
            {
                using (proc)
                {
                    if (proc.Id != currentId && !proc.HasExited)
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Fall through to mutex guard.
        }
        return false;
    }

    private static void WakeExistingInstance()
    {
        // 1. Signal the named event if accessible.
        try
        {
            using var wake = EventWaitHandle.OpenExisting(WakeName);
            wake.Set();
        }
        catch
        {
            // Elevated/non-elevated boundary or starting up — fall back to Win32 window activation.
        }

        // 2. Also attempt to restore and focus the existing NexDesk window directly.
        try
        {
            int currentId = Environment.ProcessId;
            string currentName = Process.GetCurrentProcess().ProcessName;
            foreach (var proc in Process.GetProcessesByName(currentName))
            {
                using (proc)
                {
                    if (proc.Id == currentId || proc.HasExited) continue;
                    IntPtr hwnd = proc.MainWindowHandle;
                    if (hwnd != IntPtr.Zero)
                    {
                        ShowWindow(hwnd, 9 /* SW_RESTORE */);
                        SetForegroundWindow(hwnd);
                        break;
                    }
                }
            }
        }
        catch
        {
            // Best effort only; never show an error dialog on duplicate launch.
        }
    }

    private static void StopLegacyMeshProcesses()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("NexDesk.Mesh"))
            {
                using (proc)
                {
                    try
                    {
                        if (proc.HasExited) continue;
                        proc.CloseMainWindow();
                        if (!proc.WaitForExit(1500))
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                    catch
                    {
                        // Ignore permission/race errors.
                    }
                }
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            string logDir = EasyTierEngine.LogDirectory;
            Directory.CreateDirectory(logDir);
            File.AppendAllText(
                Path.Combine(logDir, "app-crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}{Environment.NewLine}");
        }
        catch
        {
            // Logging must not throw.
        }
        e.Handled = true;
    }

    private void ReleaseMutexSafely()
    {
        if (_ownsInstance)
        {
            try { _instance?.ReleaseMutex(); } catch { }
            _ownsInstance = false;
        }
        _instance?.Dispose();
        _instance = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wakeRegistration?.Unregister(null);
        _wake?.Dispose();
        ReleaseMutexSafely();
        base.OnExit(e);
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
