using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace NexDesk.Setup;

internal static class LogonProgram
{
    [STAThread]
    private static void Main()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NexDesk");
        string launcher = Path.Combine(root, LogonPreferences.LauncherName);
        if (!Path.GetFullPath(typeof(LogonProgram).Assembly.Location).Equals(launcher, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            SecurePaths.RequireProtected(new DirectoryInfo(Path.GetDirectoryName(root)!));
            SecurePaths.RequireProtected(new DirectoryInfo(root));
            SecurePaths.RequireProtected(new FileInfo(launcher));
            using (SecurePaths.OpenFile(launcher, FileShare.ReadWrite | FileShare.Delete)) { }
            using var identity = WindowsIdentity.GetCurrent();
            string? sid = identity.User?.Value;
            if (sid == null) return;
            string live = Path.Combine(root, "live");
            if (SecurePaths.Attributes(live) == null) return;
            SecurePaths.RequireProtected(new DirectoryInfo(live));
            string preferences = Path.Combine(live, LogonPreferences.PreferenceFile);
            if (SecurePaths.Attributes(preferences) == null) return;
            SecurePaths.RequireProtected(new FileInfo(preferences));
            if (!LogonPreferences.Read(live).Contains(sid)) return;
            string lockPath = Path.Combine(root, "run.lock");
            SecurePaths.RequireProtected(new FileInfo(lockPath));
            using var running = SecurePaths.OpenFile(lockPath);
            if (SecurePaths.Attributes(Path.Combine(root, "transaction")) != null) return;
            string app = Path.Combine(live, "app");
            SecurePaths.RequireManagedTree(app);
            var metadata = PackageMetadata.Read(Package.ReadText(Path.Combine(live, Package.VersionName), 16384));
            Package.Verify(app, metadata);
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(app, Package.AppName))
            {
                WorkingDirectory = app, UseShellExecute = true, Verb = "runas"
            });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            Win32Exception or ArgumentException or InvalidOperationException)
        {
            // An unavailable, incompatible, or declined application must leave Windows logon alone.
        }
    }
}
