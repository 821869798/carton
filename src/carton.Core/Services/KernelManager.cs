using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text.RegularExpressions;
using carton.Core.Models;
using carton.Core.Utilities;

namespace carton.Core.Services;

public interface IKernelManager
{
    event EventHandler<DownloadProgress>? DownloadProgressChanged;
    event EventHandler<string>? StatusChanged;
    event EventHandler<KernelInfo?>? InstalledKernelChanged;

    KernelInfo? InstalledKernel { get; }
    bool IsKernelInstalled { get; }
    string KernelPath { get; }

    Task<KernelInfo?> GetInstalledKernelInfoAsync();
    Task<string?> GetLatestVersionAsync(DownloadMirror mirror = DownloadMirror.GitHub);
    Task<KernelPackageDownloadResult?> DownloadPackageAsync(string? version = null, DownloadMirror mirror = DownloadMirror.GitHub);
    Task<bool> InstallPackageAsync(KernelPackageDownloadResult package);
    Task<bool> EnsureWritableKernelAsync();
    Task<bool> DownloadAndInstallAsync(string? version = null, DownloadMirror mirror = DownloadMirror.GitHub);
    Task<bool> InstallCustomKernelAsync(string sourcePath);
    Task<bool> UninstallAsync();
    Task<bool> CheckKernelAsync();
}

public class DownloadProgress
{
    public long BytesReceived { get; set; }
    public long TotalBytes { get; set; }
    public double Progress => TotalBytes > 0 ? (double)BytesReceived / TotalBytes * 100 : 0;
    public string Status { get; set; } = string.Empty;
}

public sealed class KernelPackageDownloadResult
{
    public string TempFilePath { get; init; } = string.Empty;
    public string VersionLabel { get; init; } = string.Empty;
    public KernelInstallChannel SourceChannel { get; init; } = KernelInstallChannel.Official;
}

public class KernelManager : IKernelManager
{
    private const string WindowsNaiveProxyRuntimeDll = "libcronet.dll";
    private const string LinuxNaiveProxyRuntimePattern = "libcronet*.so*";
    private const string BuiltinVersionSuffix = " (builtin)";
    private const string BuiltinKernelMarkerSuffix = ".builtin-source";

    private const UnixFileMode ExecutableFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private readonly string _dataBinDirectory;
    private readonly string _dataKernelPath;
    private readonly string _builtinKernelPath;
    private readonly string _builtinKernelMarkerPath;
    private readonly HttpClient _httpClient;
    private readonly AcceleratedFileDownloader _fileDownloader;
    private KernelInfo? _installedKernel;

    public event EventHandler<DownloadProgress>? DownloadProgressChanged;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<KernelInfo?>? InstalledKernelChanged;

    public KernelInfo? InstalledKernel => _installedKernel;
    public bool IsKernelInstalled => ResolveActiveKernel() != null;
    public string KernelPath => ResolveActiveKernel()?.Path ?? _dataKernelPath;

    private static readonly TimeSpan GitHubLookupTimeout = TimeSpan.FromSeconds(6);
    private const string GitHubDownloadUrl = "https://github.com/SagerNet/sing-box/releases/download";
    private const string GitHubReleasesAtomUrl = "https://github.com/SagerNet/sing-box/releases.atom";

    private const string Ref1ndDownloadUrl = "https://github.com/reF1nd/sing-box-releases/releases/download";
    private const string Ref1ndReleasesAtomUrl = "https://github.com/reF1nd/sing-box-releases/releases.atom";

    public KernelManager(string baseDirectory, HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? HttpClientFactory.External;
        _dataBinDirectory = Path.Combine(baseDirectory, "bin");
        var platform = PlatformInfo.Current;
        var fileName = $"sing-box{platform.Suffix}";
        _dataKernelPath = Path.Combine(_dataBinDirectory, fileName);
        _builtinKernelPath = Path.Combine(AppContext.BaseDirectory, fileName);
        _builtinKernelMarkerPath = _dataKernelPath + BuiltinKernelMarkerSuffix;
        _fileDownloader = new AcceleratedFileDownloader(
            _httpClient,
            message => StatusChanged?.Invoke(this, message),
            diagnosticLog: _ => { });

        Directory.CreateDirectory(_dataBinDirectory);
    }



    public async Task<KernelInfo?> GetInstalledKernelInfoAsync()
    {
        var activeKernel = ResolveActiveKernel();
        if (activeKernel == null)
        {
            return SetInstalledKernel(null, null);
        }

        try
        {
            var version = await GetInstalledVersionAsync(activeKernel.Path);
            var kernelInfo = new KernelInfo
            {
                KernelVersion = FormatDisplayVersion(version, activeKernel.IsBuiltin),
                Path = activeKernel.Path,
                InstallTime = File.GetCreationTime(activeKernel.Path),
                IsBuiltin = activeKernel.IsBuiltin,
                Platform = PlatformInfo.Current
            };

            return SetInstalledKernel(kernelInfo, version);
        }
        catch
        {
            return null;
        }
    }

    private KernelInfo? SetInstalledKernel(KernelInfo? kernelInfo, string? version)
    {
        _installedKernel = kernelInfo;
        CartonApplicationInfo.SetSingBoxVersion(version);
        InstalledKernelChanged?.Invoke(this, kernelInfo);
        return kernelInfo;
    }

