using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using carton.Core.Services;
using Velopack.Sources;

namespace carton.GUI.Services;

public sealed class VelopackAcceleratedFileDownloader : HttpClientFileDownloader
{
    private readonly Action<string>? _log;

    public VelopackAcceleratedFileDownloader(Action<string>? log = null)
    {
        _log = log;
    }

    public override async Task DownloadFile(
        string url,
        string targetFile,
        Action<int> progress,
        IDictionary<string, string>? headers,
        double timeout,
        CancellationToken cancelToken)
    {
        var candidates = GitHubMirrorHelper.BuildCandidateUrls(url);
        if (candidates.Count == 0)
        {
            throw new ArgumentException("Download URL must not be empty.", nameof(url));
        }

        Exception? lastError = null;
        foreach (var candidateUrl in candidates)
        {
            TryDeleteFile(targetFile + ".download");
            try
            {
                using var httpClient = CreateHttpClient(headers, timeout);
                var downloader = new AcceleratedFileDownloader(httpClient, _log);
                await downloader.DownloadFileAsync(
                    candidateUrl,
                    targetFile,
                    new Progress<FileDownloadProgress>(downloadProgress => progress(downloadProgress.Percent)),
                    cancelToken).ConfigureAwait(false);
                TryDeleteFile(targetFile + ".download");
                return;
            }
            catch (Exception ex) when (!cancelToken.IsCancellationRequested)
            {
                TryDeleteFile(targetFile + ".download");
                lastError = ex;
                _log?.Invoke($"Velopack download failed via '{candidateUrl}': {ex.Message}");
            }
        }

        if (lastError != null)
        {
            throw lastError;
        }
    }

    public override Task<byte[]> DownloadBytes(
        string url,
        IDictionary<string, string>? headers,
        double timeout)
        => FetchAsync(url, headers, timeout, content => content.ReadAsByteArrayAsync(), "byte");

    public override Task<string> DownloadString(
        string url,
        IDictionary<string, string>? headers,
        double timeout)
        => FetchAsync(url, headers, timeout, content => content.ReadAsStringAsync(), "text");

    private async Task<T> FetchAsync<T>(
        string url,
        IDictionary<string, string>? headers,
        double timeout,
        Func<HttpContent, Task<T>> readContent,
        string kind)
    {
        var candidates = GitHubMirrorHelper.BuildCandidateUrls(url);
        if (candidates.Count == 0)
        {
            throw new ArgumentException("Download URL must not be empty.", nameof(url));
        }

        Exception? lastError = null;
        foreach (var candidateUrl in candidates)
        {
            try
            {
                using var httpClient = CreateHttpClient(headers, timeout);
                using var response = await httpClient.GetAsync(candidateUrl).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Mirror returned unexpected HTML response for '{candidateUrl}'.");
                }

                return await readContent(response.Content).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lastError = ex;
                _log?.Invoke($"Velopack {kind} fetch failed via '{candidateUrl}': {ex.Message}");
            }
        }

        throw lastError!;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
