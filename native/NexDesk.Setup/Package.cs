using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace NexDesk.Setup;

internal sealed class ReleaseVersion : IComparable<ReleaseVersion>
{
    private const string Number = @"(?:0|[1-9][0-9]*)";
    private static readonly Regex Format = new(
        $@"\A({Number})\.({Number})\.({Number})(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant);

    private readonly string[] _core;
    private readonly string[] _preview;
    internal string Text { get; }

    internal ReleaseVersion(string value)
    {
        var match = Format.Match(value.Length <= 100 ? value : "");
        if (!match.Success) throw new InvalidDataException("发行版本号格式无效。");
        Text = value;
        _core = new[] { match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value };
        _preview = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : Array.Empty<string>();
        if (_preview.Any(id => IsNumber(id) && id.Length > 1 && id[0] == '0'))
            throw new InvalidDataException("预发行版本号包含前导零。");
    }

    private static bool IsNumber(string value) => value.All(c => c >= '0' && c <= '9');

    private static int CompareNumber(string left, string right) =>
        left.Length != right.Length ? left.Length.CompareTo(right.Length) : string.CompareOrdinal(left, right);

    public int CompareTo(ReleaseVersion? other)
    {
        if (other == null) return 1;
        for (int i = 0; i < _core.Length; ++i)
        {
            int comparison = CompareNumber(_core[i], other._core[i]);
            if (comparison != 0) return comparison;
        }
        if (_preview.Length == 0 || other._preview.Length == 0)
            return (_preview.Length == 0).CompareTo(other._preview.Length == 0);
        for (int i = 0; i < Math.Min(_preview.Length, other._preview.Length); ++i)
        {
            string left = _preview[i], right = other._preview[i];
            bool leftNumeric = IsNumber(left), rightNumeric = IsNumber(right);
            int comparison = leftNumeric != rightNumeric ? rightNumeric.CompareTo(leftNumeric) :
                leftNumeric ? CompareNumber(left, right) : string.CompareOrdinal(left, right);
            if (comparison != 0) return comparison;
        }
        return _preview.Length.CompareTo(other._preview.Length);
    }
}

internal sealed class PackageMetadata
{
    internal const int UpdaterVersion = 1;
    private readonly string _platform;
    private readonly int _protocol;
    private readonly int _minimumUpdater;
    internal ReleaseVersion Version { get; }

    private PackageMetadata(ReleaseVersion version, string platform, int protocol, int minimumUpdater)
    {
        Version = version;
        _platform = platform;
        _protocol = protocol;
        _minimumUpdater = minimumUpdater;
    }

    internal static PackageMetadata Read(string json)
    {
        var fields = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 8 }
            .Deserialize<Dictionary<string, object>>(json);
        if (fields == null || !fields.TryGetValue("version", out var version) || version is not string number ||
            !fields.TryGetValue("platform", out var platform) || platform is not string target ||
            !fields.TryGetValue("protocol", out var protocol) || protocol is not int schema || schema < 1 ||
            !fields.TryGetValue("minimumUpdater", out var minimum) || minimum is not int updater || updater < 1)
            throw new InvalidDataException("version.json 缺少有效的版本、平台或协议字段。");
        return new PackageMetadata(new ReleaseVersion(number), target, schema, updater);
    }

    internal string? CompatibilityError()
    {
        if (_platform != "win-x64") return "该发行包适用于其他平台。NexDesk 需要 Windows x64 发行包。";
        if (_minimumUpdater > UpdaterVersion || _protocol != 1)
            return "该发行包需要新版安装器，请到 NexDesk 官方 GitHub 发行页下载 NexDesk.Setup.exe。";
        return null;
    }

    internal bool Matches(PackageMetadata other) => Version.Text == other.Version.Text &&
        _platform == other._platform && _protocol == other._protocol && _minimumUpdater == other._minimumUpdater;
}

