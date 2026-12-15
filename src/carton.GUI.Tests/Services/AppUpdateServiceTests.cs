using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using carton.Core.Services;
using carton.GUI.Services;
using Xunit;

namespace carton.GUI.Tests.Services;

[Collection(DownloaderGlobalStateCollection.Name)]
public sealed class AppUpdateServiceTests
{
    [Fact]
    public void BuildCandidateUrls_OrdersMirrorsWithDirectGitHubFallback()
    {
        const string githubUrl = "https://github.com/821869798/carton/releases/latest/download/latest.json";

        var expected = new[]
        {
            "https://gh-proxy.com/https://github.com/821869798/carton/releases/latest/download/latest.json",
            "https://gh-proxy.org/https://github.com/821869798/carton/releases/latest/download/latest.json",
            githubUrl
        };

        Assert.Equal(expected, GitHubMirrorHelper.BuildCandidateUrls(githubUrl));
        Assert.Equal(expected, GitHubMirrorHelper.BuildCandidateUrls("https://gh-proxy.org/" + githubUrl));

        const string loopbackUrl = "http://127.0.0.1:8080/latest.json";
        Assert.Equal([loopbackUrl], GitHubMirrorHelper.BuildCandidateUrls(loopbackUrl));
    }

    [Fact]
    public async Task GetLatestReleaseInfoAsync_PrefersDirectGitHubAndFallsBackAcrossMirrors()
    {
        var requestedUrls = new List<string>();
        const string manifestJson = """
            {
              "version": "1.2.3",
              "notes": "Static manifest notes",
              "pub_date": "2026-12-01T00:00:00Z",
              "platforms": {
                "linux-x86_64": {
                  "url": "https://github.com/821869798/carton/releases/download/v1.2.3/carton-1.2.3-linux-x64.AppImage",
                  "size": 4567,
                  "sha256": "deadbeef"
                }
              },
              "assets": [
                {
                  "name": "carton-1.2.3-win-x64-Setup.exe",
                  "url": "https://github.com/821869798/carton/releases/download/v1.2.3/carton-1.2.3-win-x64-Setup.exe",
                  "size": 1234,
                  "sha256": "abcd1234"
                }
              ]
            }
            """;

        using var handler = new DelegateHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requestedUrls.Add(url);
            Assert.DoesNotContain("api.github.com", url, StringComparison.OrdinalIgnoreCase);

            if (url.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            if (url.StartsWith(GitHubMirrorHelper.GhProxyOrgPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var stateDir = CreateTempDirectory();
        try
        {
            var service = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: handler,
                stateDirectoryOverride: stateDir);

            var release = await service.GetLatestReleaseInfoAsync();

            Assert.NotNull(release);
            Assert.Equal("v1.2.3", release!.Tag);
            Assert.Equal("1.2.3", release.Version);
            Assert.Equal("Static manifest notes", release.Body);
            Assert.Equal(3, requestedUrls.Count);
            Assert.StartsWith("https://github.com/", requestedUrls[0]);
            Assert.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, requestedUrls[1]);
            Assert.StartsWith(GitHubMirrorHelper.GhProxyOrgPrefix, requestedUrls[2]);

            var setupAsset = Assert.Single(release.Assets, a => a.Name == "carton-1.2.3-win-x64-Setup.exe");
            Assert.Equal(1234, setupAsset.Size);
            Assert.Equal("abcd1234", setupAsset.Sha256);

            var appImageAsset = Assert.Single(release.Assets, a => a.Name == "carton-1.2.3-linux-x64.AppImage");
            Assert.Equal(4567, appImageAsset.Size);
            Assert.Equal("deadbeef", appImageAsset.Sha256);
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    [Fact]
    public async Task GetLatestReleaseInfoAsync_RejectsProxyHtmlAndFailsOverToNextMirror()
    {
        var requestedUrls = new List<string>();
        const string manifestJson = """
            {
              "version": "2.0.0",
              "notes": "Valid JSON from fallback mirror",
              "assets": []
            }
            """;

        using var handler = new DelegateHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (url.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Proxy error</body></html>", Encoding.UTF8, "text/html")
                };
            }

            if (url.StartsWith(GitHubMirrorHelper.GhProxyOrgPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });

        var stateDir = CreateTempDirectory();
        try
        {
            var service = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: handler,
                stateDirectoryOverride: stateDir);

            var release = await service.GetLatestReleaseInfoAsync();

            Assert.NotNull(release);
            Assert.Equal("2.0.0", release!.Version);
            Assert.Equal(3, requestedUrls.Count);
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    [Fact]
    public async Task GetLatestReleaseInfoAsync_FallsBackOnInvalidJsonManifestAndThrowsWhenAllFail()
    {
        const string errorJson = """{ "message": "Access denied" }""";
        const string validJson = """{ "version": "3.1.0", "assets": [] }""";

        using var fallbackHandler = new DelegateHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(validJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(errorJson, Encoding.UTF8, "application/json")
            };
        });

        using var allInvalidHandler = new DelegateHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(errorJson, Encoding.UTF8, "application/json")
        });

