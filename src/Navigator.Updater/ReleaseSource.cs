using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Navigator.Core.Versioning;

namespace Navigator.Updater;

/// <summary>A release that passed every authenticity and compatibility check.</summary>
public sealed record AvailableRelease(SemVersion Version, UpdateManifest Manifest, Uri ReleasePage, string? ReleaseNotes, IReadOnlyDictionary<string, Uri> AssetUrls, bool SignatureVerified);

public interface IReleaseSource
{
    /// <summary>The newest release newer than <paramref name="current"/> on the channel, or null.</summary>
    Task<AvailableRelease?> FindNewerReleaseAsync(SemVersion current, bool includePrereleases, CancellationToken cancellationToken);
}

/// <summary>
/// Reads GitHub Releases (HTTPS only). A release is considered only if it is published (not a draft),
/// carries update-manifest.json, the manifest version equals the tag, and — when a public key is compiled in —
/// update-manifest.json.sig verifies. Without a key, releases are accepted on checksum basis and the UI says so.
/// </summary>
public sealed class GitHubReleaseSource(HttpClient http, string repository, string? publicKey) : IReleaseSource
{
    public const string RateLimitedMessage = "GitHub's request limit was reached, please try again later.";

    private const int MaxManifestBytes = 256 * 1024;
    private const int MaxFeedBytes = 2 * 1024 * 1024;
    private const string ReleaseTagPathMarker = "/releases/tag/";

    public async Task<AvailableRelease?> FindNewerReleaseAsync(SemVersion current, bool includePrereleases, CancellationToken cancellationToken)
    {
        // The API allows 60 anonymous requests an hour. github.com's own pages don't count against it, so they answer
        // the usual "nothing new"; only when GitHub has a newer tag is the release list read from the API.
        var hasNewer = includePrereleases
            ? await FeedHasNewerTagAsync(current, cancellationToken).ConfigureAwait(false)
            : await LatestIsNewerAsync(current, cancellationToken).ConfigureAwait(false);
        if (!hasNewer)
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases?per_page=20");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        ThrowIfRateLimited(response);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var releases = await JsonSerializer.DeserializeAsync(stream, UpdaterJsonContext.Default.ListGitHubRelease, cancellationToken).ConfigureAwait(false) ?? [];

        var candidates = releases
            .Where(r => !r.Draft && (includePrereleases || !r.Prerelease))
            .Select(r => (Release: r, Version: SemVersion.TryParse(r.TagName, out var v) ? v : null))
            .Where(x => x.Version is not null && x.Version > current && (includePrereleases || !x.Version.IsPrerelease))
            .OrderByDescending(x => x.Version);

        foreach (var (release, version) in candidates)
        {
            var available = await TryValidateAsync(release, version!, cancellationToken).ConfigureAwait(false);
            if (available is not null)
                return available;
        }

        return null;
    }

    /// <summary>Stable channel: github.com/&lt;repo&gt;/releases/latest redirects to the tag of the newest stable release.</summary>
    private async Task<bool> LatestIsNewerAsync(SemVersion current, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, $"https://github.com/{repository}/releases/latest");
        // For JSON github.com answers this URL itself instead of redirecting.
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        ThrowIfRateLimited(response);

        string? tag;
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            tag = ParseReleaseTag(response.Headers.Location);
        }
        else
        {
            response.EnsureSuccessStatusCode();
            // HttpClient followed the redirect: the final URL is the tag page (or /releases when nothing is published)
            tag = ParseReleaseTag(response.RequestMessage?.RequestUri);
        }

        if (tag is null)
            return false;

        // A tag that isn't a version is left to the API check, which decides as before
        return !SemVersion.TryParse(tag, out var latest) || latest > current;
    }

    /// <summary>
    /// Pre-release channel: /releases/latest skips pre-releases, so the newest tags come from the releases Atom feed
    /// (published releases only, newest first).
    /// </summary>
    private async Task<bool> FeedHasNewerTagAsync(SemVersion current, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://github.com/{repository}/releases.atom");
        request.Headers.Accept.ParseAdd("application/atom+xml");

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        ThrowIfRateLimited(response);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxFeedBytes)
            return true;

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var feed = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
            return ParseFeedTags(feed).Any(tag => !SemVersion.TryParse(tag, out var version) || version > current);
        }
        catch (XmlException)
        {
            return true; // unreadable feed: let the API decide, as before
        }
    }

    /// <summary>Tags of the releases in a GitHub releases Atom feed, from each entry's link to its tag page.</summary>
    internal static IEnumerable<string> ParseFeedTags(XDocument feed)
    {
        XNamespace atom = "http://www.w3.org/2005/Atom";
        foreach (var link in feed.Descendants(atom + "entry").Elements(atom + "link"))
        {
            if (Uri.TryCreate((string?)link.Attribute("href"), UriKind.Absolute, out var href) && ParseReleaseTag(href) is { } tag)
                yield return tag;
        }
    }

    /// <summary>"https://github.com/o/r/releases/tag/v1.2.3" → "v1.2.3"; anything else (e.g. ".../releases") → null.</summary>
    internal static string? ParseReleaseTag(Uri? location)
    {
        if (location is null)
            return null;

        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;
        var index = path.LastIndexOf(ReleaseTagPathMarker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return null;

        var tag = Uri.UnescapeDataString(path[(index + ReleaseTagPathMarker.Length)..].TrimEnd('/'));
        return tag.Length == 0 || tag.Contains('/') ? null : tag;
    }

    private static void ThrowIfRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new HttpRequestException(RateLimitedMessage, null, response.StatusCode);
    }

    private async Task<AvailableRelease?> TryValidateAsync(GitHubRelease release, SemVersion version, CancellationToken cancellationToken)
    {
        var urls = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var asset in release.Assets)
        {
            if (Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                urls[asset.Name] = uri;
        }

        if (!urls.TryGetValue(UpdateManifest.FileName, out var manifestUrl))
            return null;

        var manifestBytes = await DownloadSmallAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
        var verified = false;
        if (publicKey is not null)
        {
            if (!urls.TryGetValue(UpdateManifest.SignatureFileName, out var signatureUrl))
                return null; // a signed build never accepts an unsigned release
            var signature = Encoding.ASCII.GetString(await DownloadSmallAsync(signatureUrl, cancellationToken).ConfigureAwait(false));
            if (!ManifestSignature.Verify(manifestBytes, signature, publicKey))
                return null;
            verified = true;
        }

        UpdateManifest manifest;
        try
        {
            manifest = UpdateManifest.Parse(manifestBytes);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return null;
        }

        if (!SemVersion.TryParse(manifest.Version, out var manifestVersion) || manifestVersion != version)
            return null;

        var page = Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var html) ? html : new Uri($"https://github.com/{repository}/releases");
        return new AvailableRelease(version, manifest, page, manifest.ReleaseNotes ?? release.Body, urls, verified);
    }

    private async Task<byte[]> DownloadSmallAsync(Uri url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxManifestBytes)
            throw new InvalidDataException("Update metadata is unexpectedly large.");
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return bytes.Length > MaxManifestBytes ? throw new InvalidDataException("Update metadata is unexpectedly large.") : bytes;
    }
}
