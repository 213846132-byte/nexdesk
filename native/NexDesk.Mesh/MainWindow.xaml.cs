using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using NexDesk.Mesh.ViewModels;

namespace NexDesk.Mesh
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _vm;
        private Forms.NotifyIcon? _tray;
        private bool _forceExit;
        private bool _trayHintShown;

        public MainWindow()
        {
            InitializeComponent();
            _vm = new MainViewModel(Dispatcher);
            DataContext = _vm;

            _vm.PropertyChanged += OnViewModelPropertyChanged;
            SourceInitialized += OnSourceInitialized;
            Activated += (_, _) => _vm.OfferClipboardInvite();
            StateChanged += OnWindowStateChanged;
            Closing += OnWindowClosing;

            InitializeTray();
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // Windows 11 dark titlebar & rounded window corners.
            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
            int corner = 2 /* DWMWCP_ROUND */;
            _ = DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref corner, sizeof(int));
        }

        private void InitializeTray()
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开 NexDesk 联机", null, (_, _) => Dispatcher.BeginInvoke(RestoreFromTray));
            menu.Items.Add("复制本机虚拟 IP", null, (_, _) => Dispatcher.BeginInvoke(() => _vm.CopyTextCommand.Execute(_vm.MyIp)));
            menu.Items.Add("复制当前邀请码", null, (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (_vm.CopyInviteCommand.CanExecute(null))
                {
                    _vm.CopyInviteCommand.Execute(null);
                }
            }));
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出（并断开虚拟局域网）", null, (_, _) => Dispatcher.BeginInvoke(ExitApplicationAsync));

            System.Drawing.Icon? icon = null;
            try
            {
                var uri = new Uri("pack://application:,,,/Assets/nexdesk-mesh.ico", UriKind.Absolute);
                var stream = Application.GetResourceStream(uri)?.Stream;
                if (stream != null)
                {
                    icon = new System.Drawing.Icon(stream);
                }
            }
            catch
            {
                // Fallback to system icon if resource load fails.
            }

            _tray = new Forms.NotifyIcon
            {
                Icon = icon ?? System.Drawing.SystemIcons.Application,
                Text = "NexDesk 联机",
                Visible = true,
                ContextMenuStrip = menu,
            };
            _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.LogText))
            {
                LogBox.ScrollToEnd();
            }
            if (_tray != null && (e.PropertyName is nameof(MainViewModel.State) or nameof(MainViewModel.MyIp) or nameof(MainViewModel.CurrentRoomTitle)))
            {
                string tip = _vm.TrayText;
                _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
        }

        private void OnWindowStateChanged(object? sender, EventArgs e)
        {
            bool maximized = WindowState == WindowState.Maximized;
            RootBorder.BorderThickness = maximized ? new Thickness(7) : new Thickness(1);
            MaxButton.Content = maximized ? "\uE923" : "\uE922";
        }

        public void RestoreFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }

        private async void OnWindowClosing(object? sender, CancelEventArgs e)
        {
            if (!_forceExit && _vm.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                if (!_trayHintShown && _tray != null)
                {
                    _trayHintShown = true;
                    _tray.ShowBalloonTip(
                        2400,
                        "NexDesk 联机仍在后台运行",
                        _vm.IsConnected ? $"虚拟局域网保持在线（{_vm.MyIp}），双击托盘图标可随时打开。" : "双击托盘图标可重新打开，右键可彻底退出。",
                        Forms.ToolTipIcon.Info);
                }
                return;
            }

            if (!_forceExit)
            {
                e.Cancel = true;
                await ExitApplicationAsync();
            }
        }

        private async System.Threading.Tasks.Task ExitApplicationAsync()
        {
            _forceExit = true;
            try
            {
                await _vm.ShutdownAsync();
            }
            finally
            {
                if (_vm.FirewallExitWarning is { } warning)
                    MessageBox.Show(warning, "NexDesk 联机防火墙", MessageBoxButton.OK, MessageBoxImage.Warning);
                _vm.Dispose();
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Dispose();
                    _tray = null;
                }
                Close();
                Application.Current.Shutdown(0);
            }
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void Maximize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    }
}
