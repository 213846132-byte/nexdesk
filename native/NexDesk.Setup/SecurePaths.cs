using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace NexDesk.Setup;

internal static class SecurePaths
{
    private const string Admin = "S-1-5-32-544";
    private const string SystemAccount = "S-1-5-18";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const int WriteMask = unchecked((int)0x500D0156);
    private const string RootSddl =
        "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;OICI;RC;;;OW)";
    private static readonly SecurityIdentifier AdminSid = new(Admin);

    private static bool Trusted(string sid) => sid is Admin or SystemAccount or TrustedInstaller;

    internal static FileAttributes? Attributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"拒绝访问链接或重解析点：{path}");
            return attributes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void NoLinksInPath(string path)
    {
        string? parent = Path.GetDirectoryName(path);
        if (parent != null) NoLinksInPath(parent);
        Attributes(path);
    }

    internal static void RequireProtected(FileSystemInfo entry)
    {
        NoLinksInPath(entry.FullName);
        FileSystemSecurity security = entry is DirectoryInfo directory ? directory.GetAccessControl() :
            ((FileInfo)entry).GetAccessControl();
        var acl = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (acl.Owner == null || !Trusted(acl.Owner.Value) || acl.DiscretionaryAcl == null)
            throw new UnauthorizedAccessException($"无法信任安装路径的所有者或权限：{entry.FullName}");
        foreach (GenericAce ace in acl.DiscretionaryAcl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (ace is not CommonAce rule ||
                (rule.AceQualifier == AceQualifier.AccessAllowed && (rule.AccessMask & WriteMask) != 0 &&
                 !Trusted(rule.SecurityIdentifier.Value)))
                throw new UnauthorizedAccessException($"安装路径允许非管理员写入：{entry.FullName}");
        }
    }

    internal static void CreateRoot(string path)
    {
        string parent = Path.GetDirectoryName(path)!;
        RequireProtected(new DirectoryInfo(parent));
        if (Attributes(path) == null)
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm(RootSddl);
            Directory.CreateDirectory(path, security);
        }
        RequireProtected(new DirectoryInfo(path));
    }

    internal static IReadOnlyList<string> Files(string directory)
    {
        var files = new List<string>();
        Visit(directory, files, seal: false);
        return files;
    }

    internal static void SealTree(string directory) => Visit(directory, new List<string>(), seal: true);

    private static void Visit(string directory, List<string> files, bool seal)
    {
        if (Attributes(directory) is not FileAttributes attributes || (attributes & FileAttributes.Directory) == 0)
            throw new IOException($"缺少安装目录：{directory}");
        if (seal)
        {
            var info = new DirectoryInfo(directory);
            var security = info.GetAccessControl(AccessControlSections.Owner);
            security.SetOwner(AdminSid);
            info.SetAccessControl(security);
            RequireProtected(info);
        }
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if ((Attributes(entry)!.Value & FileAttributes.Directory) != 0) Visit(entry, files, seal);
            else
            {
                using (OpenFile(entry)) { }
                if (seal) SealFile(entry);
                files.Add(entry);
            }
        }
    }

    internal static void SealFile(string path)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl(AccessControlSections.Owner);
        security.SetOwner(AdminSid);
        info.SetAccessControl(security);
        RequireProtected(info);
    }

    internal static void RequireManagedTree(string directory)
    {
        RequireProtected(new DirectoryInfo(directory));
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if ((Attributes(entry)!.Value & FileAttributes.Directory) != 0) RequireManagedTree(entry);
            else RequireProtected(new FileInfo(entry));
        }
    }

    internal static FileStream OpenFile(string path, FileShare share = FileShare.Read)
    {
        if (Attributes(path) is not FileAttributes attributes || (attributes & FileAttributes.Directory) != 0)
            throw new FileNotFoundException($"缺少安全校验所需的文件：{path}", path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
        try { RequireSingleLink(stream); return stream; }
        catch { stream.Dispose(); throw; }
    }

    internal static FileStream OpenManagedLock(string path)
    {
        if (Attributes(path) != null) RequireProtected(new FileInfo(path));
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FR;;;BU)");
        return new FileStream(path, FileMode.OpenOrCreate, FileSystemRights.ReadData | FileSystemRights.WriteData,
            FileShare.None, 4096, FileOptions.None, security);
    }

    internal static void RequireSingleLink(FileStream stream)
    {
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var information))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (information.NumberOfLinks != 1 || (information.FileAttributes & (int)FileAttributes.ReparsePoint) != 0)
            throw new IOException($"拒绝访问链接文件：{stream.Name}");
    }

    internal static void DeleteTree(string path)
    {
        NoLinksInPath(path);
        if (Attributes(path) == null) return;
        Files(path);
        Directory.Delete(path, recursive: true);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal int FileAttributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
        internal uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
}
