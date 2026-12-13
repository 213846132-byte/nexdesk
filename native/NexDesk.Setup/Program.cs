using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NexDesk.Setup;

internal static class Program
{
    private const string Title = "NexDesk 安装与更新";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NexDesk.Unified";
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "NexDesk.Unified.Logon";

    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string mode = args.Length == 0 ? "" : args[0];
        if (args.Length > 1 || mode is not ("" or "--automatic" or "--uninstall")) return;
        bool automatic = mode == "--automatic";
        try
        {
            if (Compatibility.WindowsError() is string unsupported)
            {
                if (!automatic) MessageBox.Show(unsupported, Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!SetDefaultDllDirectories(0x00000800))
                throw new InvalidOperationException("无法启用 Windows 系统 DLL 搜索保护。");
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("请以管理员身份打开 NexDesk.Setup.exe。");
            var install = new ManagedInstall(ManagedInstall.MachineRoot, protect: true, Register, RegisterLogon);
            using var releases = new GitHubReleases();
            PackageMetadata? found = null;
            if (automatic)
            {
                if (!Path.GetFullPath(typeof(Program).Assembly.Location).Equals(install.Manager, StringComparison.OrdinalIgnoreCase))
                    return;
                var installed = install.Installed();
                if (installed == null) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                found = releases.ReadReleaseAsync(null, timeout.Token).GetAwaiter().GetResult();
                if (found.Version.CompareTo(installed.Version) <= 0) return;
            }
            using var window = new SetupWindow(install, releases, found, mode == "--uninstall");
            Application.Run(window);
        }
        catch (Exception error)
        {
            if (!automatic) MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void Register(PackageMetadata? metadata)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        string root = ManagedInstall.MachineRoot;
        using (var current = baseKey.OpenSubKey(UninstallKey))
        {
            if (current != null && !Equals(current.GetValue("InstallLocation"), Path.Combine(root, "live", "app")))
                throw new InvalidOperationException("Windows 已有同名的其他安装记录，已保留该记录。");
        }
        if (metadata == null)
        {
            baseKey.DeleteSubKey(UninstallKey, throwOnMissingSubKey: false);
            return;
        }
        using var key = baseKey.CreateSubKey(UninstallKey, writable: true)!;
        string app = Path.Combine(root, "live", "app");
        string manager = "\"" + Path.Combine(root, Package.SetupName) + "\"";
        key.SetValue("InstallLocation", app);
        key.SetValue("DisplayName", "NexDesk");
        key.SetValue("DisplayVersion", metadata.Version.Text);
        key.SetValue("Publisher", "NexDesk");
        key.SetValue("DisplayIcon", Path.Combine(app, Package.AppName));
        key.SetValue("ModifyPath", manager);
        key.SetValue("UninstallString", manager + " --uninstall");
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void RegisterLogon(bool enabled)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(RunKey, writable: true);
        if (key == null)
        {
            if (enabled) throw new InvalidOperationException("Windows 登录启动项不可用。");
            return;
        }
        string command = "\"" + Path.Combine(ManagedInstall.MachineRoot, LogonPreferences.LauncherName) + "\"";
        object? current = key.GetValue(RunName);
        if (current != null && !string.Equals(current as string, command, StringComparison.OrdinalIgnoreCase))
        {
            if (enabled) throw new InvalidOperationException("Windows 已有同名的其他启动项，已保留该启动项。");
            return;
        }
        if (enabled)
        {
            if (command.Length > 260) throw new InvalidOperationException("登录启动命令超过 Windows 路径限制。");
            if (current == null) key.SetValue(RunName, command);
        }
        else if (current != null)
            key.DeleteValue(RunName, throwOnMissingValue: false);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);
}

internal static class Compatibility
{
    private const string WebView2Key = @"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    internal static string? WindowsError()
    {
        var version = Environment.OSVersion.Version;
        if (version.Major < 10 || (version.Major == 10 && version.Build < 17763))
            return "NexDesk 统一版需要 Windows 10 1809 或更高版本。";
        using var current = Process.GetCurrentProcess();
        if (!IsWow64Process2(current.Handle, out _, out ushort machine) || machine != 0x8664)
            return "此 NexDesk 发行版需要原生 Windows x64。ARM64 和 32 位 Windows 暂不支持。";
        return null;
    }

    internal static string? AppError()
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry32);
            using var key = root.OpenSubKey(WebView2Key);
            if (key?.GetValue("pv") is string value && Version.TryParse(value, out var version) && version.Major > 0)
                return null;
        }
        return "未检测到 Microsoft Edge WebView2 Runtime。请从 Microsoft 安装 WebView2 Evergreen Runtime（x64），再打开或安装 NexDesk。";
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
}
