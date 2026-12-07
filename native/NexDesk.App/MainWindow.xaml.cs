using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Microsoft.Web.WebView2.Core;
using NexDesk.App.Services;
using Forms = System.Windows.Forms;

namespace NexDesk.App;

[SupportedOSPlatform("windows10.0.17763")]
public partial class MainWindow : Window
{
    private static readonly Uri GatewayPage = new(LocalServicesManager.GatewayUrl, "?desktopApp=1");
    private readonly CancellationTokenSource _shutdown = new();
    private readonly LocalServicesManager _services = new();
    private readonly Forms.NotifyIcon _tray;
    private readonly Icon _trayIcon;
    private MeshApiServer? _mesh;
    private Task? _startup;
    private bool _closing;
    private bool _shutdownComplete;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => EnableDarkTitleBar();
        Loaded += (_, _) => BeginStartup();

        var resource = Application.GetResourceStream(new Uri("Assets/nexdesk-mesh.ico", UriKind.Relative))!;
        using (resource.Stream)
        using (var icon = new Icon(resource.Stream))
        {
            _trayIcon = (Icon)icon.Clone();
        }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 NexDesk", null, (_, _) => RestoreFromTray());
        menu.Items.Add("退出（停止远控与虚拟局域网）", null, (_, _) => _ = ExitAsync());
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

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        StartupText.Text = "正在启动 NexDesk 统一引擎…";
        Busy.Visibility = Visibility.Visible;
        Diagnostic.Visibility = Retry.Visibility = Visibility.Collapsed;
        try
        {
            if (_mesh == null)
            {
                var mesh = new MeshApiServer();
                try { mesh.Start(); }
                catch
                {
                    await mesh.DisposeAsync();
                    throw;
                }
                _mesh = mesh;
            }
            await _services.StartAsync(_mesh.Port, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            StartupText.Text = "正在加载 NexDesk 控制台…";
            if (Browser.CoreWebView2 == null)
            {
                string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexDesk", "webview2");
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: data).WaitAsync(cancellationToken);
                await Browser.EnsureCoreWebView2Async(environment).WaitAsync(cancellationToken);
                var core = Browser.CoreWebView2 ?? throw new InvalidOperationException("WebView2 控制台初始化失败。");
                core.NavigationStarting += (_, e) =>
                {
                    e.Cancel = !Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) ||
                        uri.GetLeftPart(UriPartial.Authority) != GatewayPage.GetLeftPart(UriPartial.Authority);
                };
                core.NewWindowRequested += (_, e) => e.Handled = true;
            }

            await NavigateAsync(cancellationToken);
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
            fade.Completed += (_, _) => Splash.Visibility = Visibility.Collapsed;
            Splash.BeginAnimation(OpacityProperty, fade);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowStartupError("未找到 Microsoft Edge WebView2 Runtime。请安装 WebView2 Runtime 后重试。");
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
            core.Navigate(GatewayPage.AbsoluteUri);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        finally { Browser.NavigationCompleted -= OnCompleted; }
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => BeginStartup();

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
            finally { Browser.Dispose(); }
        }
        finally
        {
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _trayIcon.Dispose();
            _shutdown.Dispose();
            _shutdownComplete = true;
            Application.Current.Shutdown();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
