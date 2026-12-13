using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace NexDesk.Setup;

internal sealed class GitHubReleases : IDisposable
{
    private const string Repository = "213846132-byte/nexdesk";
    private const string DownloadRoot = "https://github.com/" + Repository + "/releases/download/";
    private static readonly Uri Latest = new("https://api.github.com/repos/" + Repository + "/releases/latest");
    internal const string ReleasesPage = "https://github.com/" + Repository + "/releases";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly HttpClient _client;

    internal GitHubReleases(HttpMessageHandler? handler = null)
    {
        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            DefaultProxyCredentials = null
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("NexDesk-Setup/1");
    }

    internal async Task<PackageMetadata> ReadReleaseAsync(ReleaseVersion? version, CancellationToken token)
    {
        var selected = version ?? await ReadLatestVersionAsync(token);
        var metadata = PackageMetadata.Read(await ReadTextAsync(Asset(selected, Package.VersionName), 16384, token));
        if (selected.Text != metadata.Version.Text)
            throw new InvalidDataException("发行标签与 version.json 版本号不一致。");
        return metadata;
    }

    private async Task<ReleaseVersion> ReadLatestVersionAsync(CancellationToken token)
    {
        using var body = new MemoryStream();
        await DownloadToAsync(Latest, body, 2 * 1024 * 1024, token, allowAssetRedirect: false);
        var fields = new JavaScriptSerializer { RecursionLimit = 32 }
            .Deserialize<Dictionary<string, object>>(Utf8.GetString(body.ToArray()));
        if (fields == null || !fields.TryGetValue("tag_name", out var name) || name is not string tag ||
            !tag.StartsWith("v", StringComparison.Ordinal) ||
            !fields.TryGetValue("draft", out var draft) || draft is not false ||
            !fields.TryGetValue("prerelease", out var preview) || preview is not false)
            throw new InvalidDataException("GitHub 返回的稳定发行标签无效。");
        return new ReleaseVersion(tag.Substring(1));
    }

    internal async Task<string> DownloadAsync(PackageMetadata release, string destination, CancellationToken token)
    {
        var hashes = Package.ParseChecksums(
            await ReadTextAsync(Asset(release.Version, Package.ChecksumsName), 131072, token));
        if (!hashes.TryGetValue(Package.ArchiveName, out var digest))
            throw new InvalidDataException("官方校验清单缺少统一 ZIP 的 SHA-256。");
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                   bufferSize: 81920, useAsync: true))
            await DownloadToAsync(Asset(release.Version, Package.ArchiveName), output, Package.MaximumArchiveSize, token);
        return digest;
    }

    private static Uri Asset(ReleaseVersion version, string name) =>
        new(DownloadRoot + "v" + Uri.EscapeDataString(version.Text) + "/" + name);

    private static bool IsHttpsHost(Uri uri, string host) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase);

    private static bool IsAssetCdn(Uri uri) =>
        IsHttpsHost(uri, "release-assets.githubusercontent.com") || IsHttpsHost(uri, "objects.githubusercontent.com");

    private static bool IsRedirect(HttpResponseMessage response) =>
        (int)response.StatusCode is 301 or 302 or 303 or 307 or 308;

    private async Task<string> ReadTextAsync(Uri url, int limit, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await DownloadToAsync(url, buffer, limit, token);
        return Utf8.GetString(buffer.ToArray()).TrimStart('\ufeff');
    }

    private async Task DownloadToAsync(Uri url, Stream output, long limit, CancellationToken token, bool allowAssetRedirect = true)
    {
        for (int redirects = 0; redirects <= 3; redirects++)
        {
            using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (IsRedirect(response))
            {
                if (!allowAssetRedirect || response.Headers.Location == null || !IsAssetCdn(new Uri(url, response.Headers.Location)))
                    throw new IOException("已拒绝 GitHub 发行附件的非官方重定向。");
                url = new Uri(url, response.Headers.Location);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new IOException("官方发行附件尚未发布或已下架。");
            response.EnsureSuccessStatusCode();
            long? declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength > limit) throw new IOException("GitHub 发行附件超过大小上限。");
            using var input = await response.Content.ReadAsStreamAsync();
            var bytes = new byte[81920];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(bytes, 0, bytes.Length, token)) != 0)
            {
                total += count;
                if (total > limit) throw new IOException("GitHub 发行附件超过大小上限。");
                await output.WriteAsync(bytes, 0, count, token);
            }
            if (total == 0 || declaredLength.HasValue && total != declaredLength.Value)
                throw new IOException("GitHub 发行附件下载不完整。");
            return;
        }
        throw new IOException("GitHub 发行附件重定向次数过多。");
    }

    public void Dispose() => _client.Dispose();
}
