using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Setup;

internal static partial class Program
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly string[] Executables =
    {
        Package.SetupName, Package.AppName, "runtime/node.exe", "runtime/NexDesk.WinBridge.exe",
        "runtime/NexDesk.Stream.Host.exe", "runtime/NexDesk.Stream.Viewer.exe",
        "easytier/easytier-core.exe", "easytier/easytier-cli.exe", "boot-presence/NexDesk.BootPresence.exe"
    };
    private static readonly string[] RuntimeFiles =
    {
        "NexDesk.dll", "coreclr.dll", "runtime/coreclr.dll", "WebView2Loader.dll", "easytier/wintun.dll",
        "easytier/WinDivert64.sys", "easytier/Packet.dll", "runtime/apps/desktop-ui/dist/index.html",
        "runtime/apps/signaling-server/dist/index.js", "runtime/apps/agent/dist/index.js",
        "runtime/apps/cli-mcp/dist/cli.js", "runtime/apps/cli-mcp/dist/mcp.js",
        "runtime/NexDesk.Stream.Host.deps.json", "runtime/NexDesk.Stream.Host.runtimeconfig.json",
        "runtime/NexDesk.Stream.Viewer.deps.json", "runtime/NexDesk.Stream.Viewer.runtimeconfig.json"
    };

    private static async Task<int> Main(string[] args)
    {
        // A new subdirectory in the specified sandbox is the only writable test target.
        if (args.Length == 0 || !Directory.Exists(args[0])) throw new ArgumentException("Specify an existing sandbox directory.");
        bool releaseLifecycle = args.Length == 3 && args[2] is "--release-lifecycle" or "--r4-lifecycle";
        if (args.Length > 2 && !releaseLifecycle) throw new ArgumentException("Unknown setup test option.");
        string parent = Path.GetFullPath(args[0]);
        SecurePaths.NoLinksInPath(parent);
        string test = Path.Combine(parent, "setup-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(test);
        try
        {
            await TestLifecycle(test);
            TestArchives(test);
            await TestSource(test);
            if (releaseLifecycle)
            {
                await TestReleaseLifecycle(test, Path.GetFullPath(args[1]));
                Console.WriteLine("Setup checks passed. Packaged Node ran offline. Windows install and startup registration callbacks were simulated.");
            }
            else
            {
                if (args.Length > 1) TestReleaseArchive(test, Path.GetFullPath(args[1]));
                using var identity = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    await TestMachinePermissions(test);
                Console.WriteLine("Setup checks passed. No shipping executable was run.");
            }
            return 0;
        }
        finally { SecurePaths.DeleteTree(test); }
    }

    private static string Json(string version, string platform = "win-x64", int protocol = 1, int minimum = 1) =>
        $"{{\"version\":\"{version}\",\"platform\":\"{platform}\",\"protocol\":{protocol},\"minimumUpdater\":{minimum}}}";

    private static PackageMetadata Meta(string version) => PackageMetadata.Read(Json(version));

    private static void Assert(bool condition, string scenario)
    {
        if (!condition) throw new Exception("Unexpected result: " + scenario);
    }

    private static async Task Reject(Func<Task> test, string scenario)
    {
        try { await test(); }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or OperationCanceledException)
        {
            return;
        }
        throw new Exception("Unexpected success: " + scenario);
    }

    private static void Reject(Action test, string scenario) =>
        Reject(() => { test(); return Task.CompletedTask; }, scenario).GetAwaiter().GetResult();

    private static void MakeArchive(string archivePath, string version,
        Action<Dictionary<string, byte[]>>? alterFiles = null, Action<ZipArchive>? alterArchive = null)
    {
        var files = new Dictionary<string, byte[]>();
        foreach (string file in RuntimeFiles) files.Add(file, Utf8.GetBytes(version));
        var executable = new byte[72];
        executable[0] = 0x4d;
        executable[1] = 0x5a;
        executable[60] = 64;
        executable[64] = 0x50;
        executable[65] = 0x45;
        executable[68] = 0x64;
        executable[69] = 0x86;
        foreach (string file in Executables) files.Add(file, executable);
        files.Add(Package.VersionName, Utf8.GetBytes(Json(version)));
        alterFiles?.Invoke(files);
        var hashes = files.Select(pair => $"{Package.Hash(new MemoryStream(pair.Value))}  {pair.Key}").ToArray();
        files.Add(Package.ChecksumsName, Utf8.GetBytes(string.Join("\n", hashes)));
        using var archive = new ZipArchive(File.Create(archivePath), ZipArchiveMode.Create);
        foreach (var pair in files)
        {
            using var entry = archive.CreateEntry(pair.Key).Open();
            entry.Write(pair.Value, 0, pair.Value.Length);
        }
        alterArchive?.Invoke(archive);
    }

    private static string HashFile(string path)
    {
        using var input = File.OpenRead(path);
        return Package.Hash(input);
    }

    private static Task<string?> Apply(ManagedInstall install, string archive, string version,
        bool repair = false, bool accept = true) => install.ApplyAsync(Meta(version), repair, (destination, _) =>
        {
            File.Copy(archive, destination);
            return Task.FromResult(HashFile(archive));
        }, () => accept, CancellationToken.None);

    private static async Task TestLifecycle(string test)
    {
        string first = Path.Combine(test, "first.zip"), second = Path.Combine(test, "second.zip");
        MakeArchive(first, "1.0.0");
        MakeArchive(second, "1.1.0");
        string config = Path.Combine(test, "user-settings.json");
        File.WriteAllText(config, "user data");
        string root = Path.Combine(test, "machine");
        string? registered = null;
        bool startup = false;
        bool failRegistration = false;
        bool failStartup = false;
        bool failFirewall = false;
        var firewallCalls = new List<string>();
        var install = new ManagedInstall(root, protect: false, metadata =>
        {
            registered = metadata?.Version.Text;
            if (failRegistration && registered == "1.1.0") throw new IOException("simulated cutover failure");
        }, enabled =>
        {
            if (failStartup) throw new IOException("simulated startup registration failure");
            startup = enabled;
        }, arguments =>
        {
            firewallCalls.Add(arguments);
            if (failFirewall && arguments.Contains(" add rule ")) return new FirewallCommandResult(1, "simulated firewall failure");
            return new FirewallCommandResult(0, "Ok.");
        });
        await Apply(install, first, "1.0.0");
        Assert(registered == "1.0.0" && install.Installed()!.Version.Text == registered, "first install");
        string hostProgram = Path.Combine(root, "live", "app", "runtime", "NexDesk.Stream.Host.exe");
        Assert(install.FirewallStatus == "ok", "post-install native stream firewall rule status recorded");
        Assert(firewallCalls.Contains("advfirewall firewall delete rule name=\"" + ManagedInstall.NativeStreamFirewallRuleName + "\""),
            "stale native stream firewall rule removed before re-adding");
        Assert(firewallCalls.Contains("advfirewall firewall add rule name=\"" + ManagedInstall.NativeStreamFirewallRuleName +
            "\" dir=in action=allow protocol=UDP program=\"" + hostProgram + "\" profile=private,domain enable=yes"),
            "idempotent inbound UDP native stream firewall rule for live host executable");
        const string user = "S-1-5-21-100-101-102-1001", other = "S-1-5-21-100-101-102-1002";
        Assert(!startup && !install.LogonEnabled(user), "startup is off until explicitly enabled");
        failStartup = true;
        Reject(() => install.SetLogonEnabled(user, true), "startup preference rolls back on registration error");
        Assert(!install.LogonEnabled(user), "failed opt-in did not leave a preference");
        failStartup = false;
        install.SetLogonEnabled(user, true);
        Assert(startup && install.LogonEnabled(user) && !install.LogonEnabled(other), "startup opt-in is only for one SID");
        install.SetLogonEnabled(other, true);
        install.SetLogonEnabled(user, false);
        Assert(startup && !install.LogonEnabled(user) && install.LogonEnabled(other), "removing one user preserves other preferences");
        install.SetLogonEnabled(other, false);
        Assert(!startup, "the last opt-out removes the startup entry");
        install.SetLogonEnabled(user, true);
        await Reject(() => Apply(install, second, "1.1.0", accept: false), "cancel after integrity check");
        string node = Path.Combine(install.App, "runtime", "node.exe");
        File.Delete(node);
        File.Delete(Path.Combine(install.App, Package.VersionName));
        File.Delete(Path.Combine(install.App, Package.ChecksumsName));
        await Apply(install, first, "1.0.0", repair: true);
        Assert(File.Exists(node), "same-version repair without intact inner metadata");
        Assert(startup && install.LogonEnabled(user), "repair preserves opt-in");
        await Reject(() => Apply(install, second, "1.1.0", repair: true), "repair cannot switch releases");
        var runLock = Path.Combine(root, "run.lock");
        using (new FileStream(runLock, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Reject(() => Apply(install, second, "1.1.0"), "running desktop prevents switching");
        using (new FileStream(Path.Combine(root, "maintenance.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Reject(() => Apply(install, second, "1.1.0"), "concurrent maintenance rejected");
        failRegistration = true;
        await Reject(() => Apply(install, second, "1.1.0"), "failure after moving new version restores old version");
        Assert(registered == "1.0.0", "registration rolled back");
        Assert(startup && install.LogonEnabled(user), "update rollback preserves opt-in");
        Package.Verify(install.App, Meta("1.0.0"));
        failRegistration = false;
        // Simulate power loss after moving the old directory out of the way.
        Directory.Move(Path.Combine(root, "live"), Path.Combine(root, "previous"));
        File.WriteAllText(Path.Combine(root, "transaction"), "replace");
        await Reject(() => Apply(install, second, "1.1.0", accept: false), "unfinished update recovered before next attempt");
        Package.Verify(install.App, Meta("1.0.0"));
        int firewallAddsBeforeUpdate = firewallCalls.FindAll(call => call.Contains(" add rule ")).Count;
        await Apply(install, second, "1.1.0");
        Assert(registered == "1.1.0", "updated version registered");
        Assert(startup && install.LogonEnabled(user), "successful update preserves opt-in");
        int firewallAddsAfterUpdate = firewallCalls.FindAll(call => call.Contains(" add rule ")).Count;
        Assert(firewallAddsAfterUpdate == firewallAddsBeforeUpdate + 1 && install.FirewallStatus == "ok",
            "upgrade re-applies the same firewall rule idempotently");
        failFirewall = true;
        string? firewallWarning = await Apply(install, second, "1.1.0", repair: true);
        Assert(firewallWarning != null && firewallWarning.Contains("防火墙") &&
            install.FirewallStatus.StartsWith("failed(1)", StringComparison.Ordinal),
            "firewall failure is recorded as non-blocking warning");
        Assert(install.Installed()!.Version.Text == "1.1.0" && File.Exists(Path.Combine(install.App, "runtime", "NexDesk.Stream.Host.exe")),
            "firewall failure does not roll back a successful install");
        failFirewall = false;
        await Reject(() => Apply(install, first, "1.0.0"), "downgrade");
        string extra = Path.Combine(install.App, "settings.json");
        File.WriteAllText(extra, "settings placed alongside the app");
        Reject(() => install.Uninstall(), "extra file blocks deleting the app tree");
        Assert(File.Exists(extra), "extra file preserved");
        File.Delete(extra);
        install.Uninstall();
        Assert(!install.IsPresent && registered == null && File.ReadAllText(config) == "user data",
            "uninstall removes managed files and preserves external settings");
        Assert(!startup && !install.LogonEnabled(user), "uninstall clears startup registration and user opt-in");
        Console.WriteLine("Install, repair, confirmation, locking, update rollback, crash recovery and uninstall passed.");
    }

    private static void TestArchives(string test)
    {
        var current = Meta("1.0.0");
        Assert(new ReleaseVersion("1.0.0-rc.10").CompareTo(new ReleaseVersion("1.0.0-rc.2")) > 0, "numeric pre-release ordering");
        Assert(current.Version.CompareTo(new ReleaseVersion("1.0.0-rc.10")) > 0, "stable release ordering");
        Assert(current.Version.CompareTo(new ReleaseVersion("1.0.0+build")) == 0, "consistent build metadata ordering");
        Assert(PackageMetadata.Read(Json("1.0.0", "win-arm64")).CompatibilityError() != null, "unsupported platform");
        Assert(PackageMetadata.Read(Json("1.0.0", minimum: 2)).CompatibilityError() != null, "newer updater");
        Assert(PackageMetadata.Read(Json("1.0.0", protocol: 2)).CompatibilityError() != null, "newer protocol");
        foreach (string bad in new[] { "../escape", @"..\escape", "/rooted", "a/../escape", "a:stream", "CON.txt", "com¹", "name. ", "foo//bar", "NEXDES~1" })
            Reject(() => Package.RelativePath(bad), bad);
        string archive = Path.Combine(test, "good.zip");
        MakeArchive(archive, "1.0.0");
        string stage = Path.Combine(test, "stage");
        Reject(() => Package.Extract(archive, new string('0', 64), stage, current), "mismatched outer hash");
        int scenario = 0;
        foreach (var modify in new Action<ZipArchive>[]
        {
            zip => zip.CreateEntry("../escape"),
            zip => zip.CreateEntry("runtime/NODE.exe"),
            zip => zip.CreateEntry("runtime/link").ExternalAttributes = unchecked((int)0xa1ff0000),
            zip => zip.CreateEntry("runtime/reparse").ExternalAttributes = 0x400,
            zip => zip.CreateEntry("unlisted.exe")
        })
        {
            string bad = Path.Combine(test, "bad" + scenario + ".zip");
            MakeArchive(bad, "1.0.0", alterArchive: modify);
            Reject(() => Package.Extract(bad, HashFile(bad), stage + scenario, current), "invalid archive " + scenario);
            ++scenario;
        }
        string incompatible = Path.Combine(test, "incompatible.zip");
        MakeArchive(incompatible, "1.0.0", files => files[Package.VersionName] = Utf8.GetBytes(Json("1.0.0", "win-arm64")));
        Reject(() => Package.Extract(incompatible, HashFile(incompatible), stage + "platform", current), "inner/outer version mismatch");
        foreach (string missing in new[]
        {
            "runtime/NexDesk.Stream.Host.exe", "runtime/NexDesk.Stream.Viewer.exe",
            "runtime/NexDesk.Stream.Host.deps.json", "runtime/NexDesk.Stream.Host.runtimeconfig.json",
            "runtime/NexDesk.Stream.Viewer.deps.json", "runtime/NexDesk.Stream.Viewer.runtimeconfig.json",
        })
        {
            string badMissing = Path.Combine(test, "missing-" + missing.Replace('/', '_') + ".zip");
            MakeArchive(badMissing, "1.0.0", files => files.Remove(missing));
            Reject(() => Package.Extract(badMissing, HashFile(badMissing), stage + "-" + missing.Replace('/', '_'), current),
                "missing required native stream file " + missing);
        }
        string link = Path.Combine(test, "hardlink.zip");
        Assert(CreateHardLink(link, archive, IntPtr.Zero), "NTFS hardlink fixture");
        try { Reject(() => Package.Extract(link, HashFile(archive), stage + "link", current), "hardlink archive refused"); }
        finally { File.Delete(link); }
        Console.WriteLine("Compatibility, archive integrity, traversal, hardlinks, reparse points and case collisions passed.");
    }

    private static async Task TestSource(string test)
    {
        using var official = new GitHubReleases(new Stub(uri =>
        {
            if (uri.Host == "api.github.com")
                return Response("{\"tag_name\":\"v1.0.0\",\"draft\":false,\"prerelease\":false}");
            if (uri.AbsoluteUri == "https://github.com/sldgtr/nexdesk/releases/download/v1.0.0/version.json")
                return Redirect("https://release-assets.githubusercontent.com/metadata");
            if (uri.AbsoluteUri == "https://release-assets.githubusercontent.com/metadata") return Response(Json("1.0.0"));
            throw new Exception("unexpected endpoint " + uri);
        }));
        Assert((await official.ReadReleaseAsync(null, CancellationToken.None)).Version.Text == "1.0.0", "pinned official release");
        using var untrusted = new GitHubReleases(new Stub(_ => Redirect("https://github.com.example.org/release")));
        await Reject(() => untrusted.ReadReleaseAsync(new ReleaseVersion("1.0.0"), CancellationToken.None), "non-GitHub redirect");
        using var mismatch = new GitHubReleases(new Stub(_ => Response(Json("1.0.1"))));
        await Reject(() => mismatch.ReadReleaseAsync(new ReleaseVersion("1.0.0"), CancellationToken.None), "metadata differs from pinned tag");
        byte[] payload = File.ReadAllBytes(Path.Combine(test, "first.zip"));
        string expected = Package.Hash(new MemoryStream(payload));
        const string release = "https://github.com/sldgtr/nexdesk/releases/download/v1.0.0/";
        using var download = new GitHubReleases(new Stub(uri =>
        {
            if (uri.AbsoluteUri == release + Package.ChecksumsName) return Response(expected + "  " + Package.ArchiveName);
            if (uri.AbsoluteUri == release + Package.ArchiveName) return Redirect("https://release-assets.githubusercontent.com/test-zip");
            if (uri.AbsoluteUri == "https://release-assets.githubusercontent.com/test-zip")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            throw new Exception("unexpected endpoint " + uri);
        }));
        string local = Path.Combine(test, "downloaded.zip");
        Assert(await download.DownloadAsync(Meta("1.0.0"), local, CancellationToken.None) == expected &&
            HashFile(local) == expected, "download uses fixed release checksum and archive assets");
        Console.WriteLine("Mocked GitHub discovery, pinned paths and redirect rejection passed.");
    }

    private static void TestReleaseArchive(string test, string archive)
    {
        string directory = Path.GetDirectoryName(archive)!;
        var hashes = Package.ParseChecksums(File.ReadAllText(Path.Combine(directory, Package.ChecksumsName)));
        var version = PackageMetadata.Read(File.ReadAllText(Path.Combine(directory,
            Path.GetFileNameWithoutExtension(archive), Package.VersionName)));
        Package.Extract(archive, hashes[Package.ArchiveName], Path.Combine(test, "real-package"), version);
        Console.WriteLine($"Actual package {version.Version.Text} passed outer hash, all payload checks and x64 validation.");
    }

    private static async Task TestMachinePermissions(string test)
    {
        // Exercise production ACL rules and file switching inside the sandbox only.
        SecurePaths.RequireProtected(new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        string original = Path.Combine(test, "link-target");
        string link = Path.Combine(test, "directory-link");
        Directory.CreateDirectory(original);
        Assert(CreateSymbolicLink(link, original, 1), "actual directory symlink fixture");
        try { Reject(() => SecurePaths.NoLinksInPath(Path.Combine(link, "new")), "real reparse point refused"); }
        finally { Directory.Delete(link); }
        string parent = Path.Combine(test, "protected-parent");
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FR;;;BU)");
        Directory.CreateDirectory(parent, security);
        var setupFirewallCalls = new List<string>();
        var setup = new ManagedInstall(Path.Combine(parent, "NexDesk"), true, _ => { }, null, arguments =>
        {
            setupFirewallCalls.Add(arguments);
            return new FirewallCommandResult(0, "Ok.");
        });
        await Apply(setup, Path.Combine(test, "first.zip"), "1.0.0");
        Assert(setup.FirewallStatus == "ok" && setupFirewallCalls.Exists(call => call.Contains("add rule") &&
            call.Contains("NexDesk.Stream.Host.exe")), "protected install ensures the native stream firewall rule");
        Assert(File.Exists(setup.Manager), "verified helper installed with protected DACL");
        SecurePaths.RequireProtected(new FileInfo(setup.Manager));
        SecurePaths.RequireManagedTree(setup.App);
        const string user = "S-1-5-21-100-101-102-1001";
        setup.SetLogonEnabled(user, true);
        SecurePaths.RequireProtected(new FileInfo(Path.Combine(setup.Root, LogonPreferences.LauncherName)));
        await Apply(setup, Path.Combine(test, "second.zip"), "1.1.0");
        Assert(setup.Installed()!.Version.Text == "1.1.0", "protected root supports update");
        Console.WriteLine("Protected root, lock files and manager ACLs passed with elevated sandbox fixture.");
    }

    private static HttpResponseMessage Response(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Utf8, "application/json") };

    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect)
        { Headers = { Location = new Uri(url) } };

    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<Uri, HttpResponseMessage> _handle;
        internal Stub(Func<Uri, HttpResponseMessage> handle) => _handle = handle;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handle(request.RequestUri!));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string file, string existingFile, IntPtr reserved);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CreateSymbolicLink(string path, string target, int flags);
}
