using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Setup;

internal readonly struct FirewallCommandResult
{
    internal int ExitCode { get; }
    internal string Output { get; }

    internal FirewallCommandResult(int exitCode, string output)
    {
        ExitCode = exitCode;
        Output = output ?? string.Empty;
    }
}

internal delegate FirewallCommandResult FirewallRunner(string arguments);

internal sealed class ManagedInstall
{
    internal const string NativeStreamFirewallRuleName = "NexDesk Native Stream Host UDP";
    private readonly bool _protected;
    private readonly Action<PackageMetadata?> _registration;
    private readonly Action<bool> _registerStartup;
    private readonly FirewallRunner? _firewallRunner;
    internal string FirewallStatus { get; private set; } = "未执行";
    private string Live => Path.Combine(Root, "live");
    private string Previous => Path.Combine(Root, "previous");
    private string Work => Path.Combine(Root, "work");
    private string Journal => Path.Combine(Root, "transaction");
    internal string Root { get; }
    internal string App => Path.Combine(Live, "app");
    internal string Manager => Path.Combine(Root, Package.SetupName);
    internal static string MachineRoot
    {
        get
        {
            string path = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (path.Length < 3 || path[1] != ':' || path[2] != '\\' ||
                new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
                throw new IOException("无法找到受保护的本机 Program Files 目录。");
            return Path.Combine(path, "NexDesk");
        }
    }

    internal ManagedInstall(string root, bool protect, Action<PackageMetadata?> registration,
        Action<bool>? registerStartup = null, FirewallRunner? firewallRunner = null)
    {
        Root = root;
        _protected = protect;
        _registration = registration;
        _registerStartup = registerStartup ?? (_ => { });
        _firewallRunner = firewallRunner;
    }

    internal bool IsPresent
    {
        get
        {
            SecurePaths.NoLinksInPath(Root);
            if (SecurePaths.Attributes(Root) == null) return false;
            if (_protected)
            {
                SecurePaths.RequireProtected(new DirectoryInfo(Path.GetDirectoryName(Root)!));
                SecurePaths.RequireProtected(new DirectoryInfo(Root));
            }
            return SecurePaths.Attributes(Live) != null || SecurePaths.Attributes(Journal) != null;
        }
    }

    internal PackageMetadata? Installed()
    {
        if (!IsPresent) return null;
        // Read a version even during a failed switch so the next management action can recover it.
        string path = SecurePaths.Attributes(Previous) != null && SecurePaths.Attributes(Journal) != null ? Previous : Live;
        if (SecurePaths.Attributes(path) == null) return null;
        if (_protected) SecurePaths.RequireProtected(new DirectoryInfo(path));
        return ReadMetadata(path);
    }

    private static PackageMetadata ReadMetadata(string directory) =>
        PackageMetadata.Read(Package.ReadText(Path.Combine(directory, Package.VersionName), 16384));

    private FileStream OpenLock(string name)
    {
        string path = Path.Combine(Root, name);
        var stream = _protected ? SecurePaths.OpenManagedLock(path) :
            new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            SecurePaths.RequireSingleLink(stream);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private FileStream AcquireRunLock()
    {
        try { return OpenLock("run.lock"); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("NexDesk 正在运行。请从系统托盘选择“退出”，再继续。", ex);
        }
    }

    private FileStream AcquireMaintenance()
    {
        if (_protected) SecurePaths.CreateRoot(Root);
        else Directory.CreateDirectory(Root);
        try { return OpenLock("maintenance.lock"); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("另一项 NexDesk 安装或维护操作正在进行。", ex);
        }
    }

    // Holding this while switching also blocks a new desktop launch until the transaction completes.
    private void RequireNoRunningFiles()
    {
        if (!_protected) return;
        foreach (string name in new[]
        {
            "NexDesk", "NexDesk.WinBridge", "NexDesk.Stream.Host", "NexDesk.Stream.Viewer",
            "node", "easytier-core", "easytier-cli", "NexDesk.BootPresence"
        })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    string? path;
                    try { path = process.MainModule?.FileName; }
                    catch (InvalidOperationException) { continue; }
                    catch (Win32Exception) when (process.HasExited) { continue; }
                    if (path != null && path.StartsWith(App + "\\", StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"{name} 仍在使用安装目录。请退出 NexDesk，并关闭使用该目录的服务后再继续。");
                }
            }
        }
    }

