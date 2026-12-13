using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexDesk.Setup;

internal static partial class Program
{
    private const string Sixth = "b5e2f5b4f307d47a63a42bed6153547d52d826f8ba7819bdf18eb70e65d42556";
    private const string Fifth = "e0368b17b29eaff9cd9b42f16be911da2800ec22340b7d80fb035a2ea2cafd26";
    private const string Fourth = "b0cc9174221f0d89302a31b28d2b299bc97980c92d31f95b0b2e1487edcbc13b";
    private const int PayloadCount = 828;

    private static async Task TestReleaseLifecycle(string test, string archive)
    {
        SecurePaths.NoLinksInPath(archive);
        string archiveHash = HashFile(archive);
        Assert(Path.GetFileName(archive) == Package.ArchiveName, "expected package filename");
        string expectedVersion = archiveHash switch
        {
            Fourth => "0.0.0-local.4",
            Fifth => "0.0.0-local.5",
            Sixth => "0.0.0-local.6",
            _ => throw new InvalidDataException("Unknown release ZIP hash")
        };
        var release = Meta(expectedVersion);
        string root = Path.Combine(test, "release-install");
        string live = Path.Combine(root, "live");
        string previous = Path.Combine(root, "previous");
        string work = Path.Combine(root, "work");
        string configDir = Path.Combine(test, "release-user-data");
        Directory.CreateDirectory(configDir);
        string config = Path.Combine(configDir, "settings.json");
        File.WriteAllText(config, "{\"deviceName\":\"disposable-release-fixture\"}", Utf8);
        string originalConfig = HashFile(config);

        const string user = "S-1-5-21-100-101-102-1001", other = "S-1-5-21-100-101-102-1002";
        const string nodePath = "runtime/node.exe";
        string? registered = null;
        bool startup = false;
        int registrations = 0;
        var injectedFailure = new IOException("simulated Release registration failure after switching directories");
        bool failNextRegistration = false;
        var oldTimestamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string versionFile = Path.Combine(live, "app", Package.VersionName);
        var install = new ManagedInstall(root, protect: false, metadata =>
        {
            ++registrations;
            registered = metadata?.Version.Text;
            if (!failNextRegistration) return;
            failNextRegistration = false;
            // The live path must already point at the replacement when registration fails.
            Assert(release.Matches(metadata!) && File.GetLastWriteTimeUtc(versionFile) != oldTimestamp &&
                File.GetLastWriteTimeUtc(Path.Combine(previous, "app", Package.VersionName)) == oldTimestamp,
                "registration failure occurs after the verified Release replacement becomes live");
            registered = null;
            throw injectedFailure;
        }, enabled => startup = enabled);
        string node = Package.FullPath(install.App, nodePath);
        string preference = Path.Combine(live, LogonPreferences.PreferenceFile);

        Task<string?> ApplyRelease(bool repair, Func<bool> ready) => install.ApplyAsync(release, repair, (destination, _) =>
        {
            File.Copy(archive, destination);
            return Task.FromResult(archiveHash);
        }, ready, CancellationToken.None);

        void AssertSettled()
        {
            Assert(!Directory.Exists(previous) && !Directory.Exists(work) && !File.Exists(Path.Combine(root, "transaction")),
                "Release maintenance removes previous, work and transaction");
            Assert(HashFile(config) == originalConfig, "Release maintenance preserves the external user settings");
        }

        void VerifyInstalled()
        {
            var installed = install.Installed();
            Assert(install.IsPresent && installed != null && release.Matches(installed) && registered == expectedVersion,
                "Release installed version and simulated registration");
            string inventory = Path.Combine(install.App, Package.ChecksumsName);
            var checksums = Package.ParseChecksums(Package.ReadText(inventory, 2 * 1024 * 1024));
            Assert(checksums.Count == PayloadCount && HashFile(inventory) == HashFile(Path.Combine(live, Package.ChecksumsName)),
                "Release has exactly 828 payload checksums and a matching managed inventory");
            Package.Verify(install.App, release);
            AssertSettled();
        }

        Assert(await ApplyRelease(repair: false, () => true) == null, "Release install finished without cleanup warnings");
        VerifyInstalled();
        Assert(HashFile(Path.Combine(install.App, Package.SetupName)) == HashFile(typeof(ManagedInstall).Assembly.Location),
            "the regression exercises the setup assembly shipped in the verified Release archive");
        string launcherHash = VerifyReleaseLogonLauncher();
        Assert(!startup && !install.LogonEnabled(user) && !File.Exists(preference), "Release startup is off by default");
        install.SetLogonEnabled(user, true);
        string preferenceHash = HashFile(preference);
        void AssertPreference() =>
            Assert(startup && install.LogonEnabled(user) && !install.LogonEnabled(other) && HashFile(preference) == preferenceHash,
                "Release preserves the per-SID logon preference and simulated startup registration");
        AssertPreference();
        string nodeVersion = RunReleaseNode(install.App, "--version");
        Assert(nodeVersion.StartsWith("v", StringComparison.Ordinal), "installed Release Node responds to --version");
        RunReleaseNode(install.App, "--check runtime/apps/cli-mcp/dist/cli.js");
        Console.WriteLine($"Release {expectedVersion}: verified all {PayloadCount} manifest hashes, x64 binaries, embedded x64 logon launcher ({launcherHash}) and offline Node {nodeVersion}.");

        File.Delete(node);
        Assert(!File.Exists(node), "Release repair fixture is missing Node");
        Reject(() => Package.Verify(install.App, release), "Release file integrity rejects a missing manifest entry");
        Assert(await ApplyRelease(repair: true, () => true) == null, "Release same-version repair finished without cleanup warnings");
        VerifyInstalled();
        AssertPreference();
        Assert(RunReleaseNode(install.App, "--version") == nodeVersion, "repaired Release Node starts");
        Console.WriteLine($"Release repair: missing runtime/node.exe restored and all {PayloadCount} hashes verified again.");

        // Use the same real ZIP for each candidate. A timestamp identifies the old tree without changing payload bytes.
        File.SetLastWriteTimeUtc(versionFile, oldTimestamp);
        int beforeCancel = registrations;
        bool prompted = false;
        try
        {
            await ApplyRelease(repair: true, () =>
            {
                prompted = true;
                Assert(File.Exists(Path.Combine(work, "candidate", "app", Package.AppName)),
                    "Release cancellation reached the prompt with a staged candidate");
                return false;
            });
            throw new Exception("Release switch unexpectedly accepted a cancellation");
        }
        catch (OperationCanceledException) when (prompted) { }
        Assert(registrations == beforeCancel && File.GetLastWriteTimeUtc(versionFile) == oldTimestamp,
            "Release cancellation leaves the old tree and registration in place");
        VerifyInstalled();
        AssertPreference();
        Console.WriteLine("Release cancellation: verified candidate discarded before cutover, old installation still intact.");

        failNextRegistration = true;
        try
        {
            await ApplyRelease(repair: true, () => true);
            throw new Exception("Release switch unexpectedly succeeded after registration failure");
        }
        catch (IOException error) when (ReferenceEquals(error.InnerException, injectedFailure)) { }
        Assert(!failNextRegistration && registrations == beforeCancel + 2 && File.GetLastWriteTimeUtc(versionFile) == oldTimestamp,
            "Release rollback restores the old directory and calls registration for it again");
        VerifyInstalled();
        AssertPreference();
        Assert(RunReleaseNode(install.App, "--version") == nodeVersion, "rolled-back Release Node still starts");
        RunReleaseNode(install.App, "--check runtime/apps/cli-mcp/dist/cli.js");
        Console.WriteLine($"Release rollback: simulated post-cutover failure restored the old installation, all {PayloadCount} hashes, startup preference and offline Node.");

        string extra = Path.Combine(install.App, "user-created.json");
        File.WriteAllText(extra, "{\"keep\":true}", Utf8);
        string extraHash = HashFile(extra);
        Reject(() => install.Uninstall(), "Release refuses to remove a tree containing untracked user data");
        Assert(install.IsPresent && registered == expectedVersion && registrations == beforeCancel + 2 && HashFile(extra) == extraHash,
            "blocked Release uninstall preserves the live tree and registration");
        AssertPreference();
        string migrated = Path.Combine(configDir, Path.GetFileName(extra));
        File.Move(extra, migrated);
        Assert(install.Uninstall() == null, "Release uninstall finished without cleanup warnings");
        Assert(!install.IsPresent && install.Installed() == null && !Directory.Exists(live) && registered == null &&
            !startup && !install.LogonEnabled(user) && !File.Exists(preference) && HashFile(migrated) == extraHash,
            "Release uninstall removes managed files and simulated registration while preserving both user data files");
        AssertSettled();
        Console.WriteLine("Release uninstall: refused to delete untracked in-app data, then removed the installation and preserved both external data files.");
    }

