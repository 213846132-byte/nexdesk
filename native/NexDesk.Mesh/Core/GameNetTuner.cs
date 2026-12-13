using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Mesh.Core
{
    /// <summary>Sets the virtual adapter metric so LAN broadcasts prefer the mesh.</summary>
    public static class GameNetTuner
    {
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

        public static Task<string> ApplyMetricAsync()
        {
            return Task.Run(() =>
            {
                string alias = EasyTierEngine.DeviceName;
                string output = RunPowerShell(
                    $"$alias = '{alias}'\n" +
                    "if (-not (Get-NetAdapter -Name $alias -ErrorAction SilentlyContinue)) { 'NOADAPTER'; exit }\n" +
                    "Set-NetIPInterface -InterfaceAlias $alias -AddressFamily IPv4 -InterfaceMetric 1 -ErrorAction Stop\n" +
                    "Set-NetIPInterface -InterfaceAlias $alias -AddressFamily IPv6 -InterfaceMetric 1 -ErrorAction SilentlyContinue\n" +
                    "'METRIC=' + (Get-NetIPInterface -InterfaceAlias $alias -AddressFamily IPv4 -ErrorAction Stop).InterfaceMetric", 15000);
                string result = output.Trim();
                if (result == "NOADAPTER") return "未找到虚拟网卡 NexDeskMesh。";
                if (result == "METRIC=1") return "虚拟网卡 IPv4 跃点已设为 1。";
                return "未能确认虚拟网卡跃点已调整。";
            });
        }

        public static string RunPowerShell(string script, int timeoutMs)
        {
            try
            {
                // Windows PowerShell writes module-loading progress as CLIXML to stderr.
                // Keep progress out of the status token without suppressing command errors.
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(
                    "$ProgressPreference = 'SilentlyContinue'\n" + script));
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
                    try
                    {
                        process.Kill(true);
                        process.WaitForExit(2000);
                    }
                    catch (InvalidOperationException) { /* Already exited. */ }
                    catch (System.ComponentModel.Win32Exception) { /* Status remains unknown on timeout. */ }
                    return "TIMEOUT";
                }
                if (process.ExitCode != 0) return "ERROR " + process.ExitCode;
                return stdout.Result + (stderr.Result.Length > 0 ? "\n" + stderr.Result : string.Empty);
            }
            catch (Exception error)
            {
                return "ERROR " + error.Message;
            }
        }
    }
}