    private void RequirePreservedDataOutsideLive(string directory)
    {
        if (!_protected) return;
        foreach (string variable in new[] { "NEXDESK_CONFIG_DIR", "NEXDESK_AGENT_DATA_DIR", "NEXDESK_DATA_DIR" })
        {
            foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            {
                string? value = Environment.GetEnvironmentVariable(variable, target);
                if (string.IsNullOrWhiteSpace(value)) continue;
                string path = Path.GetFullPath(value.Trim()).TrimEnd('\\');
                if (path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"{variable} 指向安装目录。请先将自定义配置迁出该目录，原数据仍已保留。");
            }
        }
    }

    private void RequireKnownFiles(string directory)
    {
        if (_protected) SecurePaths.RequireManagedTree(directory);
        RequirePreservedDataOutsideLive(directory);
        string app = Path.Combine(directory, "app");
        var inventory = Package.ParseChecksums(Package.ReadText(Path.Combine(directory, Package.ChecksumsName), 2 * 1024 * 1024));
        LogonPreferences.Read(directory);
        foreach (string file in SecurePaths.Files(directory))
        {
            string relative = file.Substring(directory.Length + 1).Replace('\\', '/');
            if (relative is Package.VersionName or Package.ChecksumsName or LogonPreferences.PreferenceFile) continue;
            if (file.StartsWith(app + "\\", StringComparison.OrdinalIgnoreCase))
            {
                string entry = file.Substring(app.Length + 1).Replace('\\', '/');
                if (entry.Equals(Package.ChecksumsName, StringComparison.Ordinal) || inventory.ContainsKey(entry)) continue;
            }
            throw new IOException($"安装目录存在额外文件，已保留原数据。请将它迁出安装目录后重试：{file}");
        }
    }

