using System;
using System.Threading;
using System.Windows;

namespace NexDesk.App;

public partial class App : Application
{
    private const string InstanceName = @"Local\NexDesk.App.SingleInstance.v1";
    private const string WakeName = @"Local\NexDesk.App.ShowWindow.v1";
    private Mutex? _instance;
    private EventWaitHandle? _wake;
    private RegisteredWaitHandle? _wakeRegistration;
    private bool _ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            MessageBox.Show("NexDesk 需要 Windows 10 1809 或更高版本。", "NexDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // Open the wake event before claiming the mutex so a concurrent launch can always signal it.
        _wake = new EventWaitHandle(false, EventResetMode.AutoReset, WakeName);
        _instance = new Mutex(false, InstanceName);
        try
        {
            if (!_instance.WaitOne(0))
            {
                _wake.Set();
                Shutdown();
                return;
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous process exited unexpectedly. This thread now owns the mutex.
        }
        _ownsInstance = true;

        var window = new MainWindow();
        MainWindow = window;
        Action restore = window.RestoreFromTray;
        _wakeRegistration = ThreadPool.RegisterWaitForSingleObject(
            _wake, (_, _) => Dispatcher.BeginInvoke(restore), null,
            Timeout.Infinite, executeOnlyOnce: false);
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wakeRegistration?.Unregister(null);
        _wake?.Dispose();
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
