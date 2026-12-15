using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using carton.Core.Models;
using carton.Core.Services;
using carton.Core.Utilities;
using NuGet.Versioning;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace carton.GUI.Services;

public interface IAppUpdateService
{
    string CurrentVersion { get; }

    bool IsUpdatePendingRestart { get; }

    string? PendingRestartVersion { get; }

    bool SupportsInAppUpdates { get; }

    bool SupportsDirectInstallerUpdates { get; }

    bool SupportsDirectPortableUpdates { get; }

    string ReleasesPageUrl { get; }

    long ResolveExpectedDownloadSize(AppUpdateResult update);

    Task<AppUpdateResult?> CheckForUpdatesAsync(CancellationToken cancellationToken = default);

    Task<GitHubReleaseInfo?> GetLatestReleaseInfoAsync(CancellationToken cancellationToken = default);

    Task DownloadUpdateAsync(
        AppUpdateResult update,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task RestartToApplyDownloadedUpdateAsync(bool silentRestart = false);
}

public sealed record AppUpdateResult(
    string Version,
    string? ReleaseNotesMarkdown,
    UpdateInfo? UpdateInfo,
    GitHubReleaseInfo ReleaseInfo);

public sealed record GitHubReleaseInfo(
    string Tag,
    string Version,
    bool IsPrerelease,
    string Name,
    string Body,
    IReadOnlyList<GitHubAssetInfo> Assets,
    DateTimeOffset PublishedAt);

public sealed record GitHubAssetInfo(
    string Name,
    string DownloadUrl,
    long Size,
    string? Sha256 = null);

public sealed record AppUpdateDownloadProgress(
    int Percent,
    long BytesReceived,
    long TotalBytes);

public sealed class AppUpdateService : IAppUpdateService
{
    private static readonly TimeSpan DirectManifestLookupTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ManifestLookupTimeout = TimeSpan.FromSeconds(10);
    private const string ManifestUpdateUrlEnvVar = "CARTON_UPDATE_URL";
    private const string WindowsPortableHelperExecutableName = "carton-helper.exe";
    private const string UnixPortableHelperExecutableName = "carton-helper";
    private const string DefaultWindowsMainExecutableName = "carton.exe";
    private const string DefaultUnixMainExecutableName = "carton";
    private const string PendingDirectUpdateStateFileName = ".carton_pending_update";
    private const string DirectUpdateKindInstaller = "installer";
    private const string DirectUpdateKindPortable = "portable";
    private readonly string _repositoryUrl;
    private readonly Action<string>? _log;
    private readonly Lazy<IVelopackLocator> _locator;
    private readonly HttpClient _httpClient;
    private readonly string _repoOwner;
    private readonly string _repoName;
    private readonly string? _manifestUrlOverride;
    private readonly string? _stateDirectoryOverride;
    private readonly bool _supportsInAppUpdates;
    private readonly bool _supportsDirectInstallerUpdates;
    private readonly bool _supportsDirectPortableUpdates;

    private VelopackAsset? _stagedRelease;
    private string? _downloadedInstallerPath;
    private string? _downloadedInstallerVersion;
    private string? _downloadedPortableArchivePath;
    private string? _downloadedPortableArchiveVersion;

    public AppUpdateService(
        string repositoryUrl,
        Action<string>? log = null,
        HttpMessageHandler? httpMessageHandler = null,
        string? manifestUrlOverride = null,
        string? stateDirectoryOverride = null)
    {
        if (string.IsNullOrWhiteSpace(repositoryUrl))
        {
            throw new ArgumentException("Repository URL must be provided", nameof(repositoryUrl));
        }

        var repo = ParseRepository(repositoryUrl);
        _repoOwner = repo.owner;
        _repoName = repo.repo;
        _repositoryUrl = $"https://github.com/{_repoOwner}/{_repoName}";
        _log = log;
        _manifestUrlOverride = manifestUrlOverride;
        _stateDirectoryOverride = stateDirectoryOverride;
        _locator = new Lazy<IVelopackLocator>(() =>
            VelopackLocator.Current ?? VelopackLocator.CreateDefaultForPlatform());
        _httpClient = httpMessageHandler != null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient();
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("carton", CartonApplicationInfo.Version));

        CurrentVersion = CartonApplicationInfo.Version;
        _supportsInAppUpdates = DetermineSupportsInAppUpdates();
        _supportsDirectInstallerUpdates = DetermineSupportsDirectInstallerUpdates();
        _supportsDirectPortableUpdates = DetermineSupportsDirectPortableUpdates();
        RestorePendingDirectUpdateState();
    }