    private void WriteJournal(string operation)
    {
        using (var stream = new FileStream(Journal, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            byte[] bytes = Encoding.ASCII.GetBytes(operation);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        if (_protected) SecurePaths.SealFile(Journal);
    }

    private void Recover()
    {
        if (SecurePaths.Attributes(Journal) != null)
        {
            string operation = Package.ReadText(Journal, 32);
            if (operation is not ("replace" or "install" or "remove"))
                throw new IOException($"安装事务状态无效，已保留恢复文件：{Root}");
            if (SecurePaths.Attributes(Previous) != null)
            {
                if (SecurePaths.Attributes(Live) != null)
                    Directory.Move(Live, Path.Combine(Work, "rejected"));
                Directory.Move(Previous, Live);
            }
            else if (operation == "install" && SecurePaths.Attributes(Live) != null)
            {
                Directory.Move(Live, Path.Combine(Work, "rejected"));
            }
            _registration(SecurePaths.Attributes(Live) == null ? null : ReadMetadata(Live));
            SynchronizeStartup();
            File.Delete(Journal);
        }
        SecurePaths.DeleteTree(Work);
        // A prior successful commit can leave its old binary tree behind if power was lost before cleanup.
        SecurePaths.DeleteTree(Previous);
    }

    internal static void RequireVersion(PackageMetadata candidate, PackageMetadata? installed, bool repair)
    {
        if (candidate.CompatibilityError() is string error) throw new InvalidDataException(error);
        if (installed == null)
        {
            if (repair) throw new InvalidOperationException("未找到可以修复的安装。");
            return;
        }
        if (candidate.Version.CompareTo(installed.Version) < 0)
            throw new InvalidDataException("已拒绝安装早于当前版本的发行包。");
        if (repair && !candidate.Matches(installed))
            throw new InvalidDataException("修复需要已安装的同一发行版。");
        if (!repair && candidate.Version.CompareTo(installed.Version) == 0)
            throw new InvalidOperationException("当前已经是此版本。需要重新安装文件时，请选择“修复”。");
    }

    internal async Task<string?> ApplyAsync(PackageMetadata release, bool repair,
        Func<string, CancellationToken, Task<string>> download, Func<bool> readyToSwitch, CancellationToken token)
    {
        using var maintenance = AcquireMaintenance();
        // Normal downloads can run while NexDesk is open. Crash recovery itself is a switch.
        if (SecurePaths.Attributes(Journal) != null)
        {
            using var recoveryLock = AcquireRunLock();
            RequireNoRunningFiles();
            Recover();
        }
        else
        {
            SecurePaths.DeleteTree(Work);
            SecurePaths.DeleteTree(Previous);
        }
        var current = Installed();
        RequireVersion(release, current, repair);

        string candidate = Path.Combine(Work, "candidate");
        string app = Path.Combine(candidate, "app");
        Directory.CreateDirectory(app);
        string zip = Path.Combine(Work, Package.ArchiveName);
        try
        {
            string digest = await download(zip, token);
            await Task.Run(() =>
            {
                Package.Extract(zip, digest, app, release);
                foreach (string name in new[] { Package.VersionName, Package.ChecksumsName })
                    File.Copy(Path.Combine(app, name), Path.Combine(candidate, name));
                string preferences = Path.Combine(Live, LogonPreferences.PreferenceFile);
                if (current != null && SecurePaths.Attributes(preferences) != null)
                {
                    if (_protected) SecurePaths.RequireProtected(new FileInfo(preferences));
                    using var input = SecurePaths.OpenFile(preferences);
                    using var output = new FileStream(Path.Combine(candidate, LogonPreferences.PreferenceFile), FileMode.CreateNew, FileAccess.Write);
                    input.CopyTo(output);
                }
                if (_protected) SecurePaths.SealTree(Work);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!readyToSwitch()) throw new OperationCanceledException();
            using var run = AcquireRunLock();
            RequireNoRunningFiles();
            if (current != null) RequireKnownFiles(Live);
            await Task.Run(() => Package.Verify(app, release), token);
            token.ThrowIfCancellationRequested();
            await Task.Run(() => Switch(candidate, current, release));
            string? cleanup = CleanupAfterCommit();
            string? firewall = EnsureNativeStreamFirewallRule();
            return firewall == null ? cleanup : cleanup == null ? firewall : cleanup + " " + firewall;
        }
        finally
        {
            if (SecurePaths.Attributes(Journal) == null) TryDelete(Work);
        }
    }

    /// <summary>
    /// After a successful switch to live\app, idempotently ensure Windows Firewall allows inbound
    /// UDP to the native stream host executable. Failures never block the installation: they are
    /// recorded in <see cref="FirewallStatus"/> and returned as a non-blocking warning message.
    /// </summary>
    private string? EnsureNativeStreamFirewallRule()
    {
        if (!_protected && _firewallRunner == null)
        {
            FirewallStatus = "skipped: test sandbox";
            return null;
        }
        string hostExe = Path.Combine(App, "runtime", "NexDesk.Stream.Host.exe");
        FirewallCommandResult result = ApplyNativeStreamFirewallRule(hostExe, _firewallRunner ?? RunNetsh);
        if (result.ExitCode == 0)
        {
            FirewallStatus = "ok";
            return null;
        }
        FirewallStatus = "failed(" + result.ExitCode + "): " + result.Output;
        return "安装已完成，但未能自动添加原生串流 UDP 入站防火墙规则（" + NativeStreamFirewallRuleName +
            "，代码 " + result.ExitCode + "）。可在 NexDesk 中运行网络诊断一键修复。";
    }

    /// <summary>
    /// Deletes any stale/duplicate rule with the same display name and then adds exactly one
    /// inbound UDP allow rule for <paramref name="hostExecutablePath"/>, so repeated installs and
    /// upgrades converge to the same firewall state.
    /// </summary>
    internal static FirewallCommandResult ApplyNativeStreamFirewallRule(string hostExecutablePath, FirewallRunner runner)
    {
        if (runner == null) throw new ArgumentNullException(nameof(runner));
        string ruleName = "\"" + NativeStreamFirewallRuleName + "\"";
        string program = "\"" + hostExecutablePath.Replace("\"", "") + "\"";
        runner("advfirewall firewall delete rule name=" + ruleName);
        return runner("advfirewall firewall add rule name=" + ruleName +
            " dir=in action=allow protocol=UDP program=" + program +
            " profile=private,domain enable=yes");
    }

    private static FirewallCommandResult RunNetsh(string arguments)
    {
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(info);
            if (process == null) return new FirewallCommandResult(-1, "无法启动 netsh.exe");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(); } catch { }
                return new FirewallCommandResult(-1, "netsh.exe 超时");
            }
            return new FirewallCommandResult(process.ExitCode, (stdout + " " + stderr).Trim());
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            return new FirewallCommandResult(-1, error.Message);
        }
    }

