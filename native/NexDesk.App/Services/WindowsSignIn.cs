using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;

namespace NexDesk.App.Services;

internal static class WindowsSignIn
{
    internal static ProcessStartInfo? Build(Uri gateway, string source, string address)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var origin) || !origin.IsLoopback ||
            origin.GetLeftPart(UriPartial.Authority) != gateway.GetLeftPart(UriPartial.Authority) ||
            origin.AbsolutePath != "/" || origin.UserInfo.Length > 0) return null;
        if (address.Length is 0 or > 253 || address.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return null;
        if (IPAddress.TryParse(address, out var ip))
        {
            if (IPAddress.IsLoopback(ip) || ip.ToString() != address || ip.IsIPv6Multicast || ip.IsIPv6LinkLocal ||
                ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv4MappedToIPv6 ||
                (!address.Contains(':') && ip.GetAddressBytes()[0] >= 224)) return null;
            if (address.Contains(':')) address = "[" + address + "]";
        }
        else if (Uri.CheckHostName(address) != UriHostNameType.Dns ||
            !Regex.IsMatch(address, @"\A[A-Za-z0-9][A-Za-z0-9.-]*\z")) return null;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe")) { UseShellExecute = false };
        start.ArgumentList.Add("/public");
        start.ArgumentList.Add("/prompt");
        start.ArgumentList.Add("/v:" + address);
        return start;
    }

    internal static void Request(Window owner, Uri gateway, string source, string address)
    {
        var start = Build(gateway, source, address);
        if (start == null)
        {
            MessageBox.Show(owner, "请输入有效的远程主机名或 IP 地址，不要填写端口或账号。", "Windows 登录");
            return;
        }
        if (MessageBox.Show(owner, $"打开 Windows 远程桌面并连接 {address}？\n\n请核对目标和证书。现有本地桌面可能锁定。只有在目标已启用远程桌面且你拥有登录权限时才能连接。", "请确认 Windows 登录目标",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { Process.Start(start)?.Dispose(); }
        catch (Exception e) { MessageBox.Show(owner, e.Message, "无法打开 Windows 远程桌面"); }
    }
}
