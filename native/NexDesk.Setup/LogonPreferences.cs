using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Principal;

namespace NexDesk.Setup;

internal static class LogonPreferences
{
    internal const string PreferenceFile = "logon-users.txt";
    internal const string LauncherName = "NexDesk.Logon.exe";

    internal static HashSet<string> Read(string liveDirectory)
    {
        string path = Path.Combine(liveDirectory, PreferenceFile);
        var users = new HashSet<string>(StringComparer.Ordinal);
        if (SecurePaths.Attributes(path) == null) return users;
        using var reader = new StringReader(Package.ReadText(path, 16384));
        for (string? line = reader.ReadLine(); line != null; line = reader.ReadLine())
        {
            if (line != new SecurityIdentifier(line).Value || !users.Add(line))
                throw new InvalidDataException("登录启动偏好文件无效。");
        }
        return users;
    }

    internal static string? SignedInUser()
    {
        var shell = GetShellWindow();
        if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out uint id) == 0) return null;
        IntPtr process = OpenProcess(0x1000, false, id);
        if (process == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out IntPtr token)) return null;
            try
            {
                using var identity = new WindowsIdentity(token);
                return identity.User?.Value;
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
