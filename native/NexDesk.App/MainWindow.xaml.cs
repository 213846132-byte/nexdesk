using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32.SafeHandles;
using NexDesk.App.Services;
using Forms = System.Windows.Forms;

namespace NexDesk.App;

[SupportedOSPlatform("windows10.0.17763")]
public partial class MainWindow : Window
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly LocalServicesManager _services = new();
    private readonly RemoteDiagnostics _diagnostics;
    private Uri _gatewayPage = new($"http://127.0.0.1:{LocalServicesManager.DefaultGatewayPort}/?desktopApp=1");
    private readonly Forms.NotifyIcon _tray;
    private readonly Icon _trayIcon;
    private MeshApiServer? _mesh;
    private RemoteDiagnosticsWindow? _diagnosticsWindow;
    private Task? _startup;
    private FileStream? _installedRunLock;
    private Process? _setupProcess;
    private bool _closing;
    private bool _shutdownComplete;
    private static string InstallRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NexDesk");
    private static bool IsManagedInstall => string.Equals(AppContext.BaseDirectory.TrimEnd('\\'),
        Path.Combine(InstallRoot, "live", "app"), StringComparison.OrdinalIgnoreCase);

    public MainWindow()
    {
        _diagnostics = new RemoteDiagnostics(_services);
        InitializeComponent();
        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Loaded += (_, _) =>
        {
            bool firstStartup = _startup == null;
            BeginStartup();
            if (firstStartup && _installedRunLock != null) _ = CheckForUpdatesInBackgroundAsync();
        };

        var resource = Application.GetResourceStream(new Uri("Assets/nexdesk-mesh.ico", UriKind.Relative))!;
        using (resource.Stream)
        using (var icon = new Icon(resource.Stream))
        {
            _trayIcon = (Icon)icon.Clone();
        }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 NexDesk", null, (_, _) => RestoreFromTray());
        menu.Items.Add("本机远控诊断", null, (_, _) => ShowDiagnostics());
        menu.Items.Add("安装与更新", null, (_, _) => LaunchSetup(automatic: false));
        menu.Items.Add("退出", null, (_, _) => _ = ExitAsync());
        _tray = new Forms.NotifyIcon { Text = "NexDesk", Icon = _trayIcon, ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void EnableDarkTitleBar()
    {
        int enabled = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref enabled, sizeof(int));
    }

    private void BeginStartup()
    {
        if (!_closing && _startup is not { IsCompleted: false })
            _startup = StartAsync(_shutdown.Token);
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        var token = _shutdown.Token;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), token);
            while (!token.IsCancellationRequested)
            {
                LaunchSetup(automatic: true);
                await Task.Delay(TimeSpan.FromHours(24), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void LaunchSetup(bool automatic)
    {
        if (_closing) return;
        if (!IsManagedInstall)
        {
            if (!automatic)
                MessageBox.Show("当前从解压目录运行。请从官方 GitHub 发行页下载并打开 NexDesk.Setup.exe。\n\n" +
                    "https://github.com/sldgtr/nexdesk/releases", "NexDesk 安装与更新");
            return;
        }
        try
        {
            if (_setupProcess is { HasExited: false })
            {
                if (!automatic) MessageBox.Show("安装器或更新检查已经在运行。", "NexDesk 安装与更新");
                return;
            }
            string setup = Path.Combine(InstallRoot, "NexDesk.Setup.exe");
            RequireProtectedPath(new FileInfo(setup));
            using var binary = File.OpenRead(setup);
            RequireSingleLink(binary);
            var start = new ProcessStartInfo(setup) { WorkingDirectory = InstallRoot, UseShellExecute = false };
            if (automatic) start.ArgumentList.Add("--automatic");
            _setupProcess?.Dispose();
            _setupProcess = Process.Start(start);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            if (!automatic)
                MessageBox.Show($"无法打开安装器。{error.Message}\n请从 NexDesk 官方 GitHub 发行页下载安装器。",
                    "NexDesk 安装与更新");
        }
    }

    private static void RequireProtectedPath(FileSystemInfo entry)
    {
        const int writeMask = 0x500D0156;
        static bool Trusted(string? sid) => sid is "S-1-5-32-544" or "S-1-5-18" or
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        for (FileSystemInfo? current = entry; current != null; current = current switch
        {
            FileInfo file => file.Directory,
            DirectoryInfo directory => directory.Parent,
            _ => null,
        })
        {
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("安装路径缺失，或包含链接。");
            if (current is DirectoryInfo volume && volume.Parent == null) continue;
            var security = current is FileInfo fileInfo ? (FileSystemSecurity)fileInfo.GetAccessControl() :
                ((DirectoryInfo)current).GetAccessControl();
            var acl = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (!Trusted(acl.Owner?.Value) || acl.DiscretionaryAcl == null)
                throw new UnauthorizedAccessException("安装路径的所有者或权限无效。");
            foreach (GenericAce ace in acl.DiscretionaryAcl)
            {
                if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
                if (ace is not CommonAce rule || (rule.AceQualifier == AceQualifier.AccessAllowed &&
                    (rule.AccessMask & writeMask) != 0 && !Trusted(rule.SecurityIdentifier.Value)))
                    throw new UnauthorizedAccessException("安装路径允许非管理员写入。");
            }
        }
    }

    private void PrepareManagedRuntime()
    {
        if (!IsManagedInstall || _installedRunLock != null) return;
        string lockPath = Path.Combine(InstallRoot, "run.lock");
        RequireProtectedPath(new FileInfo(lockPath));
        if (File.Exists(Path.Combine(InstallRoot, "transaction")))
            throw new IOException("上次安装切换尚待恢复，请通过托盘“安装与更新”打开安装器处理。");
        try
        {
            var runLock = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { RequireSingleLink(runLock); }
            catch { runLock.Dispose(); throw; }
            _installedRunLock = runLock;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("安装器正在切换程序文件，请等待操作结束后重试。", error);
        }
        string easyTier = Path.Combine(AppContext.BaseDirectory, "easytier");
        Environment.SetEnvironmentVariable("NEXDESK_EASYTIER_DIR", easyTier);
        Environment.SetEnvironmentVariable("NEXDESK_EASYTIER_PATH", Path.Combine(easyTier, "easytier-core.exe"));
        Environment.SetEnvironmentVariable("NEXDESK_WINBRIDGE_PATH", Path.Combine(AppContext.BaseDirectory, "runtime", "NexDesk.WinBridge.exe"));
        Environment.SetEnvironmentVariable("NEXDESK_STREAM_HOST_PATH", Path.Combine(AppContext.BaseDirectory, "runtime", "NexDesk.Stream.Host.exe"));
        Environment.SetEnvironmentVariable("NEXDESK_STREAM_VIEWER_PATH", Path.Combine(AppContext.BaseDirectory, "runtime", "NexDesk.Stream.Viewer.exe"));
        Environment.SetEnvironmentVariable("NODE_OPTIONS", null);
        Environment.SetEnvironmentVariable("NODE_PATH", null);
        Environment.SetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", null);
    }

    private static void RequireSingleLink(FileStream file)
    {
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var information) ||
            information.NumberOfLinks != 1 || (information.Attributes & (int)FileAttributes.ReparsePoint) != 0)
            throw new IOException("受保护的安装文件包含链接，或无法确认其安全属性。");
    }

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        StartupText.Text = "正在启动…";
        Busy.Visibility = Visibility.Visible;
        Diagnostic.Visibility = Retry.Visibility = Visibility.Collapsed;
        try
        {
            PrepareManagedRuntime();
            if (_mesh == null)
            {
                var mesh = new MeshApiServer(_diagnostics);
                try { mesh.Start(); }
                catch
                {
                    await mesh.DisposeAsync();
                    throw;
                }
                _mesh = mesh;
            }
            if (!await _services.IsGatewayReadyAsync(cancellationToken))
                await _services.StartAsync(_mesh.Port, cancellationToken);
            _gatewayPage = new Uri(_services.GatewayUrl, "?desktopApp=1");
            cancellationToken.ThrowIfCancellationRequested();

            StartupText.Text = "正在加载界面…";
            if (Browser.CoreWebView2 == null)
            {
                string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexDesk", "webview2");
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: data).WaitAsync(cancellationToken);
                await Browser.EnsureCoreWebView2Async(environment).WaitAsync(cancellationToken);
                var core = Browser.CoreWebView2 ?? throw new InvalidOperationException("WebView2 初始化失败");
                core.NavigationStarting += (_, e) =>
                {
                    e.Cancel = !Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) ||
                        uri.GetLeftPart(UriPartial.Authority) != _gatewayPage.GetLeftPart(UriPartial.Authority);
                };
                core.WebMessageReceived += (_, args) =>
                {
                    const string prefix = "nexdesk:windows-signin:";
                    if (args.WebMessageAsJson.Length > 512 || !args.WebMessageAsJson.StartsWith("\"", StringComparison.Ordinal)) return;
                    string message = args.TryGetWebMessageAsString();
                    if (message.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        var source = args.Source;
                        // Leave the WebView event callback before opening a modal confirmation.
                        Dispatcher.BeginInvoke(new Action(() =>
                            WindowsSignIn.Request(this, _gatewayPage, source, message[prefix.Length..])));
                    }
                };
                core.NewWindowRequested += (_, e) => e.Handled = true;
            }

            await NavigateAsync(cancellationToken);
            Browser.Visibility = Visibility.Visible;
            Splash.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowStartupError("未检测到 WebView2 Runtime");
        }
        catch (Exception error)
        {
            ShowStartupError(error.Message);
        }
    }

    private void ShowStartupError(string message)
    {
        StartupText.Text = "NexDesk 启动失败";
        Diagnostic.Text = message;
        Busy.Visibility = Visibility.Collapsed;
        Diagnostic.Visibility = Retry.Visibility = Visibility.Visible;
    }

    private async Task NavigateAsync(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.IsSuccess && e.HttpStatusCode < 400)
                completion.TrySetResult(true);
            else
                completion.TrySetException(new InvalidOperationException(
                    $"无法加载控制台页面（HTTP {e.HttpStatusCode}，{e.WebErrorStatus}）。"));
        }
        Browser.NavigationCompleted += OnCompleted;
        try
        {
            var core = Browser.CoreWebView2 ?? throw new InvalidOperationException("WebView2 控制台尚未初始化。");
            core.Navigate(_gatewayPage.AbsoluteUri);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        finally { Browser.NavigationCompleted -= OnCompleted; }
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => BeginStartup();

    private void Diagnostics_Click(object sender, RoutedEventArgs e) => ShowDiagnostics();

    private void ShowDiagnostics()
    {
        if (_closing) return;
        RestoreFromTray();
        if (_diagnosticsWindow != null)
        {
            _diagnosticsWindow.Activate();
            return;
        }
        var window = new RemoteDiagnosticsWindow(_diagnostics) { Owner = this };
        _diagnosticsWindow = window;
        window.Closed += (_, _) => _diagnosticsWindow = null;
        window.Show();
    }

    internal void RestoreFromTray()
    {
        if (_closing) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_shutdownComplete) return;
        e.Cancel = true;
        if (_closing) return;
        if (_mesh?.MinimizeToTray ?? true) Hide();
        else _ = ExitAsync();
    }

    private async Task ExitAsync()
    {
        if (_closing) return;
        _closing = true;
        _diagnosticsWindow?.Close();
        _tray.Visible = false;
        Hide();
        _shutdown.Cancel();
        try
        {
            if (_startup != null) await _startup;
            try
            {
                var meshStop = _mesh?.DisposeAsync().AsTask() ?? Task.CompletedTask;
                await Task.WhenAll(meshStop, _services.StopAsync());
            }
            finally
            {
                if (_mesh?.FirewallExitWarning is { } warning)
                    System.Windows.MessageBox.Show(warning, "NexDesk 联机防火墙", MessageBoxButton.OK, MessageBoxImage.Warning);
                Browser.Dispose();
            }
        }
        finally
        {
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _trayIcon.Dispose();
            _installedRunLock?.Dispose();
            _setupProcess?.Dispose();
            _shutdown.Dispose();
            _shutdownComplete = true;
            Application.Current.Shutdown();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal int Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }
}
