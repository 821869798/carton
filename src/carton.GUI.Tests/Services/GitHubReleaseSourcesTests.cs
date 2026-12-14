using System.Net;
using System.Text;
using carton.Core.Models;
using carton.Core.Services;
using Xunit;

namespace carton.GUI.Tests.Services;

public sealed class GitHubReleaseSourcesTests
{
    [Fact]
    public void BuildCandidateUrls_SupportsMirrorFirstAndDirectGitHubPreference()
    {
        const string githubUrl = "https://github.com/SagerNet/sing-box/releases.atom";

        Assert.Equal(
            [
                "https://gh-proxy.com/https://github.com/SagerNet/sing-box/releases.atom",
                "https://gh-proxy.org/https://github.com/SagerNet/sing-box/releases.atom",
                githubUrl
            ],
            GitHubMirrorHelper.BuildCandidateUrls(githubUrl));

        Assert.Equal(
            [
                githubUrl,
                "https://gh-proxy.com/https://github.com/SagerNet/sing-box/releases.atom",
                "https://gh-proxy.org/https://github.com/SagerNet/sing-box/releases.atom"
            ],
            GitHubMirrorHelper.BuildCandidateUrls("https://gh-proxy.com/" + githubUrl, preferDirectGitHub: true));

        const string loopbackUrl = "http://127.0.0.1:8080/releases.atom";
        Assert.Equal([loopbackUrl], GitHubMirrorHelper.BuildCandidateUrls(loopbackUrl, preferDirectGitHub: true));
    }

    [Fact]
    public async Task AtomSource_ReturnsFirstReleaseMatchingChannel()
    {
        using var httpClient = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                <?xml version="1.0" encoding="UTF-8"?>
                <feed xmlns="http://www.w3.org/2005/Atom">
                  <entry>
                    <title>v2.0.0-rc.1</title>
                    <id>tag:github.com,2008:Repository/1.0.0/v2.0.0-rc.1</id>
                    <link href="https://github.com/example/project/releases/tag/v2.0.0-rc.1" />
                    <content type="html">&lt;p&gt;Preview&lt;br/&gt;notes&lt;/p&gt;</content>
                    <published>2026-01-02T03:04:05Z</published>
                  </entry>
                  <entry>
                    <title>v1.9.0</title>
                    <id>tag:github.com,2008:Repository/1.0.0/v1.9.0</id>
                    <link href="https://github.com/example/project/releases/tag/v1.9.0" />
                    <summary>Stable notes</summary>
                    <published>2026-01-01T03:04:05Z</published>
                  </entry>
                </feed>
                """, Encoding.UTF8, "application/atom+xml")
        }));
        var source = new GitHubAtomReleaseSource(httpClient, "https://github.com/example/project/releases.atom");

        var stable = await source.GetLatestReleaseAsync(wantPrerelease: false);
        var prerelease = await source.GetLatestReleaseAsync(wantPrerelease: true);

        Assert.Equal("v1.9.0", stable?.Tag);
        Assert.Equal("1.9.0", stable?.Version);
        Assert.Equal("Stable notes", stable?.Body);
        Assert.Equal("v2.0.0-rc.1", prerelease?.Tag);
        Assert.Contains("Preview", prerelease?.Body);
    }

    [Fact]
    public async Task AtomSource_RejectsProxyHtmlAndFailsOverToNextMirror()
    {
        var requestedUrls = new List<string>();
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <title>v1.14.9</title>
                <id>tag:github.com,2008:Repository/1.0.0/v1.14.9</id>
                <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.14.9" />
              </entry>
            </feed>
            """;

        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (url.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Proxy landing page</body></html>", Encoding.UTF8, "text/html")
                };
            }