    private static string VerifyReleaseLogonLauncher()
    {
        using var resource = typeof(ManagedInstall).Assembly.GetManifestResourceStream(LogonPreferences.LauncherName)
            ?? throw new InvalidDataException("Release setup is missing its embedded logon launcher.");
        using var reader = new BinaryReader(resource);
        Assert(resource.Length >= 64 && reader.ReadUInt16() == 0x5a4d, "Release logon launcher has an MZ header");
        resource.Position = 0x3c;
        int pe = reader.ReadInt32();
        Assert(pe >= 64 && pe <= resource.Length - 6, "Release logon launcher PE header position");
        resource.Position = pe;
        Assert(reader.ReadUInt32() == 0x4550 && reader.ReadUInt16() == 0x8664, "Release logon launcher is Windows x64");
        resource.Position = 0;
        return Package.Hash(resource);
    }

    private static string RunReleaseNode(string app, string arguments)
    {
        var info = new ProcessStartInfo(Package.FullPath(app, "runtime/node.exe"), arguments)
        {
            WorkingDirectory = app, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        foreach (string name in info.EnvironmentVariables.Keys.Cast<string>().ToArray())
            if (name.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("NEXDESK_", StringComparison.OrdinalIgnoreCase))
                info.EnvironmentVariables.Remove(name);
        using var process = Process.Start(info) ?? throw new IOException("Could not start the packaged Release Node.");
        if (!process.WaitForExit(15000))
        {
            process.Kill();
            process.WaitForExit();
            throw new IOException("The offline Release Node check timed out.");
        }
        Assert(process.ExitCode == 0, $"offline Release Node {arguments} exits successfully ({process.ExitCode})");
        return process.StandardOutput.ReadToEnd().Trim();
    }
}
