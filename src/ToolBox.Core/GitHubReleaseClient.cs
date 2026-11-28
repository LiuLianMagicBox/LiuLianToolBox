using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace LiuLian.ToolBox;

public sealed class ReleaseUpdate
{
    private readonly byte[] digest;

    internal ReleaseUpdate(Version version, string tag, Uri installerUrl, long size, byte[] digest)
    {
        Version = version;
        Tag = tag;
        InstallerUrl = installerUrl;
        Size = size;
        this.digest = digest;
    }

    public Version Version { get; }
    public string Tag { get; }
    internal Uri InstallerUrl { get; }
    internal long Size { get; }
    internal ReadOnlySpan<byte> Digest => digest;
}

public sealed class GitHubReleaseClient : IDisposable
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/LiuLianMagicBox/LiuLianToolBox/releases/latest";
    private const string AssetUrlPrefix = "https://github.com/LiuLianMagicBox/LiuLianToolBox/releases/download/";
    private const string AssetName = "LiuLianToolBox-Setup-x64.exe";
    private const string AssetCdnHost = "release-assets.githubusercontent.com";
    private readonly HttpClient http;
    private readonly string updateDirectory;

    public GitHubReleaseClient() : this(new HttpClientHandler(), Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "LiuLianToolBox", "updates")) { }

    internal GitHubReleaseClient(HttpClientHandler handler, string updateDirectory)
    {
        this.updateDirectory = updateDirectory;
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25),
            MaxResponseContentBufferSize = 1024 * 1024
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LiuLianToolBox/" +
            typeof(GitHubReleaseClient).Assembly.GetName().Version!.ToString(3));
    }

    public async Task<ReleaseUpdate?> CheckForUpdateAsync(Version currentVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        if (currentVersion.Build < 0) throw new ArgumentException("Expected a major, minor and patch version.", nameof(currentVersion));

        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        RequireOk(response);

        try
        {
            using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            return ReadRelease(json.RootElement, currentVersion);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Invalid GitHub release metadata.", e);
        }
    }

    private static ReleaseUpdate? ReadRelease(JsonElement release, Version currentVersion)
    {
        var draft = RequiredValue(release, "draft").ValueKind;
        var prerelease = RequiredValue(release, "prerelease").ValueKind;
        if (draft is not (JsonValueKind.True or JsonValueKind.False) ||
            prerelease is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Invalid GitHub release status.");
        if (draft == JsonValueKind.True || prerelease == JsonValueKind.True) return null;

        var tag = RequiredString(release, "tag_name");
        var version = ReadStableVersion(tag);
        if (version <= currentVersion) return null;

        var assets = RequiredValue(release, "assets");
        if (assets.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid GitHub release assets.");
        JsonElement installer = default;
        foreach (var asset in assets.EnumerateArray())
        {
            if (RequiredString(asset, "name") != AssetName) continue;
            if (installer.ValueKind != JsonValueKind.Undefined)
                throw new InvalidDataException("Duplicate Windows installer in GitHub release.");
            installer = asset;
        }
        if (installer.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("GitHub release is missing the Windows installer.");

        var url = AssetUrlPrefix + tag + '/' + AssetName;
        if (!string.Equals(RequiredString(installer, "browser_download_url"), url, StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected GitHub installer URL.");
        var size = RequiredValue(installer, "size");
        if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var length) || length <= 0)
            throw new InvalidDataException("Invalid GitHub installer size.");
        return new ReleaseUpdate(version, tag, new Uri(url), length, ReadDigest(RequiredString(installer, "digest")));
    }

    private static Version ReadStableVersion(string tag)
    {
        if (tag.Length < 6 || tag[0] != 'v') throw new InvalidDataException("Invalid stable GitHub release tag.");
        var value = tag.AsSpan(1);
        Span<Range> parts = stackalloc Range[4];
        if (value.Split(parts, '.') != 3) throw new InvalidDataException("Invalid stable GitHub release tag.");
        Span<int> numbers = stackalloc int[3];
        for (var i = 0; i < numbers.Length; i++)
        {
            var part = value[parts[i]];
            if (part.IsEmpty || (part.Length > 1 && part[0] == '0'))
                throw new InvalidDataException("Invalid stable GitHub release tag.");
            foreach (var c in part)
                if (!char.IsAsciiDigit(c)) throw new InvalidDataException("Invalid stable GitHub release tag.");
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                throw new InvalidDataException("Invalid stable GitHub release tag.");
        }
        return new Version(numbers[0], numbers[1], numbers[2]);
    }

    private static byte[] ReadDigest(string digest)
    {
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.Ordinal) || digest.Length != prefix.Length + SHA256.HashSizeInBytes * 2)
            throw new InvalidDataException("Invalid GitHub installer SHA-256 digest.");
        try { return Convert.FromHexString(digest.AsSpan(prefix.Length)); }
        catch (FormatException e) { throw new InvalidDataException("Invalid GitHub installer SHA-256 digest.", e); }
    }

    private static JsonElement RequiredValue(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value : throw new InvalidDataException($"Missing GitHub release field: {name}.");

    private static string RequiredString(JsonElement element, string name)
    {
        var value = RequiredValue(element, name);
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidDataException($"Invalid GitHub release field: {name}.");
    }

    public async Task<string> DownloadInstallerAsync(ReleaseUpdate update, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(updateDirectory)) throw new IOException("User-local update storage is unavailable.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = deadline.Token;
        using var response = await OpenInstallerAsync(update.InstallerUrl, ct).ConfigureAwait(false);
        RequireOk(response);
        if (response.Content.Headers.ContentLength is long length && length != update.Size)
            throw new InvalidDataException("Unexpected GitHub installer length.");
        using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        Directory.CreateDirectory(updateDirectory);
        var path = Path.Combine(updateDirectory, $"{Guid.NewGuid():N}-{AssetName}");
        var partial = path + ".partial";
        var ownsPartial = false;
        try
        {
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1, FileOptions.Asynchronous))
            {
                ownsPartial = true;
                await CopyAndVerifyAsync(source, target, update, progress, ct).ConfigureAwait(false);
            }

            progress?.Report(1);
            ct.ThrowIfCancellationRequested();
            File.Move(partial, path);
            ownsPartial = false;
            return path;
        }
        finally
        {
            if (ownsPartial) File.Delete(partial);
        }
    }

    private async Task<HttpResponseMessage> OpenInstallerAsync(Uri installer, CancellationToken ct)
    {
        var response = await http.GetAsync(installer, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Found) return response;
        using (response)
        {
            // GitHub serves browser release downloads from this HTTPS CDN via one redirect.
            var location = response.Headers.Location;
            if (location is not { IsAbsoluteUri: true, IsDefaultPort: true, Scheme: "https", UserInfo: "", Fragment: "" } ||
                !string.Equals(location.IdnHost, AssetCdnHost, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected GitHub installer redirect.");
            return await http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
    }

    private static async Task CopyAndVerifyAsync(Stream source, Stream target, ReleaseUpdate update,
        IProgress<double>? progress, CancellationToken ct)
    {
        const int chunkSize = 64 * 1024;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            long downloaded = 0;
            double nextProgress = 0;
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false)) != 0)
            {
                if (count > update.Size - downloaded) throw new InvalidDataException("Unexpected GitHub installer length.");
                await target.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, count);
                downloaded += count;
                if (progress is not null && downloaded < update.Size)
                {
                    var fraction = (double)downloaded / update.Size;
                    if (fraction >= nextProgress)
                    {
                        progress.Report(fraction);
                        nextProgress = fraction + 0.01;
                    }
                }
            }

            Span<byte> actual = stackalloc byte[SHA256.HashSizeInBytes];
            if (downloaded != update.Size || !hash.TryGetHashAndReset(actual, out _) ||
                !CryptographicOperations.FixedTimeEquals(actual, update.Digest))
                throw new InvalidDataException("GitHub installer failed SHA-256 verification.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void RequireOk(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"Unexpected GitHub response: {(int)response.StatusCode}.", null, response.StatusCode);
    }

    public void Dispose() => http.Dispose();
}
