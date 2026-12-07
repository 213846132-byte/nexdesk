using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Mesh.Core
{
    public enum CheckLevel
    {
        Ok,
        Info,
        Warn,
        Fail,
    }

    public sealed record CheckResult(string Title, string Detail, CheckLevel Level);

    public static class NatTypes
    {
        /// <summary>EasyTier NatType enum (proto common.NatType) to a gamer-friendly label.</summary>
        public static string Describe(int value) => value switch
        {
            1 => "公网直连 (Open)",
            2 => "无端口转换 (NoPAT)",
            3 => "全锥形 NAT1",
            4 => "限制锥形 NAT2",
            5 => "端口限制锥形 NAT3",
            6 => "对称型 NAT4",
            7 => "对称 UDP 防火墙",
            8 => "对称型·易穿透(递增)",
            9 => "对称型·易穿透(递减)",
            _ => "检测中 / 未知",
        };

        public static string Describe(string name) => name switch
        {
            "OpenInternet" => Describe(1),
            "NoPat" => Describe(2),
            "FullCone" => Describe(3),
            "Restricted" => Describe(4),
            "PortRestricted" => Describe(5),
            "Symmetric" => Describe(6),
            "SymUdpFirewall" => Describe(7),
            "SymmetricEasyInc" => Describe(8),
            "SymmetricEasyDec" => Describe(9),
            "" => "-",
            _ => name,
        };

        public static bool IsHard(int value) => value is 6 or 7;
    }

    /// <summary>One-click network health checks focused on LAN-gaming pitfalls.</summary>
    public static class NetDiagnostics
    {
        private static readonly (string Needle, string Label)[] ConflictingAdapters =
        {
            ("radmin", "Radmin VPN"),
            ("zerotier", "ZeroTier"),
            ("hamachi", "LogMeIn Hamachi"),
            ("tailscale", "Tailscale"),
            ("openvpn", "OpenVPN"),
            ("tap-windows", "TAP 虚拟网卡"),
            ("wireguard", "WireGuard"),
            ("meta", "Clash Meta / mihomo TUN"),
            ("mihomo", "Clash Meta / mihomo TUN"),
            ("clash", "Clash TUN"),
            ("sing-box", "sing-box TUN"),
            ("singbox", "sing-box TUN"),
        };

        public static bool IsAdministrator()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        public static bool IsFakeIp(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }
            byte[] bytes = address.GetAddressBytes();
            return bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19);
        }

        public static async Task<List<CheckResult>> RunAsync(MeshSettings settings, EasyTierBinaries? binaries, NodeSnapshot? node, CancellationToken cancellationToken)
        {
            var results = new List<CheckResult>();

            results.Add(IsAdministrator()
                ? new CheckResult("管理员权限", "已提升，可创建虚拟网卡与转发局域网广播", CheckLevel.Ok)
                : new CheckResult("管理员权限", "未以管理员运行：无法创建虚拟网卡，请右键「以管理员身份运行」", CheckLevel.Fail));

            if (binaries == null)
            {
                results.Add(new CheckResult("EasyTier 引擎", "未找到，点击「下载/修复引擎」自动获取", CheckLevel.Fail));
            }
            else
            {
                string version = await EasyTierLocator.ReadVersionAsync(binaries).ConfigureAwait(false);
                results.Add(new CheckResult("EasyTier 引擎", $"{version} · {binaries.Directory}", CheckLevel.Ok));
                results.Add(binaries.HasWintun
                    ? new CheckResult("WinTun 驱动", "wintun.dll 就绪", CheckLevel.Ok)
                    : new CheckResult("WinTun 驱动", "缺少 wintun.dll，虚拟网卡无法创建，请修复引擎", CheckLevel.Fail));
                results.Add(binaries.HasWinDivert
                    ? new CheckResult("广播转发组件", "WinDivert 就绪，可转发游戏局域网房间广播", CheckLevel.Ok)
                    : new CheckResult("广播转发组件", "缺少 WinDivert64.sys，局域网房间可能搜不到", CheckLevel.Warn));
            }

            var nic = GameNetTuner.FindAdapter();
            if (nic == null)
            {
                results.Add(new CheckResult("虚拟网卡", "未创建（加入房间后自动创建 NexDeskMesh 网卡）", CheckLevel.Info));
            }
            else
            {
                string ips = string.Join(", ", nic.GetIPProperties().UnicastAddresses
                    .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(address => address.Address.ToString()));
                int? metric = await Task.Run(GameNetTuner.CurrentMetric, cancellationToken).ConfigureAwait(false);
                results.Add(new CheckResult("虚拟网卡", $"{nic.OperationalStatus} · {ips} · 跃点 {metric?.ToString() ?? "?"}",
                    nic.OperationalStatus == OperationalStatus.Up ? CheckLevel.Ok : CheckLevel.Warn));
                if (metric is > 5)
                {
                    results.Add(new CheckResult("网卡优先级", "虚拟网卡跃点数偏高，游戏广播可能从物理网卡发出，建议点击「立即优化网络」", CheckLevel.Warn));
                }
                bool ruleExists = await Task.Run(GameNetTuner.FirewallRuleExists, cancellationToken).ConfigureAwait(false);
                results.Add(ruleExists
                    ? new CheckResult("防火墙", "已放行虚拟局域网入站（游戏/Ping/文件共享）", CheckLevel.Ok)
                    : new CheckResult("防火墙", "未添加放行规则，对方可能无法加入你开的房间", CheckLevel.Warn));
            }

            if (node != null)
            {
                results.Add(new CheckResult("本机 NAT 类型", NatTypes.Describe(node.UdpNatType) +
                    (NatTypes.IsHard(node.UdpNatType) ? " · 打洞困难，可能走中继，建议开启 IPv6 或路由器 UPnP" : string.Empty),
                    NatTypes.IsHard(node.UdpNatType) ? CheckLevel.Warn : CheckLevel.Ok));
                if (node.PublicIps.Count > 0)
                {
                    bool hasV6 = node.PublicIps.Any(ip => ip.Contains(':'));
                    results.Add(new CheckResult("公网地址", string.Join("  ", node.PublicIps) + (hasV6 ? " · 有公网 IPv6，直连成功率高" : string.Empty), CheckLevel.Info));
                }
            }

            foreach (var item in DetectConflicts())
            {
                results.Add(item);
            }

            foreach (string relay in settings.RelayPeers.Take(6))
            {
                results.Add(await ProbeRelayAsync(relay, cancellationToken).ConfigureAwait(false));
            }
            if (settings.RelayPeers.Count == 0)
            {
                results.Add(new CheckResult("中继服务器", "未配置任何中继：双方需能直连，或在「加速设置」中添加自建中继", CheckLevel.Warn));
            }
            return results;
        }

        public static IEnumerable<CheckResult> DetectConflicts()
        {
            NetworkInterface[] nics;
            try
            {
                nics = NetworkInterface.GetAllNetworkInterfaces();
            }
            catch
            {
                yield break;
            }
            var seen = new HashSet<string>();
            foreach (var nic in nics.Where(item => item.OperationalStatus == OperationalStatus.Up))
            {
                if (string.Equals(nic.Name, EasyTierEngine.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string haystack = (nic.Name + " " + nic.Description).ToLowerInvariant();
                foreach (var (needle, label) in ConflictingAdapters)
                {
                    if (haystack.Contains(needle) && seen.Add(label))
                    {
                        bool proxy = label.Contains("TUN");
                        yield return new CheckResult(
                            proxy ? "代理 TUN 冲突" : "其他虚拟局域网",
                            proxy
                                ? $"检测到 {label}（{nic.Name}）。请在代理规则中加入 PROCESS-NAME,easytier-core.exe,DIRECT 并让 10.144.144.0/24 直连，否则会绕代理、延迟暴涨"
                                : $"检测到 {label}（{nic.Name}）。多张虚拟网卡会抢游戏广播，NexDesk 会把自身网卡优先级设为最高；联机不顺时可暂时禁用它",
                            CheckLevel.Warn);
                        break;
                    }
                }
            }
        }

        public static async Task<CheckResult> ProbeRelayAsync(string relay, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(relay, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                return new CheckResult("中继 " + relay, "地址格式无效，应形如 tcp://example.com:11010", CheckLevel.Fail);
            }
            string title = "中继 " + uri.Host + ":" + uri.Port;
            IPAddress[] addresses;
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                dnsCts.CancelAfter(TimeSpan.FromSeconds(4));
                addresses = IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal)
                    ? new[] { literal }
                    : await Dns.GetHostAddressesAsync(uri.Host, dnsCts.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                return new CheckResult(title, "域名解析失败：" + error.Message, CheckLevel.Fail);
            }
            if (addresses.Length == 0)
            {
                return new CheckResult(title, "域名无解析结果", CheckLevel.Fail);
            }
            if (addresses.All(IsFakeIp))
            {
                return new CheckResult(title, $"解析到 {addresses[0]}（代理 Fake-IP），流量会被代理接管，请为 easytier-core.exe 配置直连规则", CheckLevel.Warn);
            }
            if (!string.Equals(uri.Scheme, "tcp", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            {
                return new CheckResult(title, $"已解析 {addresses[0]}（{uri.Scheme.ToUpperInvariant()} 协议不做连通测试）", CheckLevel.Info);
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var client = new TcpClient(addresses[0].AddressFamily);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(TimeSpan.FromSeconds(4));
                await client.ConnectAsync(addresses[0], uri.Port, connectCts.Token).ConfigureAwait(false);
                return new CheckResult(title, $"可达 · {addresses[0]} · 握手 {watch.ElapsedMilliseconds} ms", CheckLevel.Ok);
            }
            catch (Exception error)
            {
                return new CheckResult(title, $"无法连接 {addresses[0]}:{uri.Port}（{error.Message}）", CheckLevel.Fail);
            }
        }

        /// <summary>Global IPv6 addresses of this machine (for embedding direct peers into invites).</summary>
        public static List<IPAddress> GlobalIpv6Addresses()
        {
            var list = new List<(IPAddress Address, int Rank)>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                        string.Equals(nic.Name, EasyTierEngine.DeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string haystack = (nic.Name + " " + nic.Description).ToLowerInvariant();
                    if (ConflictingAdapters.Any(item => haystack.Contains(item.Needle)))
                    {
                        continue;
                    }
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        var address = unicast.Address;
                        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.IsIPv6LinkLocal ||
                            address.IsIPv6SiteLocal || address.IsIPv6Multicast || IPAddress.IsLoopback(address))
                        {
                            continue;
                        }
                        byte first = address.GetAddressBytes()[0];
                        if ((first & 0xE0) != 0x20)
                        {
                            continue; // Only 2000::/3 global unicast.
                        }
                        if (unicast.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred)
                        {
                            continue;
                        }
                        list.Add((address, unicast.SuffixOrigin == SuffixOrigin.Random ? 1 : 0));
                    }
                }
            }
            catch
            {
                // Ignore enumeration failures.
            }
            // Prefer stable (non-temporary) addresses: temporary privacy addresses rotate daily.
            return list.OrderBy(item => item.Rank).Select(item => item.Address).Distinct().Take(2).ToList();
        }
    }
}
