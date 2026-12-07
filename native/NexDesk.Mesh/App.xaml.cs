using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace NexDesk.Mesh
{
    public partial class App : Application
    {
        private const string MutexName = "Local\\NexDesk.Mesh.SingleInstance.v1";
        private const string ShowEventName = "Local\\NexDesk.Mesh.ShowWindow.v1";

        private Mutex? _instanceMutex;
        private EventWaitHandle? _showEvent;
        private Thread? _showListener;
        private MainWindow? _mainWindow;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            bool createdNew;
            _instanceMutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                try
                {
                    using var existing = EventWaitHandle.OpenExisting(ShowEventName);
                    existing.Set();
                }
                catch
                {
                    // Existing instance hasn't created the event yet.
                }
                Shutdown(0);
                return;
            }

            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _showListener = new Thread(() =>
            {
                while (_showEvent != null && _showEvent.WaitOne())
                {
                    Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray());
                }
            })
            {
                IsBackground = true,
                Name = "SingleInstanceWake",
            };
            _showListener.Start();

            DispatcherUnhandledException += OnUnhandledException;

            _mainWindow = new MainWindow();
            MainWindow = _mainWindow;
            _mainWindow.Show();
        }

        private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                string logDir = Core.EasyTierEngine.LogDirectory;
                Directory.CreateDirectory(logDir);
                File.AppendAllText(
                    Path.Combine(logDir, "ui-crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}\r\n");
            }
            catch
            {
                // Ignore secondary failure.
            }
            MessageBox.Show(
                "NexDesk 联机遇到未处理的异常：\n" + e.Exception.Message,
                "NexDesk 联机",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            e.Handled = true;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _showEvent?.Dispose();
            _showEvent = null;
            try { _instanceMutex?.ReleaseMutex(); } catch { /* ignore */ }
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}