    private ActiveKernelCandidate? ResolveActiveKernel()
    {
        if (File.Exists(_dataKernelPath))
        {
            return new ActiveKernelCandidate(_dataKernelPath, IsBuiltin: false);
        }

        if (File.Exists(_builtinKernelPath))
        {
            return new ActiveKernelCandidate(_builtinKernelPath, IsBuiltin: true);
        }

        return null;
    }

    /// <summary>
    /// Makes sure the active kernel lives in the writable data directory. AppImage payloads
    /// are mounted read-only and usually with nosuid, so the bundled kernel can never be
    /// chowned to root or given the setuid bit in place. A kernel the user installed is left
    /// alone; a copy promoted earlier is refreshed once an app update ships a different
    /// bundled kernel.
    /// </summary>
    public async Task<bool> EnsureWritableKernelAsync()
    {
        var activeKernel = ResolveActiveKernel();
        if (activeKernel == null)
        {
            StatusChanged?.Invoke(this, "No sing-box kernel available");
            return false;
        }

        if (!activeKernel.IsBuiltin && !IsPromotedBuiltinKernelStale())
        {
            return true;
        }

        try
        {
            await PromoteBuiltinKernelAsync();
            return true;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(this, $"Failed to prepare writable kernel: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// True when the data directory holds a copy promoted from the bundled kernel and that
    /// bundled kernel has changed since, which is what an app update looks like. Without the
    /// marker file the data kernel belongs to the user and must not be overwritten.
    /// </summary>
    private bool IsPromotedBuiltinKernelStale()
    {
        try
        {
            if (!File.Exists(_builtinKernelMarkerPath) || !File.Exists(_builtinKernelPath))
            {
                return false;
            }

            return !string.Equals(
                File.ReadAllText(_builtinKernelMarkerPath).Trim(),
                BuildBuiltinKernelIdentity(),
                StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private string BuildBuiltinKernelIdentity()
    {
        var info = new FileInfo(_builtinKernelPath);
        return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
    }

    private async Task PromoteBuiltinKernelAsync()
    {
        if (!File.Exists(_builtinKernelPath))
        {
            throw new FileNotFoundException("Built-in sing-box kernel not found.", _builtinKernelPath);
        }

        // Captured before the copy so a kernel replaced midway is not recorded as promoted.
        var identity = BuildBuiltinKernelIdentity();

        await CopyBuiltinRuntimeSidecarsAsync();
        await ReplaceExecutableAsync(_builtinKernelPath, _dataKernelPath);
        TryWriteBuiltinKernelMarker(identity);
    }

    /// <summary>
    /// Copies the naiveproxy runtime shipped next to the bundled kernel, which the kernel
    /// resolves through its own directory (see <see cref="ApplyLinuxLibrarySearchPath"/>).
    /// The bundled kernel shares a directory with the app itself, so only that known runtime
    /// is copied instead of every native library that happens to sit there.
    /// </summary>
    private async Task CopyBuiltinRuntimeSidecarsAsync()
    {
        var sourceDirectory = Path.GetDirectoryName(_builtinKernelPath);
        if (string.IsNullOrWhiteSpace(sourceDirectory) ||
            string.Equals(
                Path.TrimEndingDirectorySeparator(sourceDirectory),
                Path.TrimEndingDirectorySeparator(_dataBinDirectory),
                StringComparison.Ordinal))
        {
            return;
        }

        var pattern = OperatingSystem.IsWindows() ? WindowsNaiveProxyRuntimeDll : LinuxNaiveProxyRuntimePattern;
        try
        {
            foreach (var runtimeFile in Directory.EnumerateFiles(sourceDirectory, pattern, SearchOption.TopDirectoryOnly))
            {
                await ReplaceExecutableAsync(runtimeFile, Path.Combine(_dataBinDirectory, Path.GetFileName(runtimeFile)));
            }
        }
        catch (Exception ex)
        {
            // The kernel itself still works without these; only naiveproxy would be affected.
            StatusChanged?.Invoke(this, $"Failed to copy built-in kernel runtime files: {ex.Message}");
        }
    }

    private void TryWriteBuiltinKernelMarker(string identity)
    {
        try
        {
            File.WriteAllText(_builtinKernelMarkerPath, identity);
        }
        catch
        {
            // Losing the marker only means the copy is treated as user-managed and stops
            // being refreshed automatically. It must not fail an otherwise good promotion.
        }
    }

    /// <summary>
    /// Copies a file into place through a temporary file in the same directory, so replacing
    /// a binary that is currently running is a rename instead of a write. rename(2) only swaps
    /// the directory entry, leaving the running process on its own inode, while writing to it
    /// directly would fail with ETXTBSY.
    /// </summary>
    private static async Task ReplaceExecutableAsync(string sourcePath, string destinationPath)
    {
        var temporaryPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true))
            await using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
            {
                await source.CopyToAsync(destination);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporaryPath, ExecutableFileMode);
            }

            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        finally
        {
            // Only still present when the copy or the move failed partway through.
            TryDeleteFile(temporaryPath);
        }
    }

    private static string FormatDisplayVersion(string? version, bool isBuiltin)
    {
        var normalized = CartonApplicationInfo.FormatSingBoxVersion(version);
        return isBuiltin ? $"{normalized}{BuiltinVersionSuffix}" : normalized;
    }

    private static string GetKernelWorkingDirectory(string kernelPath)
        => Path.GetDirectoryName(kernelPath) ?? AppContext.BaseDirectory;

    private static void ApplyLinuxLibrarySearchPath(ProcessStartInfo startInfo, string kernelPath)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return;
        }

        var libraryDirectory = Path.GetDirectoryName(kernelPath);
        if (string.IsNullOrWhiteSpace(libraryDirectory))
        {
            return;
        }

        var current = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
        startInfo.Environment["LD_LIBRARY_PATH"] = string.IsNullOrWhiteSpace(current)
            ? libraryDirectory
            : $"{libraryDirectory}:{current}";
    }

    private async Task<string?> GetInstalledVersionAsync(string kernelPath)
    {
        if (!File.Exists(kernelPath)) return null;

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = kernelPath,
                    Arguments = "version",
                    WorkingDirectory = GetKernelWorkingDirectory(kernelPath),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            ApplyLinuxLibrarySearchPath(process.StartInfo, kernelPath);

            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync());

            return ParseInstalledVersion(stdoutTask.Result, stderrTask.Result);
        }
        catch
        {
        }