    internal string? SwitchBlocker()
    {
        try
        {
            using var run = AcquireRunLock();
            RequireNoRunningFiles();
            return null;
        }
        catch (IOException error) { return error.Message; }
    }

    private void Switch(string candidate, PackageMetadata? before, PackageMetadata after)
    {
        WriteJournal(before == null ? "install" : "replace");
        try
        {
            if (before != null) Directory.Move(Live, Previous);
            Directory.Move(candidate, Live);
            Package.Verify(App, after);
            if (_protected)
            {
                if (SecurePaths.Attributes(Manager) == null)
                {
                    File.Copy(Path.Combine(App, Package.SetupName), Manager);
                    SecurePaths.SealFile(Manager);
                }
                else
                {
                    SecurePaths.RequireProtected(new FileInfo(Manager));
                    using (SecurePaths.OpenFile(Manager, FileShare.ReadWrite | FileShare.Delete)) { }
                }
            }
            _registration(after);
            SynchronizeStartup();
            File.Delete(Journal);
        }
        catch (Exception original)
        {
            RollBack(original);
            throw new IOException(before == null ? "安装未完成，已撤销本次切换。" : "操作失败，已恢复原版本。", original);
        }
    }

    private void RollBack(Exception original)
    {
        try { Recover(); }
        catch (Exception recovery)
        {
            throw new IOException($"操作中断，自动恢复未完成。请关闭 NexDesk 后重新打开安装器。恢复文件位于 {Root}。",
                new AggregateException(original, recovery));
        }
    }

    internal string? Uninstall()
    {
        using var maintenance = AcquireMaintenance();
        using var run = AcquireRunLock();
        RequireNoRunningFiles();
        Recover();
        if (Installed() == null) return null;
        RequireKnownFiles(Live);
        WriteJournal("remove");
        try
        {
            Directory.Move(Live, Previous);
            _registerStartup(false);
            _registration(null);
            File.Delete(Journal);
        }
        catch (Exception error)
        {
            RollBack(error);
            throw new IOException("卸载失败，已恢复原安装。", error);
        }
        string? cleanup = CleanupAfterCommit();
        if (!_protected) return cleanup;
        string? launcher = RemoveHelper(Path.Combine(Root, LogonPreferences.LauncherName));
        return RemoveHelper(Manager) ?? launcher ?? cleanup;
    }

    private string? RemoveHelper(string path)
    {
        if (SecurePaths.Attributes(path) == null) return null;
        SecurePaths.RequireProtected(new FileInfo(path));
        using (SecurePaths.OpenFile(path, FileShare.ReadWrite | FileShare.Delete)) { }
        try { File.Delete(path); return null; }
        catch (IOException)
        {
            // Use a unique name so a fresh install before reboot cannot be deleted by deferred cleanup.
            string detached = Path.Combine(Root, "setup-removal-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                File.Move(path, detached);
                if (MoveFileEx(detached, null, 4)) return "安装器残留将在下次 Windows 重启时清除。";
                return $"程序已卸载。安装器文件暂存于 {detached}，退出安装器后可删除。";
            }
            catch (IOException)
            {
                return $"程序已卸载。辅助文件仍在使用中，关闭后可删除 {path}。";
            }
        }
    }