internal static class Package
{
    internal const string ArchiveName = "NexDesk-Unified-win-x64.zip";
    internal const string VersionName = "version.json";
    internal const string ChecksumsName = "SHA256SUMS.txt";
    internal const string AppName = "NexDesk.exe";
    internal const string SetupName = "NexDesk.Setup.exe";
    internal const long MaximumArchiveSize = 600L * 1024 * 1024;
    private const long MaximumExtractedSize = 2L * 1024 * 1024 * 1024;
    private const int MaximumEntries = 12000;
    private const int MaximumChecksumsSize = 2 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex ReservedName = new(
        @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ChecksumLine = new(@"\A([0-9a-fA-F]{64}) [ *](.+)\z", RegexOptions.CultureInvariant);
    private static readonly string[] RequiredExecutables =
    {
        AppName, SetupName, "runtime/node.exe", "runtime/NexDesk.WinBridge.exe",
        "runtime/NexDesk.Stream.Host.exe", "runtime/NexDesk.Stream.Viewer.exe",
        "easytier/easytier-core.exe", "easytier/easytier-cli.exe", "boot-presence/NexDesk.BootPresence.exe"
    };
    private static readonly string[] RequiredFiles =
    {
        VersionName, "NexDesk.dll", "coreclr.dll", "runtime/coreclr.dll",
        "runtime/apps/agent/dist/index.js", "runtime/apps/cli-mcp/dist/cli.js",
        "runtime/apps/cli-mcp/dist/mcp.js", "runtime/apps/signaling-server/dist/index.js",
        "runtime/apps/desktop-ui/dist/index.html",
        "runtime/NexDesk.Stream.Host.deps.json", "runtime/NexDesk.Stream.Host.runtimeconfig.json",
        "runtime/NexDesk.Stream.Viewer.deps.json", "runtime/NexDesk.Stream.Viewer.runtimeconfig.json",
        "easytier/wintun.dll", "easytier/WinDivert64.sys", "easytier/Packet.dll", "WebView2Loader.dll"
    };

    internal static string RelativePath(string name)
    {
        if (name.Length == 0 || name.Length > 220 || name.Contains("~") || name.IndexOf('\\') >= 0)
            throw new InvalidDataException("发行包包含不安全的文件路径。");
        var invalid = Path.GetInvalidFileNameChars();
        foreach (string part in name.Split('/'))
        {
            if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) ||
                part.EndsWith(" ", StringComparison.Ordinal) || part.IndexOfAny(invalid) >= 0 ||
                ReservedName.IsMatch(part.Split('.')[0].TrimEnd(' ')))
                throw new InvalidDataException("发行包包含不安全的文件路径。");
        }
        return name;
    }

    internal static string FullPath(string root, string name) => Path.Combine(root, RelativePath(name).Replace('/', '\\'));

    internal static string ReadText(string path, int limit)
    {
        using var stream = SecurePaths.OpenFile(path);
        if (stream.Length > limit) throw new InvalidDataException("发行文件超过大小上限。");
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    internal static Dictionary<string, string> ParseChecksums(string content)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var lines = new StringReader(content);
        for (string? line = lines.ReadLine(); line != null; line = lines.ReadLine())
        {
            if (line.Length == 0) continue;
            var match = ChecksumLine.Match(line);
            if (!match.Success) throw new InvalidDataException("SHA256SUMS.txt 格式无效。");
            string name = RelativePath(match.Groups[2].Value);
            if (files.Count == MaximumEntries || files.ContainsKey(name))
                throw new InvalidDataException("SHA256SUMS.txt 包含重复或过多的路径。");
            files.Add(name, match.Groups[1].Value);
        }
        return files;
    }

    internal static string Hash(Stream file)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
    }

    internal static void Extract(string archivePath, string expectedDigest, string stage, PackageMetadata expected)
    {
        using var file = SecurePaths.OpenFile(archivePath);
        if (file.Length > MaximumArchiveSize || !Hash(file).Equals(expectedDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("发行 ZIP 的 SHA-256 校验失败。");
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        if (archive.Entries.Count > MaximumEntries) throw new InvalidDataException("发行包文件数超过上限。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            bool directory = entry.FullName.EndsWith("/", StringComparison.Ordinal);
            string relative = RelativePath(directory ? entry.FullName.Substring(0, entry.FullName.Length - 1) : entry.FullName);
            int kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (kind != 0 && kind != (directory ? 0x4000 : 0x8000)) ||
                !seen.Add(relative) || entry.Length > MaximumExtractedSize - total)
                throw new InvalidDataException("发行包包含链接、重复路径或超出解压大小上限。");
            string destination = FullPath(stage, relative);
            if (directory)
            {
                if (entry.Length != 0) throw new InvalidDataException("发行包目录包含文件内容。");
                Directory.CreateDirectory(destination);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long written = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                written += read;
                if (written > entry.Length) throw new InvalidDataException("解压数据超出声明的文件大小。");
                output.Write(buffer, 0, read);
            }
            if (written != entry.Length) throw new InvalidDataException("发行包文件大小校验失败。");
            total += written;
        }
        Verify(stage, expected);
    }

    internal static void Verify(string directory, PackageMetadata expected)
    {
        var checksums = ParseChecksums(ReadText(Path.Combine(directory, ChecksumsName), MaximumChecksumsSize));
        foreach (string path in SecurePaths.Files(directory))
        {
            string relative = path.Substring(directory.Length + 1).Replace('\\', '/');
            if (relative.Equals(ChecksumsName, StringComparison.Ordinal)) continue;
            using var input = SecurePaths.OpenFile(path);
            if (!checksums.TryGetValue(relative, out var hash) || !Hash(input).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"发行包文件校验失败：{relative}。");
            checksums.Remove(relative);
        }
        if (checksums.Count != 0) throw new InvalidDataException("发行包缺少校验清单中的文件。");
        var actual = PackageMetadata.Read(ReadText(Path.Combine(directory, VersionName), 16384));
        if (!actual.Matches(expected)) throw new InvalidDataException("包内版本信息与 GitHub 发行版本不一致。");
        foreach (string relative in RequiredFiles)
        {
            if (!File.Exists(FullPath(directory, relative)))
                throw new InvalidDataException($"发行包缺少 {relative}。安装版须附带 .NET 和 Node.js。");
        }
        foreach (string relative in RequiredExecutables)
        {
            using var input = SecurePaths.OpenFile(FullPath(directory, relative));
            using var reader = new BinaryReader(input);
            if (input.Length < 64 || reader.ReadUInt16() != 0x5a4d)
                throw new InvalidDataException($"发行包运行文件无效：{relative}。");
            input.Position = 0x3c;
            int pe = reader.ReadInt32();
            if (pe < 64 || pe > input.Length - 6)
                throw new InvalidDataException($"发行包运行文件无效：{relative}。");
            input.Position = pe;
            if (reader.ReadUInt32() != 0x4550 || reader.ReadUInt16() != 0x8664)
                throw new InvalidDataException($"发行包运行文件不是 Windows x64：{relative}。");
        }
    }
}