        return null;
    }

    private static string? ParseInstalledVersion(params string?[] outputs)
    {
        foreach (var output in outputs)
        {
            foreach (var line in SplitLines(output))
            {
                var version = TryExtractVersion(line, requireSingBoxPrefix: true);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    return version;
                }
            }
        }

        foreach (var output in outputs)
        {
            foreach (var line in SplitLines(output))
            {
                var version = TryExtractVersion(line, requireSingBoxPrefix: false);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    return version;
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> SplitLines(string? output) =>
        string.IsNullOrWhiteSpace(output)
            ? []
            : output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? TryExtractVersion(string line, bool requireSingBoxPrefix)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        if (requireSingBoxPrefix && !line.Contains("sing-box", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var semanticVersionMatch = Regex.Match(
            line,
            @"\bv?(?:\d+\.){1,}\d+(?:[-+][^\s\)\]]+)?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (semanticVersionMatch.Success)
        {
            return semanticVersionMatch.Value.Trim();
        }

        var prefixedMatch = Regex.Match(
            line,
            @"sing-box(?:\s+version)?\s+([^\s\(\[]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (prefixedMatch.Success)
        {
            return prefixedMatch.Groups[1].Value.Trim();
        }

        return null;
    }

    public async Task<string?> GetLatestVersionAsync(DownloadMirror mirror = DownloadMirror.GitHub)
    {
        try
        {
            var preferDirectGitHub = IsDirectGitHubMirror(mirror);
            if (mirror is DownloadMirror.Ref1ndStable or DownloadMirror.Ref1ndTest)
            {
                return await GetLatestRef1ndVersionAsync(mirror, preferDirectGitHub);
            }

            var wantPrerelease = IsOfficialPreReleaseMirror(mirror);
            return await GetLatestOfficialVersionAsync(wantPrerelease, preferDirectGitHub);
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> DownloadAndInstallAsync(string? version = null, DownloadMirror mirror = DownloadMirror.GitHub)
    {
        var package = await DownloadPackageAsync(version, mirror);
        if (package == null)
        {
            return false;
        }

        return await InstallPackageAsync(package);
    }

    private async Task<bool> DownloadAndInstallFromRef1ndAsync(DownloadMirror mirror)
    {
        var package = await DownloadPackageAsync(null, mirror);
        if (package == null)
        {
            return false;
        }

        return await InstallPackageAsync(package);
    }

    public async Task<KernelPackageDownloadResult?> DownloadPackageAsync(string? version = null, DownloadMirror mirror = DownloadMirror.GitHub)
    {
        try
        {
            if (mirror is DownloadMirror.Ref1ndStable or DownloadMirror.Ref1ndTest)
            {
                var platform = PlatformInfo.Current;
                var ref1ndTag = string.IsNullOrWhiteSpace(version)
                    ? await GetLatestRef1ndVersionAsync(mirror, IsDirectGitHubMirror(mirror))
                    : version;
                if (string.IsNullOrWhiteSpace(ref1ndTag))
                {
                    StatusChanged?.Invoke(this, "Failed to get latest version");
                    return null;
                }

                // Hard version gate before wasting bandwidth on an unsupported kernel.
                if (!KernelVersionGuard.IsSupported(ExtractRef1ndVersion(ref1ndTag), allowUnknown: true))
                {
                    StatusChanged?.Invoke(this, $"Download blocked: {KernelVersionGuard.BuildUnsupportedMessage(ref1ndTag)}");
                    return null;
                }

                var channelLabel = GetRef1ndChannelLabel(mirror);
                var tempFile = await DownloadRef1ndPackageAsync(platform, ref1ndTag, mirror, channelLabel);
                if (string.IsNullOrWhiteSpace(tempFile))
                {
                    StatusChanged?.Invoke(this, $"ref1nd channel does not support platform: {platform.OS}-{platform.Arch}");
                    return null;
                }

                StatusChanged?.Invoke(this, $"Downloaded ref1nd sing-box {ref1ndTag} ({channelLabel})");

                return new KernelPackageDownloadResult
                {
                    TempFilePath = tempFile,
                    VersionLabel = ref1ndTag,
                    SourceChannel = mirror == DownloadMirror.Ref1ndTest
                        ? KernelInstallChannel.Ref1ndTest
                        : KernelInstallChannel.Ref1ndStable
                };
            }

            version ??= await GetLatestVersionAsync(mirror);
            if (string.IsNullOrEmpty(version))
            {
                StatusChanged?.Invoke(this, "Failed to get latest version");
                return null;
            }

            // Hard version gate before wasting bandwidth on an unsupported kernel.
            if (!KernelVersionGuard.IsSupported(version, allowUnknown: true))
            {
                StatusChanged?.Invoke(this, $"Download blocked: {KernelVersionGuard.BuildUnsupportedMessage(version)}");
                return null;
            }

            StatusChanged?.Invoke(this, $"Downloading sing-box {version}...");

            var currentPlatform = PlatformInfo.Current;
            var archiveExt = currentPlatform.OS == "windows" ? ".zip" : ".tar.gz";
            var originalUrl = BuildOfficialPackageUrl(version, currentPlatform);

            var archiveFile = Path.Combine(
                Path.GetTempPath(),
                BuildStablePackageTempFileName("sing-box", version, currentPlatform.OS, currentPlatform.Arch, archiveExt));
            await DownloadFileWithMirrorFallbackAsync(originalUrl, archiveFile, IsDirectGitHubMirror(mirror));
            StatusChanged?.Invoke(this, $"Downloaded sing-box {version}");

            return new KernelPackageDownloadResult
            {
                TempFilePath = archiveFile,
                VersionLabel = version,
                SourceChannel = IsOfficialPreReleaseMirror(mirror)
                    ? KernelInstallChannel.OfficialPreRelease
                    : KernelInstallChannel.Official
            };
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(this, $"Failed to download: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> InstallPackageAsync(KernelPackageDownloadResult package)
    {
        try
        {
            if (package == null || string.IsNullOrWhiteSpace(package.TempFilePath) || !File.Exists(package.TempFilePath))
            {
                StatusChanged?.Invoke(this, "Downloaded package not found");
                return false;
            }

            // Hard version gate: refuse to install kernels older than the minimum
            // supported version (extract the candidate binary and probe it first).
            var gateError = await ValidatePackageVersionAsync(package);
            if (gateError != null)
            {
                StatusChanged?.Invoke(this, gateError);
                return false;
            }

            var platform = PlatformInfo.Current;
            var versionLabel = string.IsNullOrWhiteSpace(package.VersionLabel) ? "package" : package.VersionLabel;
            var isDirectExecutable = platform.OS == "windows" &&
                                     string.Equals(Path.GetExtension(package.TempFilePath), ".exe", StringComparison.OrdinalIgnoreCase);

            var stagingDirectory = Path.Combine(_dataBinDirectory, $".staging-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDirectory);
            try
            {
                if (isDirectExecutable)
                {
                    StatusChanged?.Invoke(this, "Installing...");
                    var stagedExecutable = Path.Combine(stagingDirectory, Path.GetFileName(_dataKernelPath));
                    File.Copy(package.TempFilePath, stagedExecutable, overwrite: true);
                }
                else
                {
                    StatusChanged?.Invoke(this, "Extracting...");
                    await ExtractArchiveToDirectoryAsync(package.TempFilePath, stagingDirectory);
                }

                await SwapStagedKernelAsync(stagingDirectory);
                TryDeleteFile(package.TempFilePath);
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }

            // The data kernel now belongs to the user, so it must never be replaced by the
            // bundled one on the next TUN authorization.
            TryDeleteFile(_builtinKernelMarkerPath);
            await GetInstalledKernelInfoAsync();
            StatusChanged?.Invoke(this, $"Successfully installed sing-box {versionLabel}");
            return true;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(this, $"Failed to install: {ex.Message}");
            return false;
        }
    }

    private static string GetRef1ndChannelLabel(DownloadMirror mirror)
        => mirror == DownloadMirror.Ref1ndTest ? "test" : "stable";

    /// <summary>Strips ref1nd channel suffixes so the version gate sees the plain semver.</summary>
    private static string? ExtractRef1ndVersion(string? ref1ndTag)
    {
        if (string.IsNullOrWhiteSpace(ref1ndTag))
        {
            return null;
        }

        var dashIndex = ref1ndTag.IndexOf('-');
        return dashIndex > 0 ? ref1ndTag[..dashIndex] : ref1ndTag;
    }

    /// <summary>
    /// Probes the package binary for its version and returns a rejection message when
    /// it is older than <see cref="KernelVersionGuard.MinimumRequiredVersion"/>; null
    /// when the package is supported or its version could not be determined (never
    /// block an otherwise valid install on a probe failure).
    /// </summary>
    private async Task<string?> ValidatePackageVersionAsync(KernelPackageDownloadResult package)
    {
        var rawVersion = await TryProbePackageVersionAsync(package);

        // An unknown probe result (null: unparseable output, missing binary, extraction
        // failure) must never block an otherwise valid package - the start-time gate
        // probes again and rejects old kernels with a clear dialog.
        return KernelVersionGuard.IsSupported(rawVersion, allowUnknown: true)
            ? null
            : $"Install blocked: {KernelVersionGuard.BuildUnsupportedMessage(rawVersion)}";
    }

    /// <summary>
    /// Probes the package's kernel binary version without installing it: direct
    /// executables are probed in place, archives are extracted to a throwaway
    /// directory first. Returns null when the version cannot be determined.
    /// </summary>
    private async Task<string?> TryProbePackageVersionAsync(KernelPackageDownloadResult package)
    {
        try
        {
            var platform = PlatformInfo.Current;
            var isDirectExecutable = platform.OS == "windows" &&
                                     string.Equals(Path.GetExtension(package.TempFilePath), ".exe", StringComparison.OrdinalIgnoreCase);
            if (isDirectExecutable)
            {
                return await GetInstalledVersionAsync(package.TempFilePath);
            }

            var probeDirectory = Path.Combine(Path.GetTempPath(), $"carton-kernel-probe-{Guid.NewGuid():N}");
            Directory.CreateDirectory(probeDirectory);
            try
            {
                await ExtractArchiveToDirectoryAsync(package.TempFilePath, probeDirectory);
                var probeBinary = Directory.EnumerateFiles(probeDirectory, "sing-box*", SearchOption.AllDirectories)
                    .FirstOrDefault(path => !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
                if (probeBinary == null)
                {
                    return null;
                }

                if (!OperatingSystem.IsWindows())
                {
                    Process.Start("chmod", $"+x \"{probeBinary}\"")?.WaitForExit();
                }

                return await GetInstalledVersionAsync(probeBinary);
            }
            finally
            {
                TryDeleteDirectory(probeDirectory);
            }
        }
        catch
        {
            // Probe failures resolve to "unknown" - see the caller for why that never blocks.
            return null;
        }
    }

    private static bool IsOfficialPreReleaseMirror(DownloadMirror mirror)
        => mirror is DownloadMirror.GitHubPreRelease or DownloadMirror.GhProxyPreRelease;

    private static bool IsDirectGitHubMirror(DownloadMirror mirror)
        => mirror is DownloadMirror.GitHub or DownloadMirror.GitHubPreRelease;

    private static string BuildOfficialPackageUrl(string version, PlatformInfo platform)
    {
        var assetName = $"sing-box-{version.TrimStart('v')}-{platform.OS}-{platform.Arch}";
        var archiveExt = platform.OS == "windows" ? ".zip" : ".tar.gz";
        return $"{GitHubDownloadUrl}/{version}/{assetName}{archiveExt}";
    }

    private async Task<string?> GetLatestOfficialVersionAsync(bool wantPrerelease, bool preferDirectGitHub)
    {
        var platform = PlatformInfo.Current;
        var source = new GitHubAtomReleaseSource(_httpClient, GitHubReleasesAtomUrl);
        var release = await source.GetLatestReleaseAsync(
            wantPrerelease,
            (candidate, cancellationToken) => IsOfficialReleaseAvailableAsync(candidate.Tag, platform, preferDirectGitHub, cancellationToken),
            preferDirectGitHub);
        return release?.Tag;
    }

    private async Task<string?> GetLatestRef1ndVersionAsync(DownloadMirror mirror, bool preferDirectGitHub)
    {
        var wantPrerelease = mirror == DownloadMirror.Ref1ndTest;
        var platform = PlatformInfo.Current;
        var source = new GitHubAtomReleaseSource(_httpClient, Ref1ndReleasesAtomUrl);
        var release = await source.GetLatestReleaseAsync(
            wantPrerelease,
            (candidate, cancellationToken) => IsRef1ndReleaseAvailableAsync(candidate.Tag, platform, preferDirectGitHub, cancellationToken),
            preferDirectGitHub);
        return release?.Tag;
    }

    private async Task<string?> DownloadRef1ndPackageAsync(PlatformInfo platform, string tagName, DownloadMirror mirror, string channelLabel)
    {
        var preferDirectGitHub = IsDirectGitHubMirror(mirror);
        foreach (var candidate in GetRef1ndAssetCandidates(platform, tagName))
        {
            var tempExt = GetPackageExtension(candidate);
            var tempFile = Path.Combine(
                Path.GetTempPath(),
                BuildStablePackageTempFileName("sing-box-ref1nd", tagName, platform.OS, platform.Arch, tempExt, candidate));
            var downloadUrl = $"{Ref1ndDownloadUrl}/{tagName}/{candidate}";

            try
            {
                StatusChanged?.Invoke(this, $"Downloading ref1nd sing-box {tagName} ({channelLabel})...");
                await DownloadFileWithMirrorFallbackAsync(downloadUrl, tempFile, preferDirectGitHub);
                return tempFile;
            }
            catch
            {
                TryDeleteFile(tempFile);
            }
        }

        return null;
    }

    private static string[] GetRef1ndAssetCandidates(PlatformInfo platform, string tagName)
    {
        var preferV3 = SupportsX64V3();
        var preferredLinuxLibc = IsLikelyMuslLinux() ? "musl" : "glibc";
        var alternateLinuxLibc = preferredLinuxLibc == "glibc" ? "musl" : "glibc";
        var version = tagName.TrimStart('v');
        return (platform.OS, platform.Arch) switch
        {
            ("windows", "amd64") => preferV3
                ? [$"sing-box-{version}-windows-amd64v3.zip", $"sing-box-{version}-windows-amd64.zip"]
                : [$"sing-box-{version}-windows-amd64.zip", $"sing-box-{version}-windows-amd64v3.zip"],
            ("windows", "arm64") => [$"sing-box-{version}-windows-arm64.zip"],
            ("linux", "amd64") => BuildLinuxAssetCandidates(version, preferV3 ? "amd64v3" : "amd64", preferV3 ? "amd64" : "amd64v3", preferredLinuxLibc, alternateLinuxLibc),
            ("linux", "arm64") => BuildLinuxAssetCandidates(version, "arm64", null, preferredLinuxLibc, alternateLinuxLibc),
            ("darwin", "amd64") => preferV3
                ? [$"sing-box-{version}-darwin-amd64v3.tar.gz", $"sing-box-{version}-darwin-amd64.tar.gz"]
                : [$"sing-box-{version}-darwin-amd64.tar.gz", $"sing-box-{version}-darwin-amd64v3.tar.gz"],
            ("darwin", "arm64") => [$"sing-box-{version}-darwin-arm64.tar.gz"],
            _ => []
        };
    }

    private static string[] BuildLinuxAssetCandidates(string version, string primaryArch, string? fallbackArch, string preferredLibc, string alternateLibc)
    {
        var candidates = new List<string>
        {
            $"sing-box-{version}-linux-{primaryArch}-{preferredLibc}.tar.gz",
            $"sing-box-{version}-linux-{primaryArch}-purego.tar.gz",
            $"sing-box-{version}-linux-{primaryArch}-{alternateLibc}.tar.gz"
        };

        if (!string.IsNullOrWhiteSpace(fallbackArch))
        {
            candidates.Add($"sing-box-{version}-linux-{fallbackArch}-{preferredLibc}.tar.gz");
            candidates.Add($"sing-box-{version}-linux-{fallbackArch}-purego.tar.gz");
            candidates.Add($"sing-box-{version}-linux-{fallbackArch}-{alternateLibc}.tar.gz");
        }

        return candidates.ToArray();
    }

    private static bool IsLikelyMuslLinux()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return false;
        }

        return File.Exists("/etc/alpine-release") ||
               File.Exists("/lib/ld-musl-x86_64.so.1") ||
               File.Exists("/lib/ld-musl-aarch64.so.1");
    }

    private static bool SupportsX64V3()
        => Avx2.IsSupported && Bmi1.IsSupported && Bmi2.IsSupported && Fma.IsSupported && Lzcnt.IsSupported;

    private static string GetPackageExtension(string assetName)
    {
        if (assetName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return ".tar.gz";
        }

        return Path.GetExtension(assetName);
    }

    private static string BuildStablePackageTempFileName(
        string prefix,
        string version,
        string os,
        string arch,
        string extension,
        string? assetName = null)
    {
        var identity = string.IsNullOrWhiteSpace(assetName)
            ? $"{prefix}-{version}-{os}-{arch}"
            : $"{prefix}-{version}-{os}-{arch}-{Path.GetFileNameWithoutExtension(assetName)}";
        var safeIdentity = SanitizeFileName(identity);
        return $"{safeIdentity}{extension}";
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(ch => invalid.Contains(ch) ? '-' : ch).ToArray();
        return new string(chars);
    }

    private async Task<bool> IsOfficialReleaseAvailableAsync(
        string tag,
        PlatformInfo platform,
        bool preferDirectGitHub,
        CancellationToken cancellationToken)
    {
        var url = BuildOfficialPackageUrl(tag, platform);
        var outcome = await ProbePackageUrlAsync(url, preferDirectGitHub, cancellationToken).ConfigureAwait(false);
        if (outcome == AssetProbeOutcome.Unreachable)
        {
            throw new HttpRequestException("Kernel release assets are unreachable.");
        }

        return outcome == AssetProbeOutcome.Available;
    }

    private async Task<bool> IsRef1ndReleaseAvailableAsync(
        string tag,
        PlatformInfo platform,
        bool preferDirectGitHub,
        CancellationToken cancellationToken)
    {
        var candidates = GetRef1ndAssetCandidates(platform, tag);
        if (candidates.Length == 0)
        {
            return true;
        }

        var anyProbeReachable = false;
        foreach (var candidate in candidates)
        {
            var url = $"{Ref1ndDownloadUrl}/{tag}/{candidate}";
            var outcome = await ProbePackageUrlAsync(url, preferDirectGitHub, cancellationToken).ConfigureAwait(false);
            if (outcome == AssetProbeOutcome.Available)
            {
                return true;
            }

            if (outcome == AssetProbeOutcome.NotFound)
            {
                anyProbeReachable = true;
            }
        }

        if (!anyProbeReachable)
        {
            throw new HttpRequestException("Ref1nd kernel release assets are unreachable.");
        }

        return false;
    }

    private async Task<AssetProbeOutcome> ProbePackageUrlAsync(
        string originalUrl,
        bool preferDirectGitHub,
        CancellationToken cancellationToken)
    {
        var sawNotFound = false;

        foreach (var candidateUrl in GitHubMirrorHelper.BuildCandidateUrls(originalUrl, preferDirectGitHub))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(GitHubLookupTimeout);

                using var headRequest = new HttpRequestMessage(HttpMethod.Head, candidateUrl);
                var response = await _httpClient
                    .SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden or HttpStatusCode.NotImplemented)
                {
                    response.Dispose();
                    using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                    rangeRequest.Headers.Range = new RangeHeaderValue(0, 0);
                    response = await _httpClient
                        .SendAsync(rangeRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                        .ConfigureAwait(false);
                }

                using (response)
                {
                    if (response.IsSuccessStatusCode)
                    {
                        var mediaType = response.Content.Headers.ContentType?.MediaType;
                        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        return AssetProbeOutcome.Available;
                    }

                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        sawNotFound = true;
                        if (!GitHubMirrorHelper.IsMirrorUrl(candidateUrl) ||
                            response.Headers.Contains("x-github-request-id"))
                        {
                            return AssetProbeOutcome.NotFound;
                        }
                    }
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return sawNotFound ? AssetProbeOutcome.NotFound : AssetProbeOutcome.Unreachable;
    }

    private enum AssetProbeOutcome
    {
        Available,
        NotFound,
        Unreachable
    }

    /// <summary>
    /// Kills any running sing-box processes that match our managed binary path.
    /// </summary>
    private async Task KillRunningKernelAsync(bool deleteExisting = true)
    {
        try
        {
            var targetExe = _dataKernelPath;
            var processes = Process.GetProcessesByName("sing-box");
            foreach (var p in processes)
            {
                try
                {
                    if (string.Equals(p.MainModule?.FileName, targetExe, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill();
                        await p.WaitForExitAsync();
                    }
                }
                catch { }
            }

            if (deleteExisting && File.Exists(targetExe))
            {
                File.Delete(targetExe);
            }
        }
        catch { }
    }

    private async Task ExtractArchiveToDirectoryAsync(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        var platform = PlatformInfo.Current;

        if (platform.OS == "windows")
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var singBoxEntry = archive.Entries.FirstOrDefault(entry =>
                !string.IsNullOrWhiteSpace(entry.Name) &&
                entry.FullName.EndsWith("sing-box.exe", StringComparison.OrdinalIgnoreCase));

            if (singBoxEntry == null)
            {
                throw new FileNotFoundException("sing-box.exe was not found in the archive.");
            }

            var runtimeDirectory = GetArchiveEntryDirectory(singBoxEntry.FullName);
            var runtimeEntries = archive.Entries.Where(entry =>
                    !string.IsNullOrWhiteSpace(entry.Name) &&
                    string.Equals(GetArchiveEntryDirectory(entry.FullName), runtimeDirectory, StringComparison.OrdinalIgnoreCase) &&
                    IsWindowsRuntimeCompanion(entry.Name))
                .ToList();

            if (runtimeEntries.Count == 0)
            {
                throw new FileNotFoundException("No Windows runtime files were found in the archive.");
            }

            foreach (var entry in runtimeEntries)
            {
                entry.ExtractToFile(Path.Combine(destination, entry.Name), true);
            }

            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"carton-extract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "tar",
                    Arguments = $"-xzf \"{archivePath}\" -C \"{tempDir}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            process.Start();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"Failed to extract archive (tar exit code {process.ExitCode}).");
            }

            var singBoxFile = Directory.GetFiles(tempDir, "sing-box", SearchOption.AllDirectories).FirstOrDefault();
            if (singBoxFile == null)
            {
                throw new FileNotFoundException("sing-box was not found in the archive.");
            }

            var sourceDirectory = Path.GetDirectoryName(singBoxFile);
            var targetKernel = Path.Combine(destination, "sing-box");
            File.Copy(singBoxFile, targetKernel, true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(targetKernel, ExecutableFileMode);
            }

            if (!string.IsNullOrWhiteSpace(sourceDirectory))
            {
                foreach (var soFile in Directory.EnumerateFiles(sourceDirectory, "*.so*", SearchOption.TopDirectoryOnly))
                {
                    File.Copy(soFile, Path.Combine(destination, Path.GetFileName(soFile)), true);
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    internal async Task SwapStagedKernelAsync(
        string stagingDirectory,
        Action<string, string>? moveFile = null)
    {
        moveFile ??= static (source, destination) => File.Move(source, destination, overwrite: true);

        await KillRunningKernelAsync(deleteExisting: false);
        Directory.CreateDirectory(_dataBinDirectory);

        var rollbackDirectory = Path.Combine(_dataBinDirectory, $".rollback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rollbackDirectory);
        var movedToRollback = new List<(string BackupPath, string OriginalPath)>();
        var installedPaths = new List<string>();
        var swapSucceeded = false;
        var rollbackComplete = true;

        try
        {
            foreach (var existingPath in Directory.EnumerateFiles(_dataBinDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(existingPath);
                if (!IsManagedKernelRuntimeFileName(fileName))
                {
                    continue;
                }

                var backupPath = Path.Combine(rollbackDirectory, fileName);
                moveFile(existingPath, backupPath);
                movedToRollback.Add((backupPath, existingPath));
            }

            foreach (var stagedPath in Directory.EnumerateFiles(stagingDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(stagedPath);
                var destinationPath = Path.Combine(_dataBinDirectory, fileName);
                moveFile(stagedPath, destinationPath);
                installedPaths.Add(destinationPath);

                if (!OperatingSystem.IsWindows() &&
                    string.Equals(fileName, Path.GetFileName(_dataKernelPath), StringComparison.Ordinal))
                {
                    File.SetUnixFileMode(destinationPath, ExecutableFileMode);
                }
            }

            swapSucceeded = true;
        }
        catch
        {
            foreach (var installedPath in installedPaths)
            {
                TryDeleteFile(installedPath);
            }

            foreach (var (backupPath, originalPath) in movedToRollback)
            {
                try
                {
                    if (File.Exists(backupPath))
                    {
                        moveFile(backupPath, originalPath);
                    }
                }
                catch
                {
                    rollbackComplete = false;
                }

                if (File.Exists(backupPath))
                {
                    rollbackComplete = false;
                }
            }

            if (!rollbackComplete)
            {
                StatusChanged?.Invoke(this, $"Rollback incomplete; backup preserved at: {rollbackDirectory}");
            }

            throw;
        }
        finally
        {
            if (swapSucceeded || rollbackComplete)
            {
                TryDeleteDirectory(rollbackDirectory);
            }
        }
    }

    private async Task DownloadFileWithMirrorFallbackAsync(
        string originalUrl,
        string tempFile,
        bool preferDirectGitHub)
    {
        var candidates = GitHubMirrorHelper.BuildCandidateUrls(originalUrl, preferDirectGitHub);
        Exception? lastError = null;

        foreach (var candidateUrl in candidates)
        {
            TryDeleteFile(tempFile);
            TryDeleteFile(tempFile + ".download");
            try
            {
                await DownloadFileAsync(candidateUrl, tempFile).ConfigureAwait(false);
                TryDeleteFile(tempFile + ".download");
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                TryDeleteFile(tempFile);
                TryDeleteFile(tempFile + ".download");
            }
        }

        if (lastError != null)
        {
            throw lastError;
        }
    }

    private async Task DownloadFileAsync(string downloadUrl, string tempFile)
    {
        await _fileDownloader.DownloadFileAsync(
            downloadUrl,
            tempFile,
            new Progress<FileDownloadProgress>(progress =>
                DownloadProgressChanged?.Invoke(this, new DownloadProgress
                {
                    BytesReceived = progress.BytesReceived,
                    TotalBytes = progress.TotalBytes,
                    Status = "Downloading..."
                })));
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static bool IsManagedKernelRuntimeFileName(string fileName)
        => string.Equals(fileName, "sing-box", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(fileName, "sing-box.exe", StringComparison.OrdinalIgnoreCase) ||
           fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
           IsSharedLibraryFileName(fileName);

    private static bool IsSharedLibraryFileName(string fileName)
        => fileName.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
           fileName.Contains(".so.", StringComparison.OrdinalIgnoreCase);

    private static string GetArchiveEntryDirectory(string fullName)
    {
        var normalized = fullName.Replace('\\', '/').Trim('/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash >= 0 ? normalized[..lastSlash] : string.Empty;
    }

    private static bool IsWindowsRuntimeCompanion(string fileName)
        => fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
           fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private sealed record ActiveKernelCandidate(string Path, bool IsBuiltin);

    public async Task<bool> InstallCustomKernelAsync(string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                StatusChanged?.Invoke(this, "Selected file does not exist.");
                return false;
            }

            StatusChanged?.Invoke(this, "Installing custom kernel...");

            // Hard version gate: refuse custom kernels older than the minimum supported
            // version, before anything is replaced.
            var rawSourceVersion = await GetInstalledVersionAsync(sourcePath);
            if (!KernelVersionGuard.IsSupported(rawSourceVersion, allowUnknown: true))
            {
                var blocked = $"Install blocked: {KernelVersionGuard.BuildUnsupportedMessage(rawSourceVersion)}";
                StatusChanged?.Invoke(this, blocked);
                return false;
            }

            var sourceDirectory = Path.GetDirectoryName(sourcePath);
            var stagingDirectory = Path.Combine(_dataBinDirectory, $".staging-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDirectory);
            try
            {
                var stagedExecutable = Path.Combine(stagingDirectory, Path.GetFileName(_dataKernelPath));
                File.Copy(sourcePath, stagedExecutable, overwrite: true);

                CopyCustomKernelSidecarsToStaging(
                    sourceDirectory,
                    stagingDirectory,
                    OperatingSystem.IsWindows());

                await SwapStagedKernelAsync(stagingDirectory);
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }

            TryDeleteFile(_builtinKernelMarkerPath);
            await GetInstalledKernelInfoAsync();
            StatusChanged?.Invoke(this, "Successfully installed custom kernel");

            return true;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(this, $"Failed to install custom kernel: {ex.Message}");
            return false;
        }
    }

    internal static void CopyCustomKernelSidecarsToStaging(
        string? sourceDirectory,
        string stagingDirectory,
        bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return;
        }

        if (isWindows)
        {
            var sourceNaiveProxyRuntime = Path.Combine(sourceDirectory, WindowsNaiveProxyRuntimeDll);
            if (File.Exists(sourceNaiveProxyRuntime))
            {
                File.Copy(
                    sourceNaiveProxyRuntime,
                    Path.Combine(stagingDirectory, WindowsNaiveProxyRuntimeDll),
                    overwrite: true);
            }

            return;
        }

        // Always copy into the isolated staging directory even when sourceDirectory is
        // _dataBinDirectory itself, so SwapStagedKernelAsync does not drop existing .so files.
        foreach (var soFile in Directory.EnumerateFiles(sourceDirectory, LinuxNaiveProxyRuntimePattern, SearchOption.TopDirectoryOnly))
        {
            File.Copy(soFile, Path.Combine(stagingDirectory, Path.GetFileName(soFile)), overwrite: true);
        }
    }

    public async Task<bool> UninstallAsync()
    {
        try
        {
            var removedAny = false;
            if (File.Exists(_dataKernelPath))
            {
                File.Delete(_dataKernelPath);
                removedAny = true;
            }

            TryDeleteFile(_builtinKernelMarkerPath);

            if (Directory.Exists(_dataBinDirectory))
            {
                foreach (var filePath in Directory.EnumerateFiles(_dataBinDirectory, "*", SearchOption.TopDirectoryOnly))
                {
                    var fileName = Path.GetFileName(filePath);
                    if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                        !IsSharedLibraryFileName(fileName))
                    {
                        continue;
                    }

                    removedAny = true;
                    TryDeleteFile(filePath);
                }
            }

            await GetInstalledKernelInfoAsync();
            StatusChanged?.Invoke(this, removedAny ? "Kernel uninstalled" : "No extra kernel to uninstall");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> CheckKernelAsync()
    {
        var activeKernelPath = ResolveActiveKernel()?.Path;
        if (string.IsNullOrWhiteSpace(activeKernelPath) || !File.Exists(activeKernelPath))
        {
            return false;
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = activeKernelPath,
                    Arguments = "version",
                    WorkingDirectory = GetKernelWorkingDirectory(activeKernelPath),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                }
            };
            ApplyLinuxLibrarySearchPath(process.StartInfo, activeKernelPath);

            process.Start();
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