    internal bool LogonEnabled(string user)
    {
        if (!IsPresent || SecurePaths.Attributes(Journal) != null) return false;
        if (_protected) SecurePaths.RequireProtected(new DirectoryInfo(Live));
        return LogonPreferences.Read(Live).Contains(user);
    }

    internal void SetLogonEnabled(string user, bool enabled)
    {
        using var maintenance = AcquireMaintenance();
        if (SecurePaths.Attributes(Journal) != null || Installed() == null)
            throw new InvalidOperationException("请先完成安装或恢复，再修改登录启动。");
        if (new System.Security.Principal.SecurityIdentifier(user).Value != user)
            throw new InvalidOperationException("无法识别当前登录的 Windows 账号。");
        var users = LogonPreferences.Read(Live);
        var before = new HashSet<string>(users, StringComparer.Ordinal);
        if (enabled) users.Add(user);
        else users.Remove(user);
        try
        {
            if (users.Count != 0 && _protected) EnsureLogonLauncher();
            WriteLogonUsers(users);
            _registerStartup(users.Count != 0);
        }
        catch
        {
            WriteLogonUsers(before);
            throw;
        }
    }

    private void SynchronizeStartup()
    {
        bool enabled = SecurePaths.Attributes(Live) != null && LogonPreferences.Read(Live).Count != 0;
        if (enabled && _protected) EnsureLogonLauncher();
        _registerStartup(enabled);
    }

    private void WriteLogonUsers(HashSet<string> users)
    {
        string target = Path.Combine(Live, LogonPreferences.PreferenceFile);
        if (SecurePaths.Attributes(target) != null && _protected) SecurePaths.RequireProtected(new FileInfo(target));
        if (users.Count == 0) { File.Delete(target); return; }
        string temporary = Path.Combine(Root, "logon-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None),
                       new UTF8Encoding(false)))
                foreach (string user in users.OrderBy(sid => sid, StringComparer.Ordinal)) writer.WriteLine(user);
            if (_protected) SecurePaths.SealFile(temporary);
            if (File.Exists(target)) File.Replace(temporary, target, null);
            else File.Move(temporary, target);
        }
        finally { File.Delete(temporary); }
    }

    private void EnsureLogonLauncher()
    {
        using var embedded = typeof(ManagedInstall).Assembly.GetManifestResourceStream(LogonPreferences.LauncherName)
            ?? throw new InvalidOperationException("安装器缺少登录启动组件，请重新下载安装器。");
        string launcher = Path.Combine(Root, LogonPreferences.LauncherName);
        if (SecurePaths.Attributes(launcher) != null)
        {
            SecurePaths.RequireProtected(new FileInfo(launcher));
            using var input = SecurePaths.OpenFile(launcher, FileShare.ReadWrite | FileShare.Delete);
            if (Package.Hash(input) == Package.Hash(embedded)) return;
            throw new InvalidDataException("登录启动组件版本或完整性不符。请先关闭登录启动，再从官方安装器修复。");
        }
        string temporary = Path.Combine(Root, "logon-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                embedded.CopyTo(output);
            SecurePaths.SealFile(temporary);
            File.Move(temporary, launcher);
        }
        finally { File.Delete(temporary); }
    }
    private string? CleanupAfterCommit()
    {
        string? previous = TryDelete(Previous), work = TryDelete(Work);
        return previous ?? work;
    }

    private static string? TryDelete(string path)
    {
        try { SecurePaths.DeleteTree(path); return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"操作已完成。临时目录 {path} 暂时无法移除，安装器会在下次维护时重试。";
        }
    }

    internal void OpenApp()
    {
        // Hold the maintenance lock while checking integrity and creating the process.
        using var maintenance = AcquireMaintenance();
        if (SecurePaths.Attributes(Journal) != null)
            throw new IOException("上次切换尚待恢复。请先通过安装器执行修复或卸载。");
        var installed = Installed() ?? throw new IOException("NexDesk 尚未安装。");
        if (_protected) SecurePaths.RequireManagedTree(Live);
        Package.Verify(App, installed);
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(App, Package.AppName))
            { UseShellExecute = false, WorkingDirectory = App });
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string? newFileName, int flags);
}
