using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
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

    public sealed record CheckResult(
        string Title,
        string Detail,
        CheckLevel Level,
        string? FixId = null,
        string? FixLabel = null,
        string? FixPayload = null,
        string? Guide = null);

    public static class NatTypes
    {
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
            _ => "检测中",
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

    /// <summary>Network health checks and one-click fixes for LAN gaming.</summary>
    public static class NetDiagnostics
    {
        public const string ClashRulesSnippet =
            "PROCESS-NAME,easytier-core.exe,DIRECT\r\nIP-CIDR,10.144.144.0/24,DIRECT,no-resolve";

        private static readonly (string Needle, string Label)[] ConflictingAdapters =
        {
            ("radmin", "Radmin VPN"),
            ("zerotier", "ZeroTier"),
            ("hamachi", "Hamachi"),
            ("tailscale", "Tailscale"),
            ("openvpn", "OpenVPN"),
            ("tap-windows", "TAP 虚拟网卡"),
            ("wireguard", "WireGuard"),
            ("meta", "Clash Meta TUN"),
            ("mihomo", "mihomo TUN"),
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
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] bytes = address.GetAddressBytes();
            return bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19);
        }

        public static string? FindClashVergeScript()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] candidates =
            {
                Path.Combine(appData, "io.github.clash-verge-rev.clash-verge-rev", "profiles", "Script.js"),
                Path.Combine(appData, "clash-verge", "profiles", "Script.js"),
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        public static bool IsClashVergeEasyTierDirect(string? scriptPath)
        {
            if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath)) return false;
            try
            {
                string content = File.ReadAllText(scriptPath, Encoding.UTF8);
                return content.Contains("easytier-core.exe", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static (bool Ok, string Message) PatchClashVergeScript()
        {
            string? scriptPath = FindClashVergeScript();
            if (scriptPath == null)
            {
                return (false, "未找到 Clash Verge 扩展脚本，请点击「复制规则」手动添加到代理规则顶部");
            }
            string content = File.ReadAllText(scriptPath, Encoding.UTF8);
            if (content.Contains("easytier-core.exe", StringComparison.OrdinalIgnoreCase))
            {
                return (true, "Clash Verge 脚本已包含 easytier-core.exe 直连规则");
            }

            string backup = $"{scriptPath}.bak-nexdesk-{DateTime.Now:yyyyMMddHHmmss}";
            File.Copy(scriptPath, backup, overwrite: false);

            const string injection = "  rules.push('PROCESS-NAME,easytier-core.exe,DIRECT');\r\n" +
                                     "  rules.push('IP-CIDR,10.144.144.0/24,DIRECT,no-resolve');\r\n";

            string updated;
            int anchor = content.IndexOf("rules.push('GEOSITE,cn,DIRECT');", StringComparison.Ordinal);
            if (anchor < 0) anchor = content.IndexOf("rules.push('NETWORK,UDP,REJECT');", StringComparison.Ordinal);
            if (anchor < 0) anchor = content.IndexOf("config.rules = rules;", StringComparison.Ordinal);
            if (anchor >= 0)
            {
                updated = content.Insert(anchor, injection);
            }
            else
            {
                return (false, "未识别到规则写入位置，请复制规则手动添加");
            }

            File.WriteAllText(scriptPath, updated, new UTF8Encoding(false));
            return (true, $"已写入 Clash Verge 脚本并备份，请在 Clash Verge 中重新加载配置生效");
        }

        public static bool IsKnownConflictingVpnAdapter(string adapterName)
        {
            if (string.IsNullOrWhiteSpace(adapterName)) return false;
            if (string.Equals(adapterName, EasyTierEngine.DeviceName, StringComparison.OrdinalIgnoreCase)) return false;
            string lower = adapterName.ToLowerInvariant();
            return ConflictingAdapters.Any(item => !item.Label.Contains("TUN") && lower.Contains(item.Needle));
        }

        public static Task<(bool Ok, string Message)> SetAdapterEnabledAsync(string adapterName, bool enabled)
        {
            return Task.Run(() =>
            {
                if (!IsKnownConflictingVpnAdapter(adapterName))
                {
                    return (false, $"仅允许切换已知虚拟局域网网卡，已拒绝操作：{adapterName}");
                }
                string escaped = adapterName.Replace("'", "''");
                string cmd = enabled ? "Enable-NetAdapter" : "Disable-NetAdapter";
                string output = GameNetTuner.RunPowerShell(
                    $"$ErrorActionPreference='Stop'; {cmd} -Name '{escaped}' -Confirm:$false; 'OK'",
                    15000);
                return output.Contains("OK")
                    ? (true, enabled ? $"已重新启用网卡 {adapterName}" : $"已禁用冲突网卡 {adapterName}")
                    : (false, $"切换网卡失败：{output.Trim()}");
            });
        }

        public static async Task<List<CheckResult>> RunAsync(
            MeshSettings settings,
            EasyTierBinaries? binaries,
            NodeSnapshot? node,
            CancellationToken cancellationToken)
        {
            var results = new List<CheckResult>();

            results.Add(IsAdministrator()
                ? new CheckResult("管理员权限", "已就绪", CheckLevel.Ok)
                : new CheckResult("管理员权限", "请以管理员身份启动", CheckLevel.Fail));

            if (binaries == null)
            {
                results.Add(new CheckResult("EasyTier 引擎", "未安装", CheckLevel.Fail, "download_engine", "下载引擎"));
            }
            else
            {
                string version = await EasyTierLocator.ReadVersionAsync(binaries).ConfigureAwait(false);
                results.Add(new CheckResult("EasyTier 引擎", $"{version} · {binaries.Directory}", CheckLevel.Ok));
                results.Add(binaries.HasWintun
                    ? new CheckResult("WinTun 驱动", "已就绪", CheckLevel.Ok)
                    : new CheckResult("WinTun 驱动", "缺少 wintun.dll", CheckLevel.Fail, "download_engine", "修复引擎"));
                results.Add(binaries.HasWinDivert
                    ? new CheckResult("广播转发组件", "WinDivert 已就绪", CheckLevel.Ok)
                    : new CheckResult("广播转发组件", "缺少 WinDivert64.sys", CheckLevel.Warn, "download_engine", "修复引擎"));
            }

            var nic = GameNetTuner.FindAdapter();
            if (nic == null)
            {
                results.Add(new CheckResult("虚拟网卡", "未建房（入房时自动创建）", CheckLevel.Info));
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
                    results.Add(new CheckResult("网卡优先级", $"当前跃点 {metric}，建议设为 1", CheckLevel.Warn, "tune_network", "一键优化"));
                }
                bool ruleExists = await Task.Run(GameNetTuner.FirewallRuleExists, cancellationToken).ConfigureAwait(false);
                results.Add(ruleExists
                    ? new CheckResult("防火墙", "已放行 NexDeskMesh 入站", CheckLevel.Ok)
                    : new CheckResult("防火墙", "未添加入站放行规则", CheckLevel.Warn, "tune_network", "一键放行"));
            }

            var ipv6 = GlobalIpv6Addresses();
            if (node != null)
            {
                results.Add(new CheckResult("本机 NAT", NatTypes.Describe(node.UdpNatType),
                    NatTypes.IsHard(node.UdpNatType) ? CheckLevel.Warn : CheckLevel.Ok));
            }
            if (ipv6.Count > 0)
            {
                results.Add(new CheckResult("公网 IPv6", $"{ipv6[0]}（支持免中继直连）", CheckLevel.Ok));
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
                results.Add(ipv6.Count > 0
                    ? new CheckResult("中继服务器", "纯直连模式（已检测到公网 IPv6，邀请码自动携带直连地址）", CheckLevel.Ok)
                    : new CheckResult("中继服务器", "未配置中继；如双方均无公网 IPv6，可在「加速与中继」填入自建中继", CheckLevel.Info));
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
            string? clashScript = FindClashVergeScript();
            bool clashPatched = IsClashVergeEasyTierDirect(clashScript);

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
                        if (proxy)
                        {
                            if (clashPatched)
                            {
                                yield return new CheckResult(
                                    "代理 TUN",
                                    $"{label} 已配置 easytier-core.exe 直连",
                                    CheckLevel.Ok);
                            }
                            else if (clashScript != null)
                            {
                                yield return new CheckResult(
                                    "代理 TUN",
                                    $"检测到 {label}（{nic.Name}），未放行 easytier-core.exe 进程",
                                    CheckLevel.Warn,
                                    FixId: "patch_clash_verge",
                                    FixLabel: "写入 Clash 直连规则",
                                    FixPayload: ClashRulesSnippet,
                                    Guide: "写入后在 Clash Verge 点击刷新/重载配置生效");
                            }
                            else
                            {
                                yield return new CheckResult(
                                    "代理 TUN",
                                    $"检测到 {label}（{nic.Name}），建议直连 easytier-core.exe 与 10.144.144.0/24",
                                    CheckLevel.Warn,
                                    FixId: "copy_clash_rules",
                                    FixLabel: "复制直连规则",
                                    FixPayload: ClashRulesSnippet);
                            }
                        }
                        else
                        {
                            yield return new CheckResult(
                                "其他虚拟网卡",
                                $"{label}（{nic.Name}）处于启用状态；仅当游戏搜不到房间时需禁用",
                                CheckLevel.Info,
                                FixId: IsKnownConflictingVpnAdapter(nic.Name) ? "disable_adapter" : "open_ncpa",
                                FixLabel: IsKnownConflictingVpnAdapter(nic.Name) ? "暂时禁用" : "打开网络面板",
                                FixPayload: nic.Name);
                        }
                        break;
                    }
                }
            }
        }

        public static async Task<CheckResult> ProbeRelayAsync(string relay, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(relay, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                return new CheckResult("中继 " + relay, "地址格式无效", CheckLevel.Fail, "clean_dead_relays", "移除失效中继", relay);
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
            catch
            {
                return new CheckResult(title, "域名已失效或无法解析", CheckLevel.Fail, "clean_dead_relays", "移除失效中继", relay);
            }
            if (addresses.Length == 0)
            {
                return new CheckResult(title, "域名无解析记录", CheckLevel.Fail, "clean_dead_relays", "移除失效中继", relay);
            }
            if (addresses.All(IsFakeIp))
            {
                return new CheckResult(title, $"解析到代理 Fake-IP ({addresses[0]})", CheckLevel.Warn, "copy_clash_rules", "复制直连规则", ClashRulesSnippet);
            }
            if (!string.Equals(uri.Scheme, "tcp", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            {
                return new CheckResult(title, $"已解析 {addresses[0]}", CheckLevel.Info);
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var client = new TcpClient(addresses[0].AddressFamily);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(TimeSpan.FromSeconds(4));
                await client.ConnectAsync(addresses[0], uri.Port, connectCts.Token).ConfigureAwait(false);
                return new CheckResult(title, $"可达 · {addresses[0]} · {watch.ElapsedMilliseconds} ms", CheckLevel.Ok);
            }
            catch
            {
                return new CheckResult(title, $"连接超时或拒绝 ({addresses[0]}:{uri.Port})", CheckLevel.Fail, "clean_dead_relays", "移除失效中继", relay);
            }
        }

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
                        if ((first & 0xE0) != 0x20) continue;
                        if (unicast.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred) continue;
                        list.Add((address, unicast.SuffixOrigin == SuffixOrigin.Random ? 1 : 0));
                    }
                }
            }
            catch
            {
                // Ignore enumeration failures.
            }
            return list.OrderBy(item => item.Rank).Select(item => item.Address).Distinct().Take(2).ToList();
        }
    }
}
