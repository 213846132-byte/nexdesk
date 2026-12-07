using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Mesh.Core
{
    /// <summary>
    /// Windows-side tweaks that make LAN games actually see each other over the
    /// virtual adapter:
    ///  * interface metric 1 so 255.255.255.255 broadcasts and multicast leave via the mesh NIC;
    ///  * Private network category, so games' own firewall rules apply;
    ///  * an inbound allow rule scoped to the mesh adapter only.
    /// </summary>
    public static class GameNetTuner
    {
        public const string FirewallRuleName = "NexDesk-Mesh-VLAN-In";
        public const string CoreRuleName = "NexDesk-Mesh-Core-In";

        public static NetworkInterface? FindAdapter()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(nic => string.Equals(nic.Name, EasyTierEngine.DeviceName, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        public static async Task<NetworkInterface?> WaitForAdapterAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout && !cancellationToken.IsCancellationRequested)
            {
                var nic = FindAdapter();
                if (nic != null && nic.OperationalStatus == OperationalStatus.Up &&
                    nic.GetIPProperties().UnicastAddresses.Any(address => address.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
                {
                    return nic;
                }
                await Task.Delay(800, cancellationToken).ConfigureAwait(false);
            }
            return FindAdapter();
        }

        public static int? CurrentMetric()
        {
            try
            {
                return FindAdapter()?.GetIPProperties().GetIPv4Properties() is { } props ? QueryMetric(props.Index) : null;
            }
            catch
            {
                return null;
            }
        }

        private static int? QueryMetric(int index)
        {
            string output = RunPowerShell($"(Get-NetIPInterface -InterfaceIndex {index} -AddressFamily IPv4 -ErrorAction SilentlyContinue).InterfaceMetric", 8000);
            return int.TryParse(output.Trim(), out int metric) ? metric : null;
        }

        public static Task<string> ApplyAsync(bool tuneMetric, bool firewall, string? corePath = null)
        {
            return Task.Run(() =>
            {
                string alias = EasyTierEngine.DeviceName;
                var script = new StringBuilder();
                script.AppendLine("$ErrorActionPreference = 'Continue'");
                script.AppendLine($"$alias = '{alias}'");
                script.AppendLine("$a = Get-NetAdapter -Name $alias -ErrorAction SilentlyContinue");
                script.AppendLine("if (-not $a) { 'NOADAPTER'; exit }");
                if (tuneMetric)
                {
                    script.AppendLine("Set-NetIPInterface -InterfaceAlias $alias -AddressFamily IPv4 -InterfaceMetric 1 -ErrorAction SilentlyContinue");
                    script.AppendLine("Set-NetIPInterface -InterfaceAlias $alias -AddressFamily IPv6 -InterfaceMetric 1 -ErrorAction SilentlyContinue");
                    script.AppendLine("'METRIC=' + (Get-NetIPInterface -InterfaceAlias $alias -AddressFamily IPv4).InterfaceMetric");
                }
                if (firewall)
                {
                    script.AppendLine("$profileOk = $false");
                    script.AppendLine("for ($i = 0; $i -lt 6 -and -not $profileOk; $i++) {");
                    script.AppendLine("  try { Set-NetConnectionProfile -InterfaceAlias $alias -NetworkCategory Private -ErrorAction Stop; $profileOk = $true } catch { Start-Sleep -Milliseconds 800 }");
                    script.AppendLine("}");
                    script.AppendLine("'PROFILE=' + $(if ($profileOk) { 'Private' } else { 'Unchanged' })");
                    script.AppendLine($"$rule = Get-NetFirewallRule -Name '{FirewallRuleName}' -ErrorAction SilentlyContinue");
                    script.AppendLine("if (-not $rule) {");
                    script.AppendLine($"  New-NetFirewallRule -Name '{FirewallRuleName}' -DisplayName 'NexDesk 联机 - 虚拟局域网入站放行' -Description 'Allow all inbound traffic on the NexDesk Mesh virtual LAN adapter (LAN games, ping, file sharing).' -Direction Inbound -Action Allow -InterfaceAlias $alias -Profile Any | Out-Null");
                    script.AppendLine("}");
                    if (!string.IsNullOrWhiteSpace(corePath))
                    {
                        // Lets friends reach our EasyTier listener directly (public IPv6 / UPnP) instead of via relay.
                        string program = corePath.Replace("'", "''");
                        script.AppendLine($"$coreRule = Get-NetFirewallRule -Name '{CoreRuleName}' -ErrorAction SilentlyContinue");
                        script.AppendLine($"if ($coreRule) {{ Set-NetFirewallRule -Name '{CoreRuleName}' -Program '{program}' -ErrorAction SilentlyContinue }}");
                        script.AppendLine($"else {{ New-NetFirewallRule -Name '{CoreRuleName}' -DisplayName 'NexDesk 联机 - EasyTier 直连入站' -Direction Inbound -Action Allow -Program '{program}' -Profile Any | Out-Null }}");
                    }
                    script.AppendLine("'FIREWALL=OK'");
                }
                string output = RunPowerShell(script.ToString(), 30000);
                return Summarize(output);
            });
        }

        public static Task<string> RemoveFirewallRuleAsync()
        {
            return Task.Run(() =>
            {
                string output = RunPowerShell($"Remove-NetFirewallRule -Name '{FirewallRuleName}' -ErrorAction SilentlyContinue; Remove-NetFirewallRule -Name '{CoreRuleName}' -ErrorAction SilentlyContinue; 'REMOVED'", 15000);
                return output.Contains("REMOVED") ? "已删除 NexDesk 联机防火墙规则" : "删除失败：" + output.Trim();
            });
        }

        public static bool FirewallRuleExists()
        {
            return RunPowerShell($"if (Get-NetFirewallRule -Name '{FirewallRuleName}' -ErrorAction SilentlyContinue) {{ 'YES' }} else {{ 'NO' }}", 10000).Contains("YES");
        }

        private static string Summarize(string output)
        {
            if (output.Contains("NOADAPTER"))
            {
                return "未找到虚拟网卡 NexDeskMesh（引擎是否已以管理员权限运行？）";
            }
            var parts = new System.Collections.Generic.List<string>();
            foreach (string line in output.Split('\n').Select(item => item.Trim()))
            {
                if (line.StartsWith("METRIC=", StringComparison.Ordinal)) parts.Add("网卡优先级 " + line.Substring(7));
                else if (line == "PROFILE=Private") parts.Add("网络类型=专用");
                else if (line == "PROFILE=Unchanged") parts.Add("网络类型未改动（系统仍在识别网络）");
                else if (line == "FIREWALL=OK") parts.Add("防火墙已放行");
            }
            return parts.Count > 0 ? "已优化：" + string.Join("，", parts) : "未执行任何优化：" + output.Trim();
        }

        public static string RunPowerShell(string script, int timeoutMs)
        {
            try
            {
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                var info = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(info)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(true); } catch { /* ignore */ }
                    return "TIMEOUT";
                }
                return stdout.Result + (stderr.Result.Length > 0 ? "\n" + stderr.Result : string.Empty);
            }
            catch (Exception error)
            {
                return "ERROR " + error.Message;
            }
        }
    }
}
