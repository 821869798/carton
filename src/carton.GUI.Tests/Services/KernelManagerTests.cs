using System.IO.Compression;
using System.Reflection;
using carton.Core.Models;
using carton.Core.Services;
using Xunit;

namespace carton.GUI.Tests.Services;

public sealed class KernelManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"carton-kernel-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Leftover temp files must not fail the test run.
        }
    }

    [Theory]
    [InlineData("sing-box version 1.14.0", "1.14.0")]
    [InlineData("sing-box reF1nd 1.14.0", "1.14.0")]
    [InlineData("sing-box version 1.14.0-re", "1.14.0-re")]
    [InlineData("sing-box version 1.13.13-reF1nd", "1.13.13-reF1nd")]
    [InlineData("sing-box version 1.14.0-alpha.31-reF1nd", "1.14.0-alpha.31-reF1nd")]
    [InlineData("reF1nd sing-box 1.13.9", "1.13.9")]
    public void ParseInstalledVersion_ExtractsSemanticVersion(string output, string expected)
    {
        var method = typeof(KernelManager).GetMethod(
            "ParseInstalledVersion",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var actual = method.Invoke(null, [new[] { output }]);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task EnsureWritableKernelAsync_PromotesBundledKernelIntoDataDirectory()
    {
        var kernel = CreateManager();
        await File.WriteAllTextAsync(kernel.BuiltinPath, "bundled-v1");

        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        Assert.Equal("bundled-v1", await File.ReadAllTextAsync(kernel.DataPath));
        Assert.Equal(kernel.DataPath, kernel.Manager.KernelPath);
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(kernel.DataPath).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [Fact]
    public async Task EnsureWritableKernelAsync_LeavesAKernelTheUserInstalledAlone()
    {
        var kernel = CreateManager();
        await File.WriteAllTextAsync(kernel.BuiltinPath, "bundled-v1");
        await File.WriteAllTextAsync(kernel.DataPath, "user-installed");

        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        Assert.Equal("user-installed", await File.ReadAllTextAsync(kernel.DataPath));
    }

    [Fact]
    public async Task EnsureWritableKernelAsync_RefreshesThePromotedCopyAfterAnAppUpdate()
    {
        var kernel = CreateManager();
        await File.WriteAllTextAsync(kernel.BuiltinPath, "bundled-v1");
        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        await File.WriteAllTextAsync(kernel.BuiltinPath, "bundled-v2-is-longer");
        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        Assert.Equal("bundled-v2-is-longer", await File.ReadAllTextAsync(kernel.DataPath));
    }

    [Fact]
    public async Task EnsureWritableKernelAsync_KeepsThePromotedCopyWhenTheBundledKernelIsUnchanged()
    {
        var kernel = CreateManager();
        await File.WriteAllTextAsync(kernel.BuiltinPath, "bundled-v1");
        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        // Stands in for the copy that was chowned to root and given the setuid bit: a second
        // call must not throw that authorization away.
        await File.WriteAllTextAsync(kernel.DataPath, "authorized-copy");
        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        Assert.Equal("authorized-copy", await File.ReadAllTextAsync(kernel.DataPath));
    }

    [Fact]
    public async Task EnsureWritableKernelAsync_KeepsACustomKernelInstalledAfterAPromotion()
    {
        var kernel = CreateManager();
        await File.WriteAllTextAsync(kernel.BuiltinPath, "bundled-v1");
        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        var customKernelPath = Path.Combine(_root, $"custom{PlatformInfo.Current.Suffix}");
        await File.WriteAllTextAsync(customKernelPath, "custom-kernel");
        Assert.True(await kernel.Manager.InstallCustomKernelAsync(customKernelPath));

        // An app update must not silently take the kernel the user picked back out.
        await File.WriteAllTextAsync(kernel.BuiltinPath, "bundled-v2-is-longer");
        Assert.True(await kernel.Manager.EnsureWritableKernelAsync());

        Assert.Equal("custom-kernel", await File.ReadAllTextAsync(kernel.DataPath));
    }

    [Fact]
    public async Task EnsureWritableKernelAsync_FailsWhenNoKernelIsAvailable()
    {
        var kernel = CreateManager();

        Assert.False(await kernel.Manager.EnsureWritableKernelAsync());
    }

    [Fact]
    public async Task InstallPackageAsync_WhenCorruptZipFails_PreservesExistingKernelAndSidecars()
    {
        var kernel = CreateManager();
        var binDir = Path.GetDirectoryName(kernel.DataPath)!;
        Directory.CreateDirectory(binDir);
        var dllPath = Path.Combine(binDir, "libcronet.dll");
        await File.WriteAllTextAsync(kernel.DataPath, "existing-kernel");
        await File.WriteAllTextAsync(dllPath, "existing-dll");

        var corruptZipPath = Path.Combine(_root, "corrupt.zip");
        await File.WriteAllTextAsync(corruptZipPath, "not-a-valid-zip");

        var package = new KernelPackageDownloadResult
        {
            TempFilePath = corruptZipPath,
            VersionLabel = "v1.14.1",
            SourceChannel = KernelInstallChannel.Official
        };

        var installed = await kernel.Manager.InstallPackageAsync(package);

        Assert.False(installed);
        Assert.True(File.Exists(kernel.DataPath));
        Assert.Equal("existing-kernel", await File.ReadAllTextAsync(kernel.DataPath));
        Assert.True(File.Exists(dllPath));
        Assert.Equal("existing-dll", await File.ReadAllTextAsync(dllPath));
    }

    [Fact]
    public async Task InstallPackageAsync_WhenProbeRunsOnArchive_DoesNotDeleteExistingKernelBeforeDecision()
    {
        var kernel = CreateManager();
        var binDir = Path.GetDirectoryName(kernel.DataPath)!;
        Directory.CreateDirectory(binDir);
        var dllPath = Path.Combine(binDir, "libcronet.dll");
        await File.WriteAllTextAsync(kernel.DataPath, "existing-kernel");
        await File.WriteAllTextAsync(dllPath, "existing-dll");

        var zipPath = Path.Combine(_root, "candidate.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var exeEntry = archive.CreateEntry("sing-box-1.13.9/sing-box.exe");
            using (var writer = new StreamWriter(exeEntry.Open()))
            {
                await writer.WriteAsync("candidate-exe");
            }

            var dllEntry = archive.CreateEntry("sing-box-1.13.9/libcronet.dll");
            using (var writer = new StreamWriter(dllEntry.Open()))
            {
                await writer.WriteAsync("candidate-dll");
            }
        }

        var package = new KernelPackageDownloadResult
        {
            TempFilePath = zipPath,
            VersionLabel = "v1.13.9",
            SourceChannel = KernelInstallChannel.Official
        };

        var probeMethod = typeof(KernelManager).GetMethod(
            "TryProbePackageVersionAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(probeMethod);

        var probeTask = (Task<string?>)probeMethod.Invoke(kernel.Manager, [package])!;
        await probeTask;

        Assert.True(File.Exists(kernel.DataPath));
        Assert.Equal("existing-kernel", await File.ReadAllTextAsync(kernel.DataPath));
        Assert.True(File.Exists(dllPath));
        Assert.Equal("existing-dll", await File.ReadAllTextAsync(dllPath));
    }

    [Fact]
    public async Task InstallCustomKernelAsync_WithoutSidecarDll_RemovesStaleLibcronetDll()
    {
        var kernel = CreateManager();
        var binDir = Path.GetDirectoryName(kernel.DataPath)!;
        Directory.CreateDirectory(binDir);
        var dllPath = Path.Combine(binDir, "libcronet.dll");
        await File.WriteAllTextAsync(kernel.DataPath, "existing-kernel");
        await File.WriteAllTextAsync(dllPath, "stale-dll");

        var customDir = Path.Combine(_root, "custom-dir");
        Directory.CreateDirectory(customDir);
        var customKernelPath = Path.Combine(customDir, $"custom{PlatformInfo.Current.Suffix}");
        await File.WriteAllTextAsync(customKernelPath, "custom-kernel");

        Assert.True(await kernel.Manager.InstallCustomKernelAsync(customKernelPath));

        Assert.Equal("custom-kernel", await File.ReadAllTextAsync(kernel.DataPath));
        if (OperatingSystem.IsWindows())
        {
            Assert.False(File.Exists(dllPath));
        }
    }

    [Fact]
    public async Task UninstallAsync_RemovesLinuxSoSidecarsAndDlls()
    {
        var kernel = CreateManager();
        var binDir = Path.GetDirectoryName(kernel.DataPath)!;
        Directory.CreateDirectory(binDir);
        var dllPath = Path.Combine(binDir, "libcronet.dll");
        var soPath = Path.Combine(binDir, "libcronet.so.1");
        await File.WriteAllTextAsync(kernel.DataPath, "existing-kernel");
        await File.WriteAllTextAsync(dllPath, "existing-dll");
        await File.WriteAllTextAsync(soPath, "existing-so");

        Assert.True(await kernel.Manager.UninstallAsync());

        Assert.False(File.Exists(kernel.DataPath));
        Assert.False(File.Exists(dllPath));
        Assert.False(File.Exists(soPath));
    }

    [Fact]
    public async Task SwapStagedKernelAsync_WhenRollbackRestoreFails_PreservesRollbackDirectoryAndReportsStatus()
    {
        var kernel = CreateManager();
        var binDir = Path.GetDirectoryName(kernel.DataPath)!;
        Directory.CreateDirectory(binDir);
        var dllPath = Path.Combine(binDir, "libcronet.dll");
        await File.WriteAllTextAsync(kernel.DataPath, "existing-kernel");
        await File.WriteAllTextAsync(dllPath, "existing-dll");

        var stagingDir = Path.Combine(_root, "staging");
        Directory.CreateDirectory(stagingDir);
        var stagedKernel = Path.Combine(stagingDir, Path.GetFileName(kernel.DataPath));
        await File.WriteAllTextAsync(stagedKernel, "new-kernel");

        var statuses = new List<string>();
        kernel.Manager.StatusChanged += (_, message) => statuses.Add(message);

        await Assert.ThrowsAsync<IOException>(() =>
            kernel.Manager.SwapStagedKernelAsync(stagingDir, (src, dst) =>
            {
                // Fail moving the staged kernel into binDir.
                if (string.Equals(src, stagedKernel, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("simulated swap failure");
                }

                // Fail restoring libcronet.dll during rollback.
                if (string.Equals(dst, dllPath, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("simulated restore failure");
                }

                File.Move(src, dst, overwrite: true);
            }));

        Assert.Equal("existing-kernel", await File.ReadAllTextAsync(kernel.DataPath));
        var rollbackDirs = Directory.GetDirectories(binDir, ".rollback-*");
        var preservedDir = Assert.Single(rollbackDirs);
        var preservedDll = Path.Combine(preservedDir, "libcronet.dll");
        Assert.True(File.Exists(preservedDll));
        Assert.Equal("existing-dll", await File.ReadAllTextAsync(preservedDll));
        Assert.Contains(statuses, s => s.Contains(preservedDir, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CopyCustomKernelSidecarsToStaging_OnLinuxSameDirectory_PreservesLibcronetSo()
    {
        var kernel = CreateManager();
        var binDir = Path.GetDirectoryName(kernel.DataPath)!;
        Directory.CreateDirectory(binDir);
        var soPath = Path.Combine(binDir, "libcronet.so.1");
        await File.WriteAllTextAsync(kernel.DataPath, "existing-kernel");
        await File.WriteAllTextAsync(soPath, "existing-so");

        var stagingDir = Path.Combine(binDir, ".staging-linux-test");
        Directory.CreateDirectory(stagingDir);
        await File.WriteAllTextAsync(Path.Combine(stagingDir, Path.GetFileName(kernel.DataPath)), "new-kernel");

        KernelManager.CopyCustomKernelSidecarsToStaging(binDir, stagingDir, isWindows: false);

        var stagedSo = Path.Combine(stagingDir, "libcronet.so.1");
        Assert.True(File.Exists(stagedSo));
        Assert.Equal("existing-so", await File.ReadAllTextAsync(stagedSo));

        await kernel.Manager.SwapStagedKernelAsync(stagingDir);
        Assert.True(File.Exists(soPath));
        Assert.Equal("existing-so", await File.ReadAllTextAsync(soPath));
    }

    /// <summary>
    /// Builds a manager whose bundled kernel lives in a temporary directory instead of next to
    /// the test host, which is what <see cref="AppContext.BaseDirectory"/> would resolve to.
    /// </summary>
    private ManagedKernel CreateManager()
    {
        var fileName = $"sing-box{PlatformInfo.Current.Suffix}";
        var builtinDirectory = Path.Combine(_root, "app");
        var dataDirectory = Path.Combine(_root, "data");
        Directory.CreateDirectory(builtinDirectory);

        var manager = new KernelManager(dataDirectory);
        var builtinPath = Path.Combine(builtinDirectory, fileName);
        typeof(KernelManager)
            .GetField("_builtinKernelPath", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(manager, builtinPath);

        return new ManagedKernel(manager, Path.Combine(dataDirectory, "bin", fileName), builtinPath);
    }

    private sealed record ManagedKernel(KernelManager Manager, string DataPath, string BuiltinPath);
}
