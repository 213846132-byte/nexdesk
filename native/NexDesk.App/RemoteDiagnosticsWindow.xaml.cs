using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using NexDesk.App.Services;

namespace NexDesk.App;

public partial class RemoteDiagnosticsWindow : Window
{
    private readonly RemoteDiagnostics _diagnostics;
    private readonly CancellationTokenSource _lifetime = new();
    private RedactedDiagnosticReport? _report;

    internal RemoteDiagnosticsWindow(RemoteDiagnostics diagnostics)
    {
        _diagnostics = diagnostics;
        InitializeComponent();
        Loaded += async (_, _) => await InspectAsync(repair: false);
        Closed += (_, _) => _lifetime.Cancel();
    }

    private async Task InspectAsync(bool repair)
    {
        var cancellationToken = _lifetime.Token;
        Refresh.IsEnabled = Repair.IsEnabled = Export.IsEnabled = false;
        Status.Text = repair ? "正在恢复并复检…" : "正在检查…";
        try
        {
            if (repair)
            {
                var fix = await _diagnostics.FixAsync("restart_services", "", cancellationToken);
                Status.Text = fix.Message;
                ShowChecks(fix.Checks);
                _report = fix.Report;
            }
            else
            {
                var result = await _diagnostics.RunAsync(cancellationToken);
                ShowChecks(result.Checks);
                _report = result.Report;
                Status.Text = "检查完成。";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) { Status.Text = error.Message; }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                Refresh.IsEnabled = Repair.IsEnabled = true;
                Export.IsEnabled = _report != null;
            }
        }
    }

    private void ShowChecks(RemoteDiagnosticCheck[] checks)
    {
        Results.Text = string.Join("\n\n", checks.Select(check =>
            $"[{check.Status.ToUpperInvariant()}] {check.Label}\n{check.Detail}" +
            (check.Guide == null ? "" : "\n" + check.Guide)));
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await InspectAsync(repair: false);
    private async void Repair_Click(object sender, RoutedEventArgs e) => await InspectAsync(repair: true);

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_report == null) return;
        var dialog = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "nexdesk-diagnostics.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await File.WriteAllTextAsync(dialog.FileName, _report.ToJson(), _lifetime.Token);
            Status.Text = "已导出脱敏报告。";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = "无法保存报告，请选择可写目录。";
        }
    }

    private void ServiceSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "services.msc"))
                { UseShellExecute = true });
            Status.Text = "在 Windows 服务中查找 NexDesk Boot Presence，可查看状态、停止或禁用。";
        }
        catch (Win32Exception) { Status.Text = "无法打开 Windows 服务管理器。"; }
    }
}
