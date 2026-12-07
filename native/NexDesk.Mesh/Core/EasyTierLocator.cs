using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NexDesk.Mesh.Core
{
    /// <summary>Resolved EasyTier binaries.</summary>
    public sealed record EasyTierBinaries(string Directory, string CorePath, string CliPath)
    {
        public bool HasWintun => File.Exists(Path.Combine(Directory, "wintun.dll"));
        public bool HasWinDivert => File.Exists(Path.Combine(Directory, "WinDivert64.sys"));
    }

    /// <summary>Finds a usable EasyTier distribution, downloading it on demand.</summary>
    public static class EasyTierLocator
    {
        public const string PinnedVersion = "v2.6.4";
        private const string AssetPattern = "easytier-windows-x86_64-";

        public static string ManagedDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexDesk", "easytier");

        public static IEnumerable<string> CandidateDirectories()
        {
            string? env = Environment.GetEnvironmentVariable("NEXDESK_EASYTIER_DIR");
            if (!string.IsNullOrWhiteSpace(env))
            {
                yield return env;
            }
            string? coreEnv = Environment.GetEnvironmentVariable("NEXDESK_EASYTIER_PATH");
            if (!string.IsNullOrWhiteSpace(coreEnv))
            {
                string? dir = Path.GetDirectoryName(coreEnv);
                if (dir != null)
                {
                    yield return dir;
                }
            }
            string baseDir = AppContext.BaseDirectory;
            yield return Path.Combine(baseDir, "easytier");
            yield return baseDir;
            yield return ManagedDirectory;

            // Development checkout: walk up to the repo and use vendor/easytier.
            var current = new DirectoryInfo(baseDir);
            for (int depth = 0; current != null && depth < 8; depth++, current = current.Parent)
            {
                yield return Path.Combine(current.FullName, "vendor", "easytier", "easytier-windows-x86_64");
            }
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EasyTier");
        }

        public static EasyTierBinaries? Find()
        {
            foreach (string dir in CandidateDirectories())
            {
                try
                {
                    string core = Path.Combine(dir, "easytier-core.exe");
                    string cli = Path.Combine(dir, "easytier-cli.exe");
                    if (File.Exists(core) && File.Exists(cli))
                    {
                        return new EasyTierBinaries(Path.GetFullPath(dir), core, cli);
                    }
                }
                catch
                {
                    // Ignore malformed candidates.
                }
            }
            return null;
        }

        public static async Task<string> ReadVersionAsync(EasyTierBinaries binaries)
        {
            try
            {
                var info = new ProcessStartInfo(binaries.CorePath, "--version")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                };
                using var process = Process.Start(info)!;
                string output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                await process.WaitForExitAsync().ConfigureAwait(false);
                return output.Trim().Replace("easytier-core", string.Empty).Trim();
            }
            catch (Exception error)
            {
                return "未知 (" + error.Message + ")";
            }
        }

        /// <summary>
        /// Download the Windows x64 EasyTier release into %LOCALAPPDATA%\NexDesk\easytier.
        /// Tries GitHub first, then a GitHub accelerator mirror for mainland China.
        /// </summary>
        public static async Task<EasyTierBinaries> DownloadAsync(IProgress<string> progress, CancellationToken cancellationToken)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NexDesk-Mesh/0.1");

            string version = PinnedVersion;
            try
            {
                progress.Report("正在查询 EasyTier 最新版本…");
                using var latestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                latestCts.CancelAfter(TimeSpan.FromSeconds(8));
                string json = await http.GetStringAsync("https://api.github.com/repos/EasyTier/EasyTier/releases/latest", latestCts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                string? tag = doc.RootElement.GetProperty("tag_name").GetString();
                if (!string.IsNullOrWhiteSpace(tag) && doc.RootElement.GetProperty("assets").EnumerateArray()
                        .Any(asset => (asset.GetProperty("name").GetString() ?? string.Empty).StartsWith(AssetPattern, StringComparison.Ordinal)))
                {
                    version = tag;
                }
            }
            catch
            {
                progress.Report($"无法访问 GitHub API，改用内置版本 {PinnedVersion}");
            }

            string asset = $"{AssetPattern}{version}.zip";
            string direct = $"https://github.com/EasyTier/EasyTier/releases/download/{version}/{asset}";
            string[] urls = { direct, "https://ghfast.top/" + direct, "https://gh-proxy.com/" + direct };

            string tempZip = Path.Combine(Path.GetTempPath(), $"nexdesk-{asset}");
            Exception? lastError = null;
            foreach (string url in urls)
            {
                try
                {
                    progress.Report($"正在下载 {asset} …");
                    using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    long total = response.Content.Headers.ContentLength ?? 0;
                    await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var output = File.Create(tempZip))
                    {
                        var buffer = new byte[81920];
                        long received = 0;
                        int read;
                        var lastReport = Stopwatch.StartNew();
                        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            received += read;
                            if (lastReport.ElapsedMilliseconds > 300)
                            {
                                lastReport.Restart();
                                progress.Report(total > 0
                                    ? $"正在下载 EasyTier {version}：{received * 100 / total}%（{received / 1048576.0:F1}/{total / 1048576.0:F1} MB）"
                                    : $"正在下载 EasyTier {version}：{received / 1048576.0:F1} MB");
                            }
                        }
                    }
                    lastError = null;
                    break;
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = error;
                    progress.Report($"下载失败（{error.Message}），尝试下一个镜像…");
                }
            }
            if (lastError != null)
            {
                throw new InvalidOperationException("EasyTier 下载失败：" + lastError.Message, lastError);
            }

            progress.Report("正在解压 EasyTier…");
            string target = ManagedDirectory;
            Directory.CreateDirectory(target);
            using (var archive = ZipFile.OpenRead(tempZip))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }
                    // Flatten the "easytier-windows-x86_64/" folder inside the zip.
                    string destination = Path.Combine(target, entry.Name);
                    entry.ExtractToFile(destination, true);
                }
            }
            File.Delete(tempZip);

            var binaries = Find() ?? throw new InvalidOperationException("解压后未找到 easytier-core.exe");
            progress.Report($"EasyTier {version} 已就绪：{binaries.Directory}");
            return binaries;
        }
    }
}