        var stateDir = CreateTempDirectory();
        try
        {
            var fallbackService = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: fallbackHandler,
                stateDirectoryOverride: stateDir);
            var release = await fallbackService.GetLatestReleaseInfoAsync();
            Assert.NotNull(release);
            Assert.Equal("3.1.0", release!.Version);

            var failingService = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: allInvalidHandler,
                stateDirectoryOverride: stateDir);
            await Assert.ThrowsAsync<InvalidDataException>(() => failingService.GetLatestReleaseInfoAsync());
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    [Fact]
    public async Task GetLatestReleaseInfoAsync_FiltersOutForeignAssetDownloadUrls()
    {
        const string manifestJson = """
            {
              "version": "1.2.3",
              "assets": [
                {
                  "name": "evil.exe",
                  "url": "https://evil.example.com/evil.exe",
                  "size": 100
                },
                {
                  "name": "carton-1.2.3-win-x64-Setup.exe",
                  "url": "https://github.com/821869798/carton/releases/download/v1.2.3/carton-1.2.3-win-x64-Setup.exe",
                  "size": 200
                }
              ],
              "platforms": {
                "linux-x86_64": {
                  "url": "https://evil.example.com/carton.AppImage",
                  "size": 300
                }
              }
            }
            """;

        using var handler = new DelegateHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
        });

        var stateDir = CreateTempDirectory();
        try
        {
            var service = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: handler,
                stateDirectoryOverride: stateDir);

            var release = await service.GetLatestReleaseInfoAsync();
            Assert.NotNull(release);
            var asset = Assert.Single(release!.Assets);
            Assert.Equal("carton-1.2.3-win-x64-Setup.exe", asset.Name);
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    [Fact]
    public async Task GetLatestReleaseInfoAsync_Fast404WithGitHubHeaderStopsRemainingMirrors()
    {
        var requestCount = 0;
        using var handler = new DelegateHttpMessageHandler(request =>
        {
            requestCount++;
            var url = request.RequestUri!.ToString();
            if (url.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var response = new HttpResponseMessage(HttpStatusCode.NotFound);
                response.Headers.Add("x-github-request-id", "test-gh-404");
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });

        var stateDir = CreateTempDirectory();
        try
        {
            var service = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: handler,
                stateDirectoryOverride: stateDir);

            var release = await service.GetLatestReleaseInfoAsync();

            Assert.Null(release);
            Assert.Equal(2, requestCount);
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    [Fact]
    public async Task GetLatestReleaseInfoAsync_ThrowsOnAllHtmlOrMixedFailureWithUnverifiedMirror404()
    {
        using var allHtmlHandler = new DelegateHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><body>Blocked</body></html>", Encoding.UTF8, "text/html")
        });

        using var mixedFailureHandler = new DelegateHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith(GitHubMirrorHelper.GhProxyComPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.StartsWith(GitHubMirrorHelper.GhProxyOrgPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var stateDir = CreateTempDirectory();
        try
        {
            var htmlService = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: allHtmlHandler,
                stateDirectoryOverride: stateDir);
            await Assert.ThrowsAsync<InvalidDataException>(() => htmlService.GetLatestReleaseInfoAsync());

            var mixedService = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: mixedFailureHandler,
                stateDirectoryOverride: stateDir);
            await Assert.ThrowsAsync<HttpRequestException>(() => mixedService.GetLatestReleaseInfoAsync());
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    [Fact]
    public async Task GetLatestReleaseInfoAsync_ReturnsNullOn404()
    {
        using var handler = new DelegateHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var stateDir = CreateTempDirectory();
        try
        {
            var service = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: handler,
                stateDirectoryOverride: stateDir);

            var release = await service.GetLatestReleaseInfoAsync();
            Assert.Null(release);
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    [Fact]
    public async Task VerifyDownloadedAssetSha256Async_AcceptsValidAndRejectsMissingOrMismatch()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var payload = Encoding.UTF8.GetBytes("carton-update-binary-payload");
            var filePath = Path.Combine(tempDir, "carton-1.0.0-win-x64-Setup.exe");
            await File.WriteAllBytesAsync(filePath, payload);
            var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

            using var handler = new DelegateHttpMessageHandler(request =>
            {
                if (request.RequestUri!.ToString().EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{expectedSha}  carton-1.0.0-win-x64-Setup.exe\n")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var service = new AppUpdateService(
                "https://github.com/821869798/carton",
                httpMessageHandler: handler,
                stateDirectoryOverride: tempDir);

            var sidecarUrl = "https://github.com/821869798/carton/releases/download/v1.0.0/carton-1.0.0-win-x64-Setup.exe.sha256";
            var release = new GitHubReleaseInfo(
                "v1.0.0",
                "1.0.0",
                false,
                "carton 1.0.0",
                string.Empty,
                [
                    new GitHubAssetInfo("carton-1.0.0-win-x64-Setup.exe", "https://github.com/821869798/carton/releases/download/v1.0.0/carton-1.0.0-win-x64-Setup.exe", payload.Length),
                    new GitHubAssetInfo("carton-1.0.0-win-x64-Setup.exe.sha256", sidecarUrl, 0)
                ],
                DateTimeOffset.UtcNow);

            await service.VerifyDownloadedAssetSha256Async(
                filePath,
                release.Assets[0],
                release);

            var badAsset = release.Assets[0] with { Sha256 = new string('0', 64) };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.VerifyDownloadedAssetSha256Async(
                    filePath,
                    badAsset,
                    release));

            var releaseWithoutChecksum = release with { Assets = [release.Assets[0]] };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.VerifyDownloadedAssetSha256Async(
                    filePath,
                    release.Assets[0],
                    releaseWithoutChecksum));
        }
        finally
        {
            DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public async Task VelopackDownloader_MetadataFetch_ReadsValidContentRejectsHtmlAndTimesOutOnStalledBody()
    {
        var downloader = new VelopackAcceleratedFileDownloader();

        await using var validServer = await LoopbackUpdateServer.StartAsync([], string.Empty);
        var manifestText = await downloader.DownloadString($"{validServer.BaseUrl}/latest.json", headers: null, timeout: 1);
        Assert.Contains("\"version\": \"99.0.0\"", manifestText, StringComparison.Ordinal);

        var manifestBytes = await downloader.DownloadBytes($"{validServer.BaseUrl}/latest.json", headers: null, timeout: 1);
        Assert.Contains("\"tag\": \"v99.0.0\"", Encoding.UTF8.GetString(manifestBytes), StringComparison.Ordinal);

        await using var htmlServer = await LoopbackUpdateServer.StartHtmlServerAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.DownloadString($"{htmlServer.BaseUrl}/releases.win-x64-release.json", headers: null, timeout: 1));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.DownloadBytes($"{htmlServer.BaseUrl}/releases.win-x64-release.json", headers: null, timeout: 1));

        await using var stalledServer = await LoopbackUpdateServer.StartStallingBodyServerAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            downloader.DownloadString($"{stalledServer.BaseUrl}/releases.win-x64-release.json", headers: null, timeout: 0.005));
    }

    [Fact]
    public async Task EndToEnd_LoopbackManifestAndDirectDownload_VerifiesSha256AndPersistsPendingState()
    {
        var payload = new byte[512 * 1024];
        Random.Shared.NextBytes(payload);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        await using var server = await LoopbackUpdateServer.StartAsync(payload, expectedSha);
        var stateDir = CreateTempDirectory();
        try
        {
            var service = new AppUpdateService(
                "https://github.com/821869798/carton",
                manifestUrlOverride: $"{server.BaseUrl}/latest.json",
                stateDirectoryOverride: stateDir);

            var release = await service.GetLatestReleaseInfoAsync();
            Assert.NotNull(release);
            Assert.Equal("99.0.0", release!.Version);

            var asset = Assert.Single(release.Assets, a => a.Name == "carton-99.0.0-win-x64-Setup.exe");
            var progressEvents = new List<AppUpdateDownloadProgress>();
            await service.DownloadDirectUpdateAsync(
                release.Version,
                asset,
                release,
                isInstaller: true,
                new SynchronousProgress<AppUpdateDownloadProgress>(p => progressEvents.Add(p)),
                CancellationToken.None);

            var downloadedPath = Path.Combine(stateDir, asset.Name);
            Assert.True(File.Exists(downloadedPath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(downloadedPath));
            Assert.Contains(progressEvents, p => p.Percent == 100);
            Assert.False(File.Exists(downloadedPath + ".partial"));
            Assert.False(File.Exists(downloadedPath + ".partial.download"));

            var pendingStatePath = Path.Combine(stateDir, ".carton_pending_update");
            Assert.True(File.Exists(pendingStatePath));
            var lines = await File.ReadAllLinesAsync(pendingStatePath);
            Assert.Equal(["installer", "99.0.0", downloadedPath], lines);

            var tamperedAsset = asset with { Sha256 = new string('f', 64) };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.DownloadDirectUpdateAsync(
                    release.Version,
                    tamperedAsset,
                    release,
                    isInstaller: true,
                    progress: null,
                    CancellationToken.None));

            Assert.False(File.Exists(downloadedPath + ".partial"));
            Assert.False(File.Exists(downloadedPath + ".partial.download"));
        }
        finally
        {
            DeleteTempDirectory(stateDir);
        }
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "carton-app-update-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteTempDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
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

    private sealed class LoopbackUpdateServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _payload;
        private readonly string _expectedSha;
        private readonly bool _htmlOnly;
        private readonly bool _stallBody;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _acceptLoop;

        private LoopbackUpdateServer(
            TcpListener listener,
            byte[] payload,
            string expectedSha,
            bool htmlOnly = false,
            bool stallBody = false)
        {
            _listener = listener;
            _payload = payload;
            _expectedSha = expectedSha;
            _htmlOnly = htmlOnly;
            _stallBody = stallBody;
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl { get; }

        public static Task<LoopbackUpdateServer> StartAsync(byte[] payload, string expectedSha)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new LoopbackUpdateServer(listener, payload, expectedSha));
        }

        public static Task<LoopbackUpdateServer> StartHtmlServerAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new LoopbackUpdateServer(listener, [], string.Empty, htmlOnly: true));
        }

        public static Task<LoopbackUpdateServer> StartStallingBodyServerAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new LoopbackUpdateServer(listener, [], string.Empty, stallBody: true));
        }

        private async Task AcceptLoopAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                    _ = Task.Run(() => HandleClientAsync(client), _shutdown.Token);
                }
                catch (OperationCanceledException)
                {
                    client?.Dispose();
                    break;
                }
                catch
                {
                    client?.Dispose();
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using var _client = client;
            await using var stream = client.GetStream();

            var buffer = new byte[4096];
            var received = 0;
            var requestText = string.Empty;
            while (received < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(received, buffer.Length - received), _shutdown.Token);
                if (read <= 0)
                {
                    break;
                }

                received += read;
                requestText = Encoding.ASCII.GetString(buffer, 0, received);
                if (requestText.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    break;
                }
            }

            if (_htmlOnly)
            {
                var body = Encoding.UTF8.GetBytes("<html><body>Proxy error</body></html>");
                var headers = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, _shutdown.Token);
                await stream.WriteAsync(body, _shutdown.Token);
                return;
            }

            if (_stallBody)
            {
                var headers = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 64\r\nConnection: close\r\n\r\n{\"partial\":");
                await stream.WriteAsync(headers, _shutdown.Token);
                await stream.FlushAsync(_shutdown.Token);
                try
                {
                    await Task.Delay(Timeout.Infinite, _shutdown.Token);
                }
                catch (OperationCanceledException)
                {
                }

                return;
            }

            var requestLine = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var method = parts.Length > 0 ? parts[0] : "GET";
            var path = parts.Length > 1 ? parts[1] : "/";

            if (path == "/latest.json")
            {
                var manifest = $$"""
                    {
                      "version": "99.0.0",
                      "tag": "v99.0.0",
                      "notes": "Loopback E2E release",
                      "pub_date": "2026-12-14T00:00:00Z",
                      "assets": [
                        {
                          "name": "carton-99.0.0-win-x64-Setup.exe",
                          "url": "{{BaseUrl}}/downloads/carton-99.0.0-win-x64-Setup.exe",
                          "size": {{_payload.Length}},
                          "sha256": "{{_expectedSha}}"
                        }
                      ]
                    }
                    """;
                var body = Encoding.UTF8.GetBytes(manifest);
                var headers = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, _shutdown.Token);
                await stream.WriteAsync(body, _shutdown.Token);
                return;
            }

            if (path == "/downloads/carton-99.0.0-win-x64-Setup.exe")
            {
                var headers = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {_payload.Length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, _shutdown.Token);
                if (!string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    await stream.WriteAsync(_payload, _shutdown.Token);
                }

                return;
            }

            var notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(notFound, _shutdown.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch
            {
            }

            _shutdown.Dispose();
        }
    }
}
