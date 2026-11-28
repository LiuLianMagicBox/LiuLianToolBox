using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using LiuLian.ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class GitHubReleaseClientTests : IDisposable
{
    private const string Latest = "https://api.github.com/repos/LiuLianMagicBox/LiuLianToolBox/releases/latest";
    private const string AssetName = "LiuLianToolBox-Setup-x64.exe";
    private const string Asset = "https://github.com/LiuLianMagicBox/LiuLianToolBox/releases/download/v1.2.4/" + AssetName;
    private const string Cdn = "https://release-assets.githubusercontent.com/asset?signed=token";
    private static readonly Version Current = new(1, 2, 3, 0);
    private static readonly byte[] Installer = [0x4D, 0x5A, 0x01, 0x02];
    private static readonly string Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant();
    private readonly string directory = Directory.CreateTempSubdirectory("toolbox-updates-").FullName;

    public void Dispose() => Directory.Delete(directory, true);

    [Theory]
    [InlineData("v1.2.2", false, false)]
    [InlineData("v1.2.3", false, false)]
    [InlineData("v1.2.4", true, false)]
    [InlineData("v1.2.4-rc.1", false, true)]
    public async Task IgnoresOlderCurrentDraftAndPrereleaseVersions(string tag, bool draft, bool prerelease)
    {
        using var client = new GitHubReleaseClient(new Handler(_ => Release(tag, draft, prerelease)), directory);
        Assert.Null(await client.CheckForUpdateAsync(Current));
    }

    [Fact]
    public async Task NoPublishedReleaseIsNotAnError()
    {
        using var client = new GitHubReleaseClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), directory);
        Assert.Null(await client.CheckForUpdateAsync(Current));
    }

    [Theory]
    [InlineData("1.2.4")]
    [InlineData("V1.2.4")]
    [InlineData("v1.2")]
    [InlineData("v1.2.4.0")]
    [InlineData("v1.2.4-rc.1")]
    [InlineData("v1.2.4+build")]
    [InlineData("v1.02.4")]
    [InlineData("v1.2.+4")]
    [InlineData("v1.2.٤")]
    [InlineData("v1.2.2147483648")]
    [InlineData("v1.2.4\n")]
    public async Task RejectsNonCanonicalStableTags(string tag)
    {
        using var client = new GitHubReleaseClient(new Handler(_ => Release(tag)), directory);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckForUpdateAsync(Current));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256:abcd")]
    [InlineData("sha256:gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    [InlineData("sha512:0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task RejectsMalformedDigests(string? digest)
    {
        using var client = new GitHubReleaseClient(new Handler(_ => Release(assets: [InstallerAsset(digest)])), directory);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckForUpdateAsync(Current));
    }

    [Theory]
    [InlineData("https://github.com/another/LiuLianToolBox/releases/download/v1.2.4/" + AssetName)]
    [InlineData("https://github.com/LiuLianMagicBox/LiuLianToolBox/releases/download/v1.2.3/" + AssetName)]
    [InlineData(Asset + "?unexpected=1")]
    [InlineData(Asset + "/anything")]
    [InlineData("https://example.com/" + AssetName)]
    public async Task RejectsInstallerUrlsThatAreNotExactlyTheOfficialTagAsset(string url)
    {
        using var client = new GitHubReleaseClient(new Handler(_ => Release(assets: [InstallerAsset(Digest, url)])), directory);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckForUpdateAsync(Current));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task RequiresExactlyOneFixedNameInstaller(int installerCount)
    {
        var assets = new List<object> { new { name = "LiuLianToolBox-Setup-arm64.exe" } };
        for (var i = 0; i < installerCount; i++) assets.Add(InstallerAsset(Digest));
        using var client = new GitHubReleaseClient(new Handler(_ => Release(assets: assets.ToArray())), directory);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckForUpdateAsync(Current));
    }

    [Fact]
    public async Task ReleaseMetadataCannotRedirect()
    {
        var handler = new Handler(_ => Redirect(Cdn));
        using var client = new GitHubReleaseClient(handler, directory);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CheckForUpdateAsync(Current));
        Assert.Equal(Latest, Assert.Single(handler.Requests));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadsOnlyOfficialInstallerAndReturnsVerifiedFile(bool redirect)
    {
        var handler = new Handler(uri => uri switch
        {
            Latest => Release(assets: [new { name = "sources.zip" }, InstallerAsset(Digest)]),
            Asset => redirect ? Redirect(Cdn) : Binary(new ByteArrayContent(Installer)),
            Cdn => Binary(new ByteArrayContent(Installer)),
            _ => throw new InvalidOperationException(uri)
        });
        using var client = new GitHubReleaseClient(handler, directory);

        var update = Assert.IsType<ReleaseUpdate>(await client.CheckForUpdateAsync(Current));
        Assert.Equal(new Version(1, 2, 4), update.Version);
        Assert.Equal("v1.2.4", update.Tag);
        Assert.Empty(Directory.GetFiles(directory));
        var progress = new ProgressRecorder();
        var path = await client.DownloadInstallerAsync(update, progress);

        Assert.Equal(directory, Path.GetDirectoryName(path));
        Assert.EndsWith(AssetName, path);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(directory)));
        Assert.Equal(Installer, File.ReadAllBytes(path));
        Assert.Equal(1d, progress.Values[^1]);
        Assert.Equal(redirect ? new[] { Latest, Asset, Cdn } : new[] { Latest, Asset }, handler.Requests);
    }

    [Theory]
    [InlineData("https://example.com/asset")]
    [InlineData("http://release-assets.githubusercontent.com/asset")]
    [InlineData("https://release-assets.githubusercontent.com.example.com/asset")]
    [InlineData("https://release-assets.githubusercontent.com:8443/asset")]
    [InlineData("https://user@release-assets.githubusercontent.com/asset")]
    [InlineData("/asset")]
    public async Task RejectsRedirectsOutsideTheOfficialCdnOrigin(string url)
    {
        var handler = new Handler(uri => uri == Latest ? Release() : Redirect(url));
        using var client = new GitHubReleaseClient(handler, directory);
        var update = Assert.IsType<ReleaseUpdate>(await client.CheckForUpdateAsync(Current));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadInstallerAsync(update));
        Assert.Equal(new[] { Latest, Asset }, handler.Requests);
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task RejectsSecondRedirectEvenWithinTheOfficialCdnOrigin()
    {
        var handler = new Handler(uri => uri switch
        {
            Latest => Release(),
            Asset => Redirect(Cdn),
            Cdn => Redirect("https://release-assets.githubusercontent.com/other-asset"),
            _ => throw new InvalidOperationException(uri)
        });
        using var client = new GitHubReleaseClient(handler, directory);
        var update = Assert.IsType<ReleaseUpdate>(await client.CheckForUpdateAsync(Current));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.DownloadInstallerAsync(update));
        Assert.Equal(new[] { Latest, Asset, Cdn }, handler.Requests);
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData(3)] // Truncated body
    [InlineData(4)] // Incorrect digest, correct size
    [InlineData(5)] // Oversized body
    public async Task BadDownloadsNeverLeaveAnInstallerOrPartialFile(int receivedLength)
    {
        using var client = new GitHubReleaseClient(new Handler(uri => uri == Latest
            ? Release() : Binary(new ByteArrayContent(new byte[receivedLength]), Installer.Length)), directory);
        var update = Assert.IsType<ReleaseUpdate>(await client.CheckForUpdateAsync(Current));
        var progress = new ProgressRecorder();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadInstallerAsync(update, progress));
        Assert.DoesNotContain(1d, progress.Values);
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task CanceledTransfersRemovePartiallyWrittenFiles()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new GitHubReleaseClient(new Handler(uri => uri == Latest
            ? Release() : Binary(new StreamContent(new CancelingStream(directory, cancellation)))), directory);
        var update = Assert.IsType<ReleaseUpdate>(await client.CheckForUpdateAsync(Current));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadInstallerAsync(update,
            cancellationToken: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Empty(Directory.GetFiles(directory));
    }

    private static HttpResponseMessage Release(string tag = "v1.2.4", bool draft = false, bool prerelease = false,
        object[]? assets = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            tag_name = tag,
            draft,
            prerelease,
            assets = assets ?? [InstallerAsset(Digest)]
        }))
    };

    private static object InstallerAsset(string? digest, string url = Asset) => new
    {
        name = AssetName,
        browser_download_url = url,
        size = Installer.Length,
        digest
    };

    private static HttpResponseMessage Redirect(string url)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(url, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Binary(HttpContent content, int? length = null)
    {
        if (length.HasValue) content.Headers.ContentLength = length.Value;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Handler(Func<string, HttpResponseMessage> respond) : HttpClientHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.False(AllowAutoRedirect);
            Assert.False(UseCookies);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("LiuLianToolBox", Assert.Single(request.Headers.UserAgent).Product!.Name);
            var uri = request.RequestUri!.AbsoluteUri;
            Requests.Add(uri);
            return Task.FromResult(respond(uri));
        }
    }

    private sealed class ProgressRecorder : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    private sealed class CancelingStream(string directory, CancellationTokenSource cancellation)
        : MemoryStream(Installer)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return base.ReadAsync(buffer[..2], cancellationToken);
            Assert.EndsWith(".partial", Assert.Single(Directory.GetFiles(directory)));
            cancellation.Cancel();
            return ValueTask.FromCanceled<int>(cancellationToken);
        }
    }
}