    public string CurrentVersion { get; }

    public bool SupportsInAppUpdates => _supportsInAppUpdates;

    public bool SupportsDirectInstallerUpdates => _supportsDirectInstallerUpdates;

    public bool SupportsDirectPortableUpdates => _supportsDirectPortableUpdates;

    public string ReleasesPageUrl => $"{_repositoryUrl}/releases";

    public string? PendingRestartVersion
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_downloadedInstallerVersion))
            {
                return _downloadedInstallerVersion;
            }

            if (!string.IsNullOrWhiteSpace(_downloadedPortableArchiveVersion))
            {
                return _downloadedPortableArchiveVersion;
            }

            if (!SupportsInAppUpdates)
            {
                return null;
            }

            var release = GetPendingRestartRelease();
            if (release?.Version == null)
            {
                return null;
            }

            return NormalizeVersion(release.Version.ToString());
        }
    }

    public bool IsUpdatePendingRestart
    {
        get
        {
            return !string.IsNullOrWhiteSpace(_downloadedInstallerPath) ||
                   !string.IsNullOrWhiteSpace(_downloadedPortableArchivePath) ||
                   (SupportsInAppUpdates && GetPendingRestartRelease() != null);
        }
    }

    public async Task<AppUpdateResult?> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var releaseInfo = await GetLatestReleaseInfoAsync(cancellationToken).ConfigureAwait(false);
        if (releaseInfo == null)
        {
            Log("No release manifest found.");
            return null;
        }

        if (!IsRemoteVersionNewerThanCurrent(releaseInfo.Version))
        {
            Log($"Current version ({CurrentVersion}) is up to date.");
            return null;
        }

        if (!SupportsInAppUpdates)
        {
            return new AppUpdateResult(releaseInfo.Version, releaseInfo.Body, null, releaseInfo);
        }

        var manager = CreateManager(releaseInfo, allowVersionDowngrade: true);
        try
        {
            Log($"Checking Velopack feed from release assets (tag={releaseInfo.Tag}, allowVersionDowngrade={true})");

            var info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (info?.TargetFullRelease == null)
            {
                _stagedRelease = manager.UpdatePendingRestart;
                Log("Velopack feed returned no updates.");
                return null;
            }

            var version = info.TargetFullRelease.Version?.ToString() ?? releaseInfo.Version;
            return new AppUpdateResult(version, releaseInfo.Body, info, releaseInfo);
        }
        finally
        {
            DisposeManager(manager);
        }
    }

    public async Task<GitHubReleaseInfo?> GetLatestReleaseInfoAsync(CancellationToken cancellationToken = default)
    {
        var manifestUrl = ResolveManifestUrl();
        var candidates = GitHubMirrorHelper.BuildCandidateUrls(manifestUrl, preferDirectGitHub: true);
        Exception? lastError = null;

        foreach (var candidateUrl in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var attemptTimeout = !GitHubMirrorHelper.IsMirrorUrl(candidateUrl) && candidates.Count > 1
                    ? DirectManifestLookupTimeout
                    : ManifestLookupTimeout;
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(attemptTimeout);

                using var request = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    Log($"Update manifest returned 404 at '{candidateUrl}'.");
                    if (!GitHubMirrorHelper.IsMirrorUrl(candidateUrl) ||
                        response.Headers.Contains("x-github-request-id"))
                    {
                        return null;
                    }

                    continue;
                }

                response.EnsureSuccessStatusCode();

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                {
                    var htmlError = new InvalidDataException($"Update manifest returned HTML at '{candidateUrl}'.");
                    lastError = htmlError;
                    Log($"{htmlError.Message} Trying next source.");
                    continue;
                }

                await using var stream = await response.Content
                    .ReadAsStreamAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
                using var document = await JsonDocument
                    .ParseAsync(stream, cancellationToken: timeoutCts.Token)
                    .ConfigureAwait(false);

                var release = ParseReleaseManifest(document.RootElement, manifestUrl);
                if (release == null)
                {
                    var invalidError = new InvalidDataException($"Invalid update manifest at '{candidateUrl}'.");
                    lastError = invalidError;
                    Log(invalidError.Message);
                    continue;
                }

                return release;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
                Log($"Update manifest lookup failed at '{candidateUrl}': {ex.Message}");
            }
        }

        if (lastError != null)
        {
            throw lastError;
        }

        return null;
    }

    public async Task DownloadUpdateAsync(
        AppUpdateResult update,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (update == null)
        {
            throw new ArgumentNullException(nameof(update));
        }

        if (!SupportsInAppUpdates)
        {
            if (SupportsDirectInstallerUpdates)
            {
                var installerAsset = ResolvePreferredInstallerAsset(update.ReleaseInfo)
                    ?? throw new InvalidOperationException("No Windows installer asset was found for this release.");
                await DownloadDirectUpdateAsync(
                    update.Version,
                    installerAsset,
                    update.ReleaseInfo,
                    isInstaller: true,
                    progress,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (SupportsDirectPortableUpdates)
            {
                var portableAsset = ResolvePreferredPortableAsset(update.ReleaseInfo)
                    ?? throw new InvalidOperationException("No portable asset was found for this release.");
                await DownloadDirectUpdateAsync(
                    update.Version,
                    portableAsset,
                    update.ReleaseInfo,
                    isInstaller: false,
                    progress,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            throw new InvalidOperationException("Direct updates are not supported for this build.");
        }

        var totalBytes = ResolveExpectedDownloadSize(update);
        var manager = CreateManager(update.ReleaseInfo);
        try
        {
            Log($"Downloading update {update.Version}");

            await manager.DownloadUpdatesAsync(
                update.UpdateInfo!,
                percent =>
                {
                    var normalizedPercent = Math.Clamp(percent, 0, 100);
                    var bytesReceived = totalBytes <= 0
                        ? 0
                        : (long)Math.Round(totalBytes * (normalizedPercent / 100d), MidpointRounding.AwayFromZero);
                    progress?.Report(new AppUpdateDownloadProgress(normalizedPercent, bytesReceived, totalBytes));
                },
                cancellationToken).ConfigureAwait(false);

            _stagedRelease = update.UpdateInfo!.TargetFullRelease;
        }
        finally
        {
            DisposeManager(manager);
        }
    }

    public async Task RestartToApplyDownloadedUpdateAsync(bool silentRestart = false)
    {
        if (!SupportsInAppUpdates)
        {
            if (!string.IsNullOrWhiteSpace(_downloadedInstallerPath) && File.Exists(_downloadedInstallerPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _downloadedInstallerPath,
                    UseShellExecute = true
                });
                ClearPendingDirectUpdateState();
                Environment.Exit(0);
                return;
            }

            if (!string.IsNullOrWhiteSpace(_downloadedPortableArchivePath) && File.Exists(_downloadedPortableArchivePath))
            {
                StartPortableUpdater(_downloadedPortableArchivePath);
                ClearPendingDirectUpdateState();
                Environment.Exit(0);
                return;
            }

            if (SupportsDirectPortableUpdates)
            {
                throw new InvalidOperationException("No downloaded portable package is ready to apply.");
            }

            throw new InvalidOperationException("No downloaded installer is ready to apply.");
        }

        if (_stagedRelease == null)
        {
            _stagedRelease = GetPendingRestartRelease();
        }

        if (_stagedRelease == null)
        {
            throw new InvalidOperationException("No downloaded update is ready to apply.");
        }

        Log($"Applying update {_stagedRelease.Version} (restart={true})");
        var updater = CreateManager();
        try
        {
            updater.ApplyUpdatesAndRestart(
                _stagedRelease,
                Array.Empty<string>());
            await Task.CompletedTask.ConfigureAwait(false);
        }
        finally
        {
            DisposeManager(updater);
        }
    }

    private UpdateManager CreateManager(
        GitHubReleaseInfo? releaseInfo = null,
        bool allowVersionDowngrade = false)
    {
        var options = new UpdateOptions
        {
            ExplicitChannel = ResolveVelopackChannel(),
            AllowVersionDowngrade = allowVersionDowngrade,
            MaximumDeltasBeforeFallback = 2
        };

        var downloader = new VelopackAcceleratedFileDownloader(Log);
        var source = new SimpleWebSource(
            GetReleaseDownloadBaseUrl(releaseInfo?.Tag),
            downloader,
            ManifestLookupTimeout.TotalMinutes);
        return new UpdateManager(source, options, _locator.Value);
    }

    private static void DisposeManager(UpdateManager? manager)
    {
        if (manager == null)
        {
            return;
        }

        if (manager is IAsyncDisposable asyncDisposable)
        {
            asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return;
        }

        if (manager is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void Log(string message)
    {
        _log?.Invoke(message);
    }

    public long ResolveExpectedDownloadSize(AppUpdateResult update)
    {
        if (update.UpdateInfo == null)
        {
            var directAsset = SupportsDirectPortableUpdates
                ? ResolvePreferredPortableAsset(update.ReleaseInfo)
                : ResolvePreferredInstallerAsset(update.ReleaseInfo);
            return directAsset?.Size ?? 0;
        }

        var deltaPackages = update.UpdateInfo.DeltasToTarget;
        if (deltaPackages is { Length: > 0 })
        {
            var deltaBytes = deltaPackages
                .Where(asset => asset != null)
                .Sum(asset => Math.Max(0, asset.Size));
            if (deltaBytes > 0)
            {
                return deltaBytes;
            }
        }

        var fullRelease = update.UpdateInfo.TargetFullRelease;
        if (fullRelease != null && fullRelease.Size > 0)
        {
            return fullRelease.Size;
        }

        var fileName = fullRelease?.FileName;
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var matchedAsset = update.ReleaseInfo.Assets.FirstOrDefault(asset =>
                string.Equals(asset.Name, fileName, StringComparison.OrdinalIgnoreCase));
            if (matchedAsset != null && matchedAsset.Size > 0)
            {
                return matchedAsset.Size;
            }
        }

        return 0;
    }

    private VelopackAsset? GetPendingRestartRelease()
    {
        if (_stagedRelease != null)
        {
            return _stagedRelease;
        }

        var manager = CreateManager();
        try
        {
            _stagedRelease = manager.UpdatePendingRestart;
            return _stagedRelease;
        }
        finally
        {
            DisposeManager(manager);
        }
    }

    private bool DetermineSupportsInAppUpdates()
    {
#if INSTALLER_BUILD
        if (OperatingSystem.IsWindows())
        {
            // Windows installer builds apply updates via the downloaded NSIS setup.
            return false;
        }
#endif

        try
        {
            var locator = _locator.Value;
            if (locator == null)
            {
                return false;
            }

            if (locator.IsPortable)
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                var updateExePath = locator.UpdateExePath;
                if (string.IsNullOrWhiteSpace(updateExePath) || !File.Exists(updateExePath))
                {
                    return false;
                }
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return locator.CurrentlyInstalledVersion != null;
            }

            return true;
        }
        catch (Exception ex)
        {
            Log($"Failed to determine update capability: {ex.Message}");
            return false;
        }
    }

    private static bool DetermineSupportsDirectInstallerUpdates()
    {
#if INSTALLER_BUILD
        return OperatingSystem.IsWindows();
#else
        return false;
#endif
    }

    private static bool DetermineSupportsDirectPortableUpdates()
    {
#if INSTALLER_BUILD
        return false;
#else
        if (!SupportsPortableUpdaterPlatform())
        {
            return false;
        }

        var appDirectory = AppDomain.CurrentDomain.BaseDirectory;
        var updaterPath = Path.Combine(appDirectory, GetPortableHelperExecutableName());
        return File.Exists(updaterPath);
#endif
    }

    private static bool SupportsPortableUpdaterPlatform()
        => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    private static string GetPortableHelperExecutableName()
        => OperatingSystem.IsWindows()
            ? WindowsPortableHelperExecutableName
            : UnixPortableHelperExecutableName;

    private static string GetDefaultMainExecutableName()
        => OperatingSystem.IsWindows()
            ? DefaultWindowsMainExecutableName
            : DefaultUnixMainExecutableName;

    private bool IsRemoteVersionNewerThanCurrent(string remoteVersion)
        => IsVersionNewerThanCurrent(remoteVersion);

    private bool IsPendingDirectUpdateNewerThanCurrent(string updateVersion)
        => IsVersionNewerThanCurrent(updateVersion);

    private bool IsVersionNewerThanCurrent(string version)
    {
        var normalizedUpdateVersion = NormalizeVersion(version);
        var normalizedCurrentVersion = NormalizeVersion(CurrentVersion);
        if (!NuGetVersion.TryParse(normalizedUpdateVersion, out var pendingVersion) ||
            !NuGetVersion.TryParse(normalizedCurrentVersion, out var currentVersion))
        {
            Log($"Failed to compare update version '{version}' with current version '{CurrentVersion}'.");
            return false;
        }

        return pendingVersion.CompareTo(currentVersion) > 0;
    }

    private static (string owner, string repo) ParseRepository(string repositoryUrl)
    {
        var uri = new Uri(repositoryUrl);
        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            throw new ArgumentException("Repository URL must be in the form https://github.com/<owner>/<repo>", nameof(repositoryUrl));
        }

        return (segments[0], segments[1].Replace(".git", string.Empty, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeVersion(string tag)
        => GitHubReleaseLookup.NormalizeVersion(tag);

    private string ResolveManifestUrl()
    {
        if (!string.IsNullOrWhiteSpace(_manifestUrlOverride))
        {
            return _manifestUrlOverride.Trim();
        }

        var envOverride = Environment.GetEnvironmentVariable(ManifestUpdateUrlEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return envOverride.Trim();
        }

        return $"{_repositoryUrl}/releases/latest/download/latest.json";
    }

    private string GetReleaseDownloadBaseUrl(string? tag)
    {
        var resolvedTag = string.IsNullOrWhiteSpace(tag)
            ? GetDefaultReleaseTag()
            : tag.Trim();
        return $"{_repositoryUrl}/releases/download/{Uri.EscapeDataString(resolvedTag)}";
    }

    private string GetDefaultReleaseTag()
        => CurrentVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            ? CurrentVersion
            : $"v{CurrentVersion}";

    private static string ResolveVelopackChannel()
        => $"{GetPlatformRidPrefix()}-release";

    private static string GetPlatformRidPrefix()
    {
        if (OperatingSystem.IsWindows())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "win-arm64",
                Architecture.X64 => "win-x64",
                _ => "win"
            };
        }

        if (OperatingSystem.IsLinux())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "linux-arm64",
                Architecture.X64 => "linux-x64",
                _ => "linux"
            };
        }

        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "osx-arm64",
                Architecture.X64 => "osx-x64",
                _ => "osx"
            };
        }

        return "unknown";
    }

    private GitHubReleaseInfo? ParseReleaseManifest(JsonElement root, string manifestUrl)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (ReadBool(root, "draft") == true || ReadBool(root, "prerelease") == true)
        {
            return null;
        }

        var rawVersion = ReadString(root, "version");
        var rawTag = ReadString(root, "tag") ?? ReadString(root, "tag_name");
        var versionSource = !string.IsNullOrWhiteSpace(rawVersion) ? rawVersion : rawTag;
        if (string.IsNullOrWhiteSpace(versionSource))
        {
            return null;
        }

        var version = NormalizeVersion(versionSource);
        if (string.IsNullOrWhiteSpace(version) || !NuGetVersion.TryParse(version, out _))
        {
            return null;
        }

        var tag = !string.IsNullOrWhiteSpace(rawTag) ? rawTag.Trim() : $"v{version}";
        var notes = ReadString(root, "notes") ?? ReadString(root, "body") ?? string.Empty;
        var name = ReadString(root, "name") ?? $"{_repoName} {version}";
        var publishedAt = ParseDateTime(ReadString(root, "pub_date") ?? ReadString(root, "published_at"));

        var assets = new List<GitHubAssetInfo>();
        var seenAssetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("assets", out var assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsElement.EnumerateArray())
            {
                var assetName = ReadString(asset, "name");
                var downloadUrl = ReadString(asset, "url") ?? ReadString(asset, "browser_download_url");
                var size = ReadInt64(asset, "size");
                var sha256 = ReadString(asset, "sha256");

                if (!string.IsNullOrWhiteSpace(assetName) &&
                    !string.IsNullOrWhiteSpace(downloadUrl) &&
                    IsAllowedAssetDownloadUrl(downloadUrl, manifestUrl) &&
                    seenAssetNames.Add(assetName))
                {
                    assets.Add(new GitHubAssetInfo(assetName, downloadUrl.Trim(), size, sha256));
                }
            }
        }

        if (root.TryGetProperty("platforms", out var platformsElement) && platformsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var platform in platformsElement.EnumerateObject())
            {
                if (platform.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var downloadUrl = ReadString(platform.Value, "url");
                if (string.IsNullOrWhiteSpace(downloadUrl) ||
                    !IsAllowedAssetDownloadUrl(downloadUrl, manifestUrl))
                {
                    continue;
                }

                var assetName = ExtractFileNameFromUrl(downloadUrl);
                if (string.IsNullOrWhiteSpace(assetName) || !seenAssetNames.Add(assetName))
                {
                    continue;
                }

                var size = ReadInt64(platform.Value, "size");
                var sha256 = ReadString(platform.Value, "sha256");
                assets.Add(new GitHubAssetInfo(assetName, downloadUrl.Trim(), size, sha256));
            }
        }

        return new GitHubReleaseInfo(
            tag,
            version,
            false,
            string.IsNullOrWhiteSpace(name) ? tag : name,
            notes,
            assets,
            publishedAt);
    }

    private bool IsAllowedAssetDownloadUrl(string downloadUrl, string manifestUrl)
    {
        if (!Uri.TryCreate(downloadUrl.Trim(), UriKind.Absolute, out var assetUri) ||
            (assetUri.Scheme != Uri.UriSchemeHttp && assetUri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var expectedDownloadPrefix = $"{_repositoryUrl}/releases/download/";
        if (assetUri.AbsoluteUri.StartsWith(expectedDownloadPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Uri.TryCreate(manifestUrl, UriKind.Absolute, out var manifestUri) &&
               !string.Equals(manifestUri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(assetUri.Scheme, manifestUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(assetUri.Host, manifestUri.Host, StringComparison.OrdinalIgnoreCase) &&
               assetUri.Port == manifestUri.Port;
    }

    private static string? ExtractFileNameFromUrl(string url)
    {
        var candidate = Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath
            : url.Split('?', '#')[0];
        var segment = candidate.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return string.IsNullOrWhiteSpace(segment) ? null : Uri.UnescapeDataString(segment);
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static bool? ReadBool(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var property)
            ? property.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;
    }

    private static long ReadInt64(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var property) &&
               property.TryGetInt64(out var parsedValue)
            ? parsedValue
            : 0;
    }

    private static DateTimeOffset ParseDateTime(string? value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : DateTimeOffset.MinValue;
    }

    internal async Task DownloadDirectUpdateAsync(
        string targetVersion,
        GitHubAssetInfo asset,
        GitHubReleaseInfo releaseInfo,
        bool isInstaller,
        IProgress<AppUpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var candidates = GitHubMirrorHelper.BuildCandidateUrls(asset.DownloadUrl);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException($"Asset '{asset.Name}' has no valid download URL.");
        }

        var fileName = Path.GetFileName(asset.Name);
        var downloadDirectory = !string.IsNullOrWhiteSpace(_stateDirectoryOverride)
            ? _stateDirectoryOverride
            : Path.GetTempPath();
        Directory.CreateDirectory(downloadDirectory);
        var tempPath = Path.Combine(downloadDirectory, fileName);
        var partialPath = tempPath + ".partial";
        ClearDownloadedDirectUpdateState();

        Exception? lastError = null;
        foreach (var candidateUrl in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryDeleteFile(partialPath);
            TryDeleteFile(partialPath + ".download");

            using var downloadClient = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            downloadClient.DefaultRequestHeaders.UserAgent.Add(
                new ProductInfoHeaderValue("carton", CartonApplicationInfo.Version));
            var downloader = new AcceleratedFileDownloader(downloadClient, Log);

            try
            {
                await downloader.DownloadFileAsync(
                    candidateUrl,
                    partialPath,
                    new Progress<FileDownloadProgress>(downloadProgress =>
                    {
                        var totalBytes = downloadProgress.TotalBytes > 0 ? downloadProgress.TotalBytes : asset.Size;
                        var percent = totalBytes > 0
                            ? (int)Math.Clamp(downloadProgress.BytesReceived * 100 / totalBytes, 0, 100)
                            : 0;
                        progress?.Report(new AppUpdateDownloadProgress(percent, downloadProgress.BytesReceived, totalBytes));
                    }),
                    cancellationToken).ConfigureAwait(false);

                ValidateDownloadedDirectUpdateFile(partialPath, asset.Size);
                await VerifyDownloadedAssetSha256Async(partialPath, asset, releaseInfo, cancellationToken)
                    .ConfigureAwait(false);

                File.Move(partialPath, tempPath, overwrite: true);
                TryDeleteFile(partialPath + ".download");

                if (isInstaller)
                {
                    _downloadedInstallerPath = tempPath;
                    _downloadedInstallerVersion = targetVersion;
                    PersistPendingDirectUpdateState(DirectUpdateKindInstaller, targetVersion, tempPath);
                }
                else
                {
                    _downloadedPortableArchivePath = tempPath;
                    _downloadedPortableArchiveVersion = targetVersion;
                    PersistPendingDirectUpdateState(DirectUpdateKindPortable, targetVersion, tempPath);
                }

                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
                TryDeleteFile(partialPath);
                TryDeleteFile(partialPath + ".download");
                Log($"Direct update download failed via '{candidateUrl}': {ex.Message}");
            }
        }

        if (lastError != null)
        {
            throw lastError;
        }
    }

    internal async Task VerifyDownloadedAssetSha256Async(
        string filePath,
        GitHubAssetInfo asset,
        GitHubReleaseInfo releaseInfo,
        CancellationToken cancellationToken = default)
    {
        var expectedSha256 = await ResolveExpectedSha256Async(asset, releaseInfo, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(expectedSha256) || !IsValidSha256Hex(expectedSha256))
        {
            throw new InvalidDataException($"Missing or invalid SHA-256 checksum for '{asset.Name}'.");
        }

        await using var stream = File.OpenRead(filePath);
        var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var actualHex = Convert.ToHexStringLower(hashBytes);
        if (!string.Equals(actualHex, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SHA-256 verification failed for '{asset.Name}': expected {expectedSha256.Trim()}, got {actualHex}.");
        }
    }

    private static bool IsValidSha256Hex(string value)
        => value.Length == 64 && value.All(Uri.IsHexDigit);

    private async Task<string?> ResolveExpectedSha256Async(
        GitHubAssetInfo asset,
        GitHubReleaseInfo releaseInfo,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(asset.Sha256))
        {
            return asset.Sha256.Trim();
        }

        var sidecarName = $"{asset.Name}.sha256";
        var sidecarAsset = releaseInfo.Assets.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, sidecarName, StringComparison.OrdinalIgnoreCase));
        if (sidecarAsset == null || string.IsNullOrWhiteSpace(sidecarAsset.DownloadUrl))
        {
            return null;
        }

        foreach (var candidateUrl in GitHubMirrorHelper.BuildCandidateUrls(sidecarAsset.DownloadUrl))
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(ManifestLookupTimeout);

                using var response = await _httpClient.GetAsync(candidateUrl, timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var content = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var token = content
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(token) && IsValidSha256Hex(token))
                {
                    return token;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log($"SHA-256 sidecar fetch failed at '{candidateUrl}': {ex.Message}");
            }
        }

        return null;
    }

    private void RestorePendingDirectUpdateState()
    {
        var statePath = GetPendingDirectUpdateStatePath();
        if (!File.Exists(statePath))
        {
            return;
        }

        try
        {
            var lines = File.ReadAllLines(statePath);
            if (lines.Length < 3)
            {
                ClearPendingDirectUpdateState();
                return;
            }

            var kind = lines[0].Trim();
            var version = lines[1].Trim();
            var updatePath = lines[2].Trim();
            if (string.IsNullOrWhiteSpace(kind) ||
                string.IsNullOrWhiteSpace(version) ||
                string.IsNullOrWhiteSpace(updatePath) ||
                !File.Exists(updatePath) ||
                !IsPendingDirectUpdateNewerThanCurrent(version))
            {
                ClearPendingDirectUpdateState();
                return;
            }

            if (string.Equals(kind, DirectUpdateKindInstaller, StringComparison.OrdinalIgnoreCase) &&
                SupportsDirectInstallerUpdates)
            {
                _downloadedInstallerPath = updatePath;
                _downloadedInstallerVersion = version;
                return;
            }

            if (string.Equals(kind, DirectUpdateKindPortable, StringComparison.OrdinalIgnoreCase) &&
                SupportsDirectPortableUpdates)
            {
                _downloadedPortableArchivePath = updatePath;
                _downloadedPortableArchiveVersion = version;
                return;
            }

            ClearPendingDirectUpdateState();
        }
        catch (Exception ex)
        {
            Log($"Failed to restore pending direct update state: {ex.Message}");
            ClearPendingDirectUpdateState();
        }
    }

    private void PersistPendingDirectUpdateState(string kind, string version, string updatePath)
    {
        try
        {
            var stateDirectory = ResolveStateDirectory();
            Directory.CreateDirectory(stateDirectory);
            File.WriteAllLines(
                GetPendingDirectUpdateStatePath(),
                [kind, version, updatePath]);
        }
        catch (Exception ex)
        {
            Log($"Failed to persist pending direct update state: {ex.Message}");
        }
    }

    private void ClearDownloadedDirectUpdateState()
    {
        _downloadedInstallerPath = null;
        _downloadedInstallerVersion = null;
        _downloadedPortableArchivePath = null;
        _downloadedPortableArchiveVersion = null;
        ClearPendingDirectUpdateState();
    }

    private static void ValidateDownloadedDirectUpdateFile(string path, long expectedSize)
    {
        var fileInfo = new FileInfo(path);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("Downloaded update file was not found.", path);
        }

        if (fileInfo.Length <= 0)
        {
            throw new IOException($"Downloaded update file is empty: {path}");
        }

        if (expectedSize > 0 && fileInfo.Length != expectedSize)
        {
            throw new IOException(
                $"Downloaded update file size mismatch: expected {expectedSize} bytes, got {fileInfo.Length} bytes.");
        }
    }

    private void ClearPendingDirectUpdateState()
    {
        try
        {
            var statePath = GetPendingDirectUpdateStatePath();
            if (File.Exists(statePath))
            {
                File.Delete(statePath);
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to clear pending direct update state: {ex.Message}");
        }
    }

    private string ResolveStateDirectory()
        => !string.IsNullOrWhiteSpace(_stateDirectoryOverride)
            ? _stateDirectoryOverride
            : PathHelper.GetAppDataPath();

    private string GetPendingDirectUpdateStatePath()
        => Path.Combine(ResolveStateDirectory(), PendingDirectUpdateStateFileName);

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to delete file '{path}': {ex.Message}");
        }
    }

    private static void StartPortableUpdater(string archivePath)
    {
        var appDirectory = AppDomain.CurrentDomain.BaseDirectory;
        var updaterName = GetPortableHelperExecutableName();
        var updaterPath = Path.Combine(appDirectory, updaterName);
        if (!File.Exists(updaterPath))
        {
            throw new FileNotFoundException("Portable updater executable was not found.", updaterPath);
        }

        var tempUpdaterDirectory = Path.Combine(
            Path.GetTempPath(),
            "carton-helper-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempUpdaterDirectory);

        var tempUpdaterPath = Path.Combine(tempUpdaterDirectory, updaterName);
        File.Copy(updaterPath, tempUpdaterPath, overwrite: true);

        var restartExecutable = Path.GetFileName(Environment.ProcessPath);
        if (string.IsNullOrWhiteSpace(restartExecutable))
        {
            restartExecutable = GetDefaultMainExecutableName();
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = tempUpdaterPath,
            WorkingDirectory = tempUpdaterDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--carton-update");
        startInfo.ArgumentList.Add("--pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--archive");
        startInfo.ArgumentList.Add(archivePath);
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(appDirectory);
        startInfo.ArgumentList.Add("--restart");
        startInfo.ArgumentList.Add(restartExecutable);

        Process.Start(startInfo);
    }

    private static GitHubAssetInfo? ResolvePreferredInstallerAsset(GitHubReleaseInfo release)
    {
        if (release.Assets.Count == 0)
        {
            return null;
        }

        var preferArm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

        return release.Assets
            .Where(asset => asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                            asset.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(asset => asset.Name.Contains("InnoSetup", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(asset => asset.Name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(asset =>
                preferArm64
                    ? asset.Name.Contains("win-arm64", StringComparison.OrdinalIgnoreCase)
                    : asset.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(asset =>
                preferArm64
                    ? asset.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase)
                    : asset.Name.Contains("x64", StringComparison.OrdinalIgnoreCase))
            .ThenBy(asset => asset.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }

    private static GitHubAssetInfo? ResolvePreferredPortableAsset(GitHubReleaseInfo release)
    {
        if (release.Assets.Count == 0)
        {
            return null;
        }

        var preferArm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var expectedExtension = OperatingSystem.IsLinux() ? ".tar.gz" : ".zip";
        var ridPrefix = GetPlatformRidPrefix();

        return release.Assets
            .Where(asset => asset.Name.EndsWith(expectedExtension, StringComparison.OrdinalIgnoreCase) &&
                            asset.Name.Contains("portable", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(asset => asset.Name.Contains(ridPrefix, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(asset =>
                OperatingSystem.IsLinux()
                    ? asset.Name.Contains("linux", StringComparison.OrdinalIgnoreCase)
                    : asset.Name.Contains("win", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(asset =>
                preferArm64
                    ? asset.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase)
                    : asset.Name.Contains("x64", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }
}
