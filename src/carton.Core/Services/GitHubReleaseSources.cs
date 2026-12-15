using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace carton.Core.Services;

public static class GitHubMirrorHelper
{
    public const string GhProxyComPrefix = "https://gh-proxy.com/";
    public const string GhProxyOrgPrefix = "https://gh-proxy.org/";

    public static bool IsMirrorUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        return trimmed.StartsWith(GhProxyComPrefix, StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith(GhProxyOrgPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> BuildCandidateUrls(string originalUrl, bool preferDirectGitHub = false)
    {
        if (string.IsNullOrWhiteSpace(originalUrl))
        {
            return [];
        }

        var trimmed = originalUrl.Trim();
        var canonicalUrl = StripMirrorPrefix(trimmed);
        if (!canonicalUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            return [trimmed];
        }

        return preferDirectGitHub
            ? [
                canonicalUrl,
                $"{GhProxyComPrefix}{canonicalUrl}",
                $"{GhProxyOrgPrefix}{canonicalUrl}"
            ]
            : [
                $"{GhProxyComPrefix}{canonicalUrl}",
                $"{GhProxyOrgPrefix}{canonicalUrl}",
                canonicalUrl
            ];
    }

    private static string StripMirrorPrefix(string url)
    {
        if (url.StartsWith(GhProxyComPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return url[GhProxyComPrefix.Length..];
        }

        if (url.StartsWith(GhProxyOrgPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return url[GhProxyOrgPrefix.Length..];
        }

        return url;
    }
}

public sealed record GitHubReleaseLookupResult(
    string Tag,
    string Version,
    bool IsPrerelease,
    string Name,
    string Body,
    IReadOnlyList<GitHubReleaseAssetLookupResult> Assets,
    DateTimeOffset PublishedAt);

public sealed record GitHubReleaseAssetLookupResult(
    string Name,
    string DownloadUrl,
    long Size);

public sealed class GitHubAtomReleaseSource
{
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(8);
    private readonly HttpClient _httpClient;
    private readonly string _atomFeedUrl;
    private readonly TimeSpan _requestTimeout;

    public GitHubAtomReleaseSource(
        HttpClient httpClient,
        string atomFeedUrl,
        TimeSpan? requestTimeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _atomFeedUrl = atomFeedUrl ?? throw new ArgumentNullException(nameof(atomFeedUrl));
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
    }

    public async Task<GitHubReleaseLookupResult?> GetLatestReleaseAsync(
        bool wantPrerelease,
        Func<GitHubReleaseLookupResult, CancellationToken, Task<bool>>? isReleaseAvailableAsync = null,
        bool preferDirectGitHub = false,
        int maxPages = 4,
        CancellationToken cancellationToken = default)
    {
        maxPages = Math.Max(1, maxPages);
        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? afterTag = null;

        for (var page = 0; page < maxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pageUrl = page == 0
                ? _atomFeedUrl
                : BuildPagedAtomUrl(_atomFeedUrl, afterTag!);

            var document = await FetchAtomDocumentAsync(pageUrl, preferDirectGitHub, cancellationToken)
                .ConfigureAwait(false);
            if (document == null)
            {
                break;
            }

            var addedAnyTag = false;
            foreach (var release in ParseReleaseAtomFeed(document, _atomFeedUrl))
            {
                if (!seenTags.Add(release.Tag))
                {
                    continue;
                }

                addedAnyTag = true;
                afterTag = release.Tag;

                if (wantPrerelease != release.IsPrerelease)
                {
                    continue;
                }

                if (isReleaseAvailableAsync == null ||
                    await isReleaseAvailableAsync(release, cancellationToken).ConfigureAwait(false))
                {
                    return release;
                }
            }

            if (!addedAnyTag || string.IsNullOrWhiteSpace(afterTag))
            {
                break;
            }
        }

        return null;
    }

    private async Task<XDocument?> FetchAtomDocumentAsync(
        string pageUrl,
        bool preferDirectGitHub,
        CancellationToken cancellationToken)
    {
        foreach (var candidateUrl in GitHubMirrorHelper.BuildCandidateUrls(pageUrl, preferDirectGitHub))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_requestTimeout);

                using var request = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/atom+xml"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));

                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var atom = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var document = XDocument.Parse(atom);
                if (!string.Equals(document.Root?.Name.LocalName, "feed", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return document;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return null;
    }

    private static string BuildPagedAtomUrl(string atomFeedUrl, string afterTag)
    {
        var separator = atomFeedUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{atomFeedUrl}{separator}after={Uri.EscapeDataString(afterTag)}";
    }

    private static IEnumerable<GitHubReleaseLookupResult> ParseReleaseAtomFeed(
        XDocument document,
        string atomFeedUrl)
    {
        XNamespace atomNamespace = "http://www.w3.org/2005/Atom";
        var atomFeedUri = Uri.TryCreate(atomFeedUrl, UriKind.Absolute, out var parsedAtomFeedUri)
            ? parsedAtomFeedUri
            : null;

        foreach (var entry in document.Descendants(atomNamespace + "entry"))
        {
            var title = entry.Element(atomNamespace + "title")?.Value?.Trim() ?? string.Empty;
            var tag = TryExtractReleaseTag(entry.Element(atomNamespace + "id")?.Value);
            foreach (var link in entry.Elements(atomNamespace + "link"))
            {
                tag ??= TryExtractReleaseTag(link.Attribute("href")?.Value);
            }

            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            var htmlContent = entry.Element(atomNamespace + "content")?.Value;
            var body = NormalizeReleaseBody(
                htmlContent,
                entry.Element(atomNamespace + "summary")?.Value);
            var assets = ExtractReleaseAssets(htmlContent, tag, atomFeedUri);
            var isPrerelease = GitHubReleaseLookup.IsLikelyPrereleaseTag(tag) ||
                               GitHubReleaseLookup.IsLikelyPrereleaseTag(title);
            var publishedAt = ParseAtomDateTime(
                entry.Element(atomNamespace + "published")?.Value,
                entry.Element(atomNamespace + "updated")?.Value);

            yield return new GitHubReleaseLookupResult(
                tag,
                GitHubReleaseLookup.NormalizeVersion(tag),
                isPrerelease,
                string.IsNullOrWhiteSpace(title) ? tag : title,
                body,
                assets,
                publishedAt);
        }
    }

    private static IReadOnlyList<GitHubReleaseAssetLookupResult> ExtractReleaseAssets(
        string? htmlContent,
        string tag,
        Uri? atomFeedUri)
    {
        if (string.IsNullOrWhiteSpace(htmlContent) || atomFeedUri == null)
        {
            return [];
        }

        const string atomSuffix = "/releases.atom";
        var atomPath = atomFeedUri.AbsolutePath.TrimEnd('/');
        if (!atomPath.EndsWith(atomSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var repositoryPath = atomPath[..^atomSuffix.Length];
        var downloadPathPrefix = $"{repositoryPath}/releases/download/";
        var assets = new List<GitHubReleaseAssetLookupResult>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matches = Regex.Matches(
            htmlContent,
            @"href\s*=\s*(?:""(?<double>[^""]+)""|'(?<single>[^']+)')",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        foreach (Match match in matches)
        {
            var rawUrl = match.Groups["double"].Success
                ? match.Groups["double"].Value
                : match.Groups["single"].Value;
            var decodedUrl = WebUtility.HtmlDecode(rawUrl).Trim();
            if (!Uri.TryCreate(atomFeedUri, decodedUrl, out var downloadUri) ||
                (downloadUri.Scheme != Uri.UriSchemeHttp && downloadUri.Scheme != Uri.UriSchemeHttps) ||
                !string.Equals(downloadUri.Host, atomFeedUri.Host, StringComparison.OrdinalIgnoreCase) ||
                !downloadUri.AbsolutePath.StartsWith(downloadPathPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relativeDownloadPath = downloadUri.AbsolutePath[downloadPathPrefix.Length..];
            var separatorIndex = relativeDownloadPath.IndexOf('/');
            if (separatorIndex <= 0 || separatorIndex == relativeDownloadPath.Length - 1)
            {
                continue;
            }

            var linkedTag = Uri.UnescapeDataString(relativeDownloadPath[..separatorIndex]);
            var encodedAssetName = relativeDownloadPath[(separatorIndex + 1)..];
            if (!string.Equals(linkedTag, tag, StringComparison.OrdinalIgnoreCase) ||
                encodedAssetName.Contains('/'))
            {
                continue;
            }

            var assetName = Uri.UnescapeDataString(encodedAssetName);
            var absoluteUrl = downloadUri.AbsoluteUri;
            if (string.IsNullOrWhiteSpace(assetName) || !seenUrls.Add(absoluteUrl))
            {
                continue;
            }

            assets.Add(new GitHubReleaseAssetLookupResult(assetName, absoluteUrl, 0));
        }

        return assets;
    }

    private static string? TryExtractReleaseTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = Regex.Match(
            value,
            @"/releases/tag/(?<tag>[^""#?&/]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success
            ? Uri.UnescapeDataString(match.Groups["tag"].Value)
            : null;
    }

    private static string NormalizeReleaseBody(string? htmlContent, string? summary)
    {
        var content = string.IsNullOrWhiteSpace(htmlContent) ? summary : htmlContent;
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var normalized = Regex.Replace(content, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        normalized = Regex.Replace(normalized, @"</p\s*>", "\n\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        normalized = Regex.Replace(normalized, @"<[^>]+>", string.Empty, RegexOptions.CultureInvariant);
        return WebUtility.HtmlDecode(normalized).Trim();
    }

    private static DateTimeOffset ParseAtomDateTime(params string?[] values)
    {
        foreach (var value in values)
        {
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            {
                return dto;
            }
        }

        return DateTimeOffset.MinValue;
    }
}

public static class GitHubReleaseLookup
{
    public static string NormalizeVersion(string tag)
    {
        var normalized = tag.Trim();
        if (normalized.StartsWith("refs/tags/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["refs/tags/".Length..];
        }

        if (normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[1..];
        }

        return normalized;
    }

    public static bool IsLikelyPrereleaseTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return Regex.IsMatch(
            value,
            @"(?:^|[.\-_])(?:alpha|beta|preview|pre|rc)(?:[.\-_]?\d+)?(?:$|[.\-_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