            if (url.StartsWith(GitHubMirrorHelper.GhProxyOrgPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(atom, Encoding.UTF8, "application/atom+xml")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }));

        var source = new GitHubAtomReleaseSource(httpClient, "https://github.com/SagerNet/sing-box/releases.atom");
        var release = await source.GetLatestReleaseAsync(wantPrerelease: false);

        Assert.Equal("v1.14.9", release?.Tag);
        Assert.Equal(2, requestedUrls.Count);
        Assert.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, requestedUrls[0]);
        Assert.StartsWith(GitHubMirrorHelper.GhProxyOrgPrefix, requestedUrls[1]);
    }

    [Fact]
    public async Task AtomSource_PaginatesWithAfterWhenFirstPageHasOnlyPrereleases()
    {
        var requestedUrls = new List<string>();
        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (url.Contains("?after=v1.15.0-alpha.1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        <?xml version="1.0" encoding="UTF-8"?>
                        <feed xmlns="http://www.w3.org/2005/Atom">
                          <entry>
                            <title>v1.14.9</title>
                            <id>tag:github.com,2008:Repository/1.0.0/v1.14.9</id>
                            <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.14.9" />
                          </entry>
                        </feed>
                        """, Encoding.UTF8, "application/atom+xml")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <feed xmlns="http://www.w3.org/2005/Atom">
                      <entry>
                        <title>v1.15.0-alpha.1</title>
                        <id>tag:github.com,2008:Repository/1.0.0/v1.15.0-alpha.1</id>
                        <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.15.0-alpha.1" />
                      </entry>
                    </feed>
                    """, Encoding.UTF8, "application/atom+xml")
            };
        }));

        var source = new GitHubAtomReleaseSource(httpClient, "https://github.com/SagerNet/sing-box/releases.atom");
        var stable = await source.GetLatestReleaseAsync(wantPrerelease: false);

        Assert.Equal("v1.14.9", stable?.Tag);
        Assert.Equal(2, requestedUrls.Count);
        Assert.Contains("?after=v1.15.0-alpha.1", requestedUrls[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task KernelManager_GetLatestVersionAsync_SkipsTagWithoutPublishedArchiveWithoutCallingGitHubApi()
    {
        var requestedUrls = new List<string>();
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <title>1.14.10</title>
                <id>tag:github.com,2008:Repository/509091576/v1.14.10</id>
                <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.14.10" />
              </entry>
              <entry>
                <title>1.14.9</title>
                <id>tag:github.com,2008:Repository/509091576/v1.14.9</id>
                <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.14.9" />
              </entry>
            </feed>
            """;

        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requestedUrls.Add(url);
            Assert.DoesNotContain("api.github.com", url, StringComparison.OrdinalIgnoreCase);

            if (url.EndsWith("/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(atom, Encoding.UTF8, "application/atom+xml")
                };
            }

            if (request.Method == HttpMethod.Head && url.Contains("/v1.14.10/", StringComparison.Ordinal))
            {
                var notFound = new HttpResponseMessage(HttpStatusCode.NotFound);
                notFound.Headers.Add("x-github-request-id", "test-request-id");
                return notFound;
            }

            if (request.Method == HttpMethod.Head && url.Contains("/v1.14.9/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([])
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }));

        var tempDir = Path.Combine(Path.GetTempPath(), $"carton-km-atom-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manager = new KernelManager(tempDir, httpClient);
            var latest = await manager.GetLatestVersionAsync(DownloadMirror.GhProxy);

            Assert.Equal("v1.14.9", latest);
            Assert.Contains(requestedUrls, url => url.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(requestedUrls, url => url.Contains("/v1.14.10/", StringComparison.Ordinal));
            Assert.Contains(requestedUrls, url => url.Contains("/v1.14.9/", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task KernelManager_GetLatestVersionAsync_Ref1ndSkipsTagWithoutPublishedArchive()
    {
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <title>v1.15.0-beta.2-reF1nd</title>
                <id>tag:github.com,2008:Repository/1187150850/v1.15.0-beta.2-reF1nd</id>
                <link href="https://github.com/reF1nd/sing-box-releases/releases/tag/v1.15.0-beta.2-reF1nd" />
              </entry>
              <entry>
                <title>v1.15.0-beta.1-reF1nd</title>
                <id>tag:github.com,2008:Repository/1187150850/v1.15.0-beta.1-reF1nd</id>
                <link href="https://github.com/reF1nd/sing-box-releases/releases/tag/v1.15.0-beta.1-reF1nd" />
              </entry>
              <entry>
                <title>v1.14.9-reF1nd</title>
                <id>tag:github.com,2008:Repository/1187150850/v1.14.9-reF1nd</id>
                <link href="https://github.com/reF1nd/sing-box-releases/releases/tag/v1.14.9-reF1nd" />
              </entry>
            </feed>
            """;

        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith("/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(atom, Encoding.UTF8, "application/atom+xml")
                };
            }

            if (request.Method == HttpMethod.Head && url.Contains("/v1.15.0-beta.2-reF1nd/", StringComparison.Ordinal))
            {
                var notFound = new HttpResponseMessage(HttpStatusCode.NotFound);
                notFound.Headers.Add("x-github-request-id", "test-request-id");
                return notFound;
            }

            if (request.Method == HttpMethod.Head &&
                (url.Contains("/v1.15.0-beta.1-reF1nd/", StringComparison.Ordinal) ||
                 url.Contains("/v1.14.9-reF1nd/", StringComparison.Ordinal)))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([])
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }));

        var tempDir = Path.Combine(Path.GetTempPath(), $"carton-km-ref1nd-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manager = new KernelManager(tempDir, httpClient);
            Assert.Equal("v1.15.0-beta.1-reF1nd", await manager.GetLatestVersionAsync(DownloadMirror.Ref1ndTest));
            Assert.Equal("v1.14.9-reF1nd", await manager.GetLatestVersionAsync(DownloadMirror.Ref1ndStable));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task KernelManager_GetLatestVersionAsync_FallsBackToRangeGetWhenHeadIsRejected(HttpStatusCode headStatus)
    {
        var sawRangeGet = false;
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <title>1.14.9</title>
                <id>tag:github.com,2008:Repository/509091576/v1.14.9</id>
                <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.14.9" />
              </entry>
            </feed>
            """;

        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith("/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(atom, Encoding.UTF8, "application/atom+xml")
                };
            }

            if (request.Method == HttpMethod.Head)
            {
                return new HttpResponseMessage(headStatus);
            }

            if (request.Method == HttpMethod.Get && request.Headers.Range?.Ranges.Count > 0)
            {
                sawRangeGet = true;
                return new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent([1])
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }));

        var tempDir = Path.Combine(Path.GetTempPath(), $"carton-km-range-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manager = new KernelManager(tempDir, httpClient);
            var latest = await manager.GetLatestVersionAsync(DownloadMirror.GhProxy);

            Assert.Equal("v1.14.9", latest);
            Assert.True(sawRangeGet);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task KernelManager_GetLatestVersionAsync_AbortsFastWhenAllMirrorsUnreachable()
    {
        var probedTags = new List<string>();
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <title>1.14.10</title>
                <id>tag:github.com,2008:Repository/509091576/v1.14.10</id>
                <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.14.10" />
              </entry>
              <entry>
                <title>1.14.9</title>
                <id>tag:github.com,2008:Repository/509091576/v1.14.9</id>
                <link href="https://github.com/SagerNet/sing-box/releases/tag/v1.14.9" />
              </entry>
            </feed>
            """;

        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith("/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(atom, Encoding.UTF8, "application/atom+xml")
                };
            }

            probedTags.Add(url);
            throw new HttpRequestException("Simulated network offline");
        }));

        var tempDir = Path.Combine(Path.GetTempPath(), $"carton-km-offline-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manager = new KernelManager(tempDir, httpClient);
            var latest = await manager.GetLatestVersionAsync(DownloadMirror.GhProxy);

            Assert.Null(latest);
            Assert.All(probedTags, url => Assert.Contains("/v1.14.10/", url, StringComparison.Ordinal));
            Assert.DoesNotContain(probedTags, url => url.Contains("/v1.14.9/", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }
}
