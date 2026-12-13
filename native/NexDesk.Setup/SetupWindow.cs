using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NexDesk.Setup;

internal sealed class SetupWindow : Form
{
    private readonly ManagedInstall _install;
    private readonly GitHubReleases _releases;
    private readonly Label _version = new() { AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(510, 0) };
    private readonly FlowLayoutPanel _actions = new() { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
    private readonly Button _update, _repair, _remove, _open;
    private readonly CheckBox _logon;
    private readonly string? _signedInUser;
    private CancellationTokenSource? _operation;

    internal SetupWindow(ManagedInstall install, GitHubReleases releases, PackageMetadata? offer, bool uninstall)
    {
        _install = install;
        _releases = releases;
        _signedInUser = LogonPreferences.SignedInUser();
        Text = "NexDesk 安装与更新";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont;
        ClientSize = new Size(555, 260);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        var layout = new TableLayoutPanel { Padding = new Padding(18), Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var title = new Label { AutoSize = true, Text = Text, Font = new Font(Font.FontFamily, 15), Margin = new Padding(0, 0, 0, 12) };
        _version.Margin = new Padding(0, 0, 0, 10);
        _actions.Margin = new Padding(0, 0, 0, 8);
        _status.Padding = new Padding(0, 3, 0, 0);
        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(_version, 0, 1);
        layout.Controls.Add(_actions, 0, 2);
        _logon = new CheckBox
        {
            Text = "Windows 登录后启动 NexDesk",
            AutoCheck = false,
            AutoSize = true,
            Margin = new Padding(2, 2, 0, 10)
        };
        _logon.Click += async (_, _) => await RunAsync(_ => ChangeLogonAsync());
        layout.Controls.Add(_logon, 0, 3);
        layout.Controls.Add(_status, 0, 4);
        Controls.Add(layout);
        _update = Add("检查更新", () => RunAsync(token => CheckAsync(offer: null, token)));
        _repair = Add("修复", () => RunAsync(RepairAsync));
        _remove = Add("卸载", () => RunAsync(_ => RemoveAsync()));
        _open = Add("打开 NexDesk", () => RunAsync(async _ =>
        {
            EnsureCompatible();
            SetStatus("正在校验程序文件…");
            await Task.Run(_install.OpenApp);
            SetStatus("已启动 NexDesk。");
        }));
        FormClosing += (_, args) =>
        {
            if (_operation == null) return;
            _operation.Cancel();
            args.Cancel = true;
            SetStatus("正在取消，请等待当前步骤收尾…");
        };
        RefreshButtons();
        SetStatus(Compatibility.AppError() ?? "安装和维护只使用 NexDesk 官方 GitHub 发行包。");
        Shown += async (_, _) =>
        {
            if (offer != null) await RunAsync(token => CheckAsync(offer, token));
            else if (uninstall) await RunAsync(_ => RemoveAsync());
        };
    }

    private Button Add(string text, Func<Task> action)
    {
        var button = new Button { Text = text, AutoSize = true, Padding = new Padding(4, 0, 4, 0) };
        button.Click += async (_, _) => await action();
        _actions.Controls.Add(button);
        return button;
    }

    private void RefreshButtons()
    {
        bool present = _install.IsPresent;
        var installed = _install.Installed();
        _version.Text = installed == null ? (present ? "安装有待恢复" : "尚未安装") : $"当前版本 {installed.Version.Text}";
        _update.Text = present ? "检查更新" : "安装";
        _open.Enabled = _repair.Enabled = _remove.Enabled = present;
        _logon.Enabled = installed != null && _signedInUser != null;
        _logon.Checked = _signedInUser != null && _install.LogonEnabled(_signedInUser);
        _logon.Text = installed != null && _signedInUser == null
            ? "Windows 登录后启动 NexDesk（当前会话无法识别登录账号）"
            : "Windows 登录后启动 NexDesk";
    }

    private void SetStatus(string message) => _status.Text = message;

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_operation != null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _actions.Enabled = false;
        _logon.Enabled = false;
        try { await action(operation.Token); }
        catch (OperationCanceledException) { SetStatus("操作已取消。"); }
        catch (Exception error)
        {
            SetStatus(error.Message);
            MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _operation = null;
            _actions.Enabled = true;
            try { RefreshButtons(); }
            catch (Exception error) { SetStatus(error.Message); }
        }
    }

    private static void EnsureCompatible()
    {
        if (Compatibility.AppError() is string error) throw new InvalidOperationException(error);
    }

    private async Task ChangeLogonAsync()
    {
        if (_signedInUser == null) throw new InvalidOperationException("无法识别当前登录的 Windows 账号。");
        bool enable = !_logon.Checked;
        if (enable && !Ask("为当前 Windows 账号开启登录后启动 NexDesk？\n\n登录后 Windows 仍会按现有 UAC 设置请求管理员权限。"))
            return;
        await Task.Run(() => _install.SetLogonEnabled(_signedInUser, enable));
        SetStatus(enable ? "已开启。此 Windows 账号下次登录后会请求启动 NexDesk。" : "已关闭此 Windows 账号的登录启动。");
    }

    private async Task<PackageMetadata> GetReleaseAsync(ReleaseVersion? version, CancellationToken token)
    {
        SetStatus("正在读取官方发行版本…");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await _releases.ReadReleaseAsync(version, timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("读取官方发行版本超时，请检查 GitHub 连接后重试。"); }
    }

    private async Task CheckAsync(PackageMetadata? offer, CancellationToken token)
    {
        var installed = _install.Installed();
        var release = offer ?? await GetReleaseAsync(null, token);
        if (release.CompatibilityError() is string error) throw new InvalidOperationException(error);
        if (installed != null)
        {
            int order = release.Version.CompareTo(installed.Version);
            if (order == 0) { SetStatus("已是最新稳定版。"); return; }
            if (order < 0) throw new InvalidOperationException("GitHub 最新稳定版早于当前安装，已拒绝降级。");
        }
        EnsureCompatible();
        string action = installed == null ? "安装" : "更新";
        if (!Ask($"{action}到 NexDesk {release.Version.Text}？\n\n安装器将下载官方 ZIP 并核对完整性。"))
        { SetStatus("已取消。"); return; }
        await ApplyAsync(release, repair: false, token);
    }

    private async Task RepairAsync(CancellationToken token)
    {
        EnsureCompatible();
        var installed = _install.Installed() ?? throw new InvalidOperationException("未找到可以修复的安装。");
        if (!Ask($"重新安装 NexDesk {installed.Version.Text} 的官方程序文件？\n\n个人配置和设备身份会保留。"))
        { SetStatus("已取消。"); return; }
        var release = await GetReleaseAsync(installed.Version, token);
        await ApplyAsync(release, repair: true, token);
    }

    private async Task ApplyAsync(PackageMetadata release, bool repair, CancellationToken token)
    {
        SetStatus("正在下载并校验发行包，校验完成后才会切换版本…");
        string? warning = await _install.ApplyAsync(release, repair, async (path, cancellation) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            try { return await _releases.DownloadAsync(release, path, timeout.Token); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { throw new TimeoutException("下载超时，请检查 GitHub 连接后重试。"); }
        }, WaitForExit, token);
        SetStatus(warning ?? $"已{(repair ? "修复" : "安装")} NexDesk {release.Version.Text}，可以打开 NexDesk。");
    }

    private async Task RemoveAsync()
    {
        if (!_install.IsPresent) { SetStatus("NexDesk 尚未安装。"); return; }
        if (!Ask("卸载 NexDesk 的程序文件和 Windows 安装记录？\n\n个人配置和设备身份会保留。"))
        { SetStatus("已取消。"); return; }
        if (!WaitForExit()) { SetStatus("已取消卸载。"); return; }
        string? warning = await Task.Run(_install.Uninstall);
        SetStatus(warning ?? "NexDesk 已卸载，个人配置和设备身份已保留。");
    }

    private bool WaitForExit()
    {
        // Before the first installation there is no app that can hold a run lock.
        if (!_install.IsPresent) return true;
        while (_install.SwitchBlocker() is string blocker)
        {
            SetStatus(blocker);
            if (MessageBox.Show(this, blocker, Text, MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) != DialogResult.Retry)
                return false;
        }
        return true;
    }

    private bool Ask(string question) =>
        MessageBox.Show(this, question, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) ==
        DialogResult.Yes;
}
