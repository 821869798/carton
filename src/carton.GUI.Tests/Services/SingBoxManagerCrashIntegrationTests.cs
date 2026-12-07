using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using carton.Core.Models;
using carton.Core.Services;
using carton.Core.Services.SingBoxApi;
using carton.GUI.Models;
using carton.GUI.Services;
using DaemonLogLevel = Daemon.LogLevel;
using Xunit;

namespace carton.GUI.Tests.Services;

[Collection(SingBoxApiGlobalStateCollection.Name)]
public sealed class SingBoxManagerCrashIntegrationTests
{
    private static int GetUnusedLoopbackPort()
    {
        using var listener = new TcpListenerSingleton();
        return listener.Port;
    }

    private static (string WorkDir, string ConfigPath, string FakeBinaryPath, string TriggerPath) CreateTestWorkspace(
        bool immediateStartupCrash,
        string? immediateFatalLine = null)
    {
        var workDir = Path.Combine(
            Path.GetTempPath(),
            "carton-crash-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        var configPath = Path.Combine(workDir, "runtime.json");
        File.WriteAllText(
            configPath,
            """{"log":{"level":"info"},"inbounds":[],"outbounds":[]}""",
            new UTF8Encoding(false));

        var payloadPath = Path.Combine(workDir, "panic_payload.txt");
        var payloadBuilder = new StringBuilder();
        if (immediateStartupCrash)
        {
            payloadBuilder.AppendLine(
                immediateFatalLine ?? "FATAL[0000] start service: bind: address already in use");
        }
        else
        {
            payloadBuilder.AppendLine("panic: runtime error: invalid memory address or nil pointer dereference");
            payloadBuilder.AppendLine("[signal SIGSEGV: segmentation violation code=0x1 addr=0x0 pc=0x1234]");
            payloadBuilder.AppendLine();
            payloadBuilder.AppendLine("goroutine 42 [running]:");
            payloadBuilder.AppendLine("github.com/sagernet/sing-box/protocol/vless.(*Outbound).DialContext()");
            payloadBuilder.AppendLine("\t/build/protocol/vless/outbound.go:123 +0x45");
            for (var i = 0; i < 120; i++)
            {
                payloadBuilder.AppendLine($"goroutine {100 + i} [select]:");
                payloadBuilder.AppendLine($"\truntime/proc.go:{i}");
            }
        }
        File.WriteAllText(payloadPath, payloadBuilder.ToString(), new UTF8Encoding(false));

        var triggerPath = Path.Combine(workDir, "crash.trigger");
        string binaryPath;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            binaryPath = Path.Combine(workDir, "fake-sing-box.cmd");
            var script = immediateStartupCrash
                ? """
                  @echo off
                  if "%1"=="version" (
                    echo sing-box version 1.14.1
                    exit /b 0
                  )
                  type "%~dp0panic_payload.txt" 1>&2
                  exit /b 1
                  """
                : """
                  @echo off
                  if "%1"=="version" (
                    echo sing-box version 1.14.1
                    exit /b 0
                  )
                  echo INFO[0000] sing-box started 1>&2
                  :waitloop
                  if exist "%~dp0crash.trigger" goto docrash
                  ping -n 2 127.0.0.1 >nul
                  goto waitloop
                  :docrash
                  echo crash> "%~dp0crash.ack"
                  type "%~dp0panic_payload.txt" 1>&2
                  exit /b 2
                  """;
            File.WriteAllText(binaryPath, script, new UTF8Encoding(false));
        }
        else
        {
            binaryPath = Path.Combine(workDir, "fake-sing-box.sh");
            var script = immediateStartupCrash
                ? """
                  #!/bin/sh
                  if [ "$1" = "version" ]; then
                    echo "sing-box version 1.14.1"
                    exit 0
                  fi
                  dir=$(dirname "$0")
                  cat "$dir/panic_payload.txt" >&2
                  exit 1
                  """
                : """
                  #!/bin/sh
                  if [ "$1" = "version" ]; then
                    echo "sing-box version 1.14.1"
                    exit 0
                  fi
                  dir=$(dirname "$0")
                  echo "INFO[0000] sing-box started" >&2
                  while [ ! -f "$dir/crash.trigger" ]; do
                    sleep 0.1
                  done
                  touch "$dir/crash.ack"
                  cat "$dir/panic_payload.txt" >&2
                  exit 2
                  """;
            File.WriteAllText(binaryPath, script.Replace("\r\n", "\n"), new UTF8Encoding(false));
            File.SetUnixFileMode(
                binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return (workDir, configPath, binaryPath, triggerPath);
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                return;
            }
            catch
            {
                Thread.Sleep(50);
            }
        }
    }

    [Fact]
    public async Task RuntimeCrashWithCode2_AfterGrpcLogMonitorStopsStartupCapture_CapturesRealPanicStackAndWritesCrashFile()
    {
        var (workDir, configPath, fakeBinaryPath, triggerPath) = CreateTestWorkspace(immediateStartupCrash: false);
        var server = new MockSingBoxServer();
        server.AddLogMessage(
            DaemonLogLevel.Error,
            "ERROR connection: open connection to example.com:443 using outbound/direct[direct]: dial tcp 1.2.3.4:443: i/o timeout");
        server.AddLogMessage(
            DaemonLogLevel.Error,
            "ERROR connection: open connection to example.com:443 using outbound/vless[node]: i/o timeout");

        var (grpcPort, host) = MockSingBoxServer.Start(server);
        var unusedLocalApiPort = GetUnusedLoopbackPort();
        SingBoxManager? manager = null;

        try
        {
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.UpdateLocalApi("127.0.0.1", unusedLocalApiPort, MockSingBoxServer.Secret);
            HttpClientFactory.UpdateLocalNativeApi("127.0.0.1", grpcPort, MockSingBoxServer.Secret);

            manager = new SingBoxManager(fakeBinaryPath, workDir, unusedLocalApiPort);
            var logStore = new LogStore();
            var kernelLogs = new ConcurrentQueue<KernelLogEntry>();
            var managerLogs = new ConcurrentQueue<CartonLogEntry>();
            var timeoutLogReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errorStatusReached = new TaskCompletionSource<ServiceStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

            manager.LogReceived += (_, entry) =>
            {
                kernelLogs.Enqueue(entry);
                logStore.AddSingBoxLog(entry);
                if (entry.Message.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase))
                {
                    timeoutLogReceived.TrySetResult(true);
                }
            };
            manager.ManagerLogEntryReceived += (_, entry) =>
            {
                managerLogs.Enqueue(entry);
                logStore.AddLog(entry);
            };
            manager.StatusChanged += (_, status) =>
            {
                if (status == ServiceStatus.Error)
                {
                    errorStatusReached.TrySetResult(status);
                }
            };

            var started = await manager.StartAsync(configPath);
            Assert.True(started, $"StartAsync failed unexpectedly: {manager.State.ErrorMessage}");
            Assert.Equal(ServiceStatus.Running, manager.State.Status);

            // Wait until the gRPC SubscribeLog stream has delivered at least one message so
            // StartLogMonitorAsync has definitely called StopStartupLogCapture() and queued the
            // unrelated "i/o timeout" Error into _errorOutput.
            var gotTimeoutLog = await Task.WhenAny(timeoutLogReceived.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(timeoutLogReceived.Task, gotTimeoutLog);

            // Trigger the fake sing-box process to emit the Go panic + 120-line dump to stderr and exit with code 2.
            await File.WriteAllTextAsync(triggerPath, "crash", new UTF8Encoding(false));

            var errorCompleted = await Task.WhenAny(errorStatusReached.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.Same(errorStatusReached.Task, errorCompleted);

            Assert.Equal(ServiceStatus.Error, manager.State.Status);
            Assert.NotNull(manager.State.ErrorMessage);
            Assert.Contains("sing-box exited with code 2:", manager.State.ErrorMessage);
            Assert.Contains("panic: runtime error: invalid memory address or nil pointer dereference", manager.State.ErrorMessage);
            Assert.DoesNotContain("outbound/direct", manager.State.ErrorMessage);
            Assert.DoesNotContain("i/o timeout", manager.State.ErrorMessage);

            var fatalEntries = kernelLogs
                .Where(e => string.Equals(e.Level, "Fatal", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(KernelCrashCapture.MaxCrashBlockLines, fatalEntries.Count);
            Assert.Equal("panic: runtime error: invalid memory address or nil pointer dereference", fatalEntries[0].Message);
            Assert.Contains(fatalEntries, e => e.Message == "\t/build/protocol/vless/outbound.go:123 +0x45");

            var errorManagerEntry = Assert.Single(managerLogs, e => e.Level == CartonLogLevel.Error);
            Assert.Contains("sing-box exited with code 2:", errorManagerEntry.Message);
            Assert.Contains("Crash log saved to:", errorManagerEntry.Message);
            Assert.Contains("sing-box-crash.log", errorManagerEntry.Message);

            var storeRecords = new List<LogEntryRecord>();
            logStore.CopySnapshotTo(storeRecords);
            Assert.Contains(storeRecords, r =>
                r.Source == LogSource.SingBox &&
                r.Level == "Fatal" &&
                r.Message == "panic: runtime error: invalid memory address or nil pointer dereference");
            Assert.Contains(storeRecords, r =>
                r.Source == LogSource.SingBox &&
                r.Level == "Fatal" &&
                r.Message == "\t/build/protocol/vless/outbound.go:123 +0x45");
            Assert.Contains(storeRecords, r =>
                r.Source == LogSource.Carton &&
                r.Level == "Error" &&
                r.Message.Contains("sing-box-crash.log", StringComparison.Ordinal));

            var crashLogPath = Path.Combine(workDir, "logs", "sing-box-crash.log");
            Assert.True(File.Exists(crashLogPath), $"Expected crash log at {crashLogPath}");
            var crashFileText = await File.ReadAllTextAsync(crashLogPath);
            Assert.Contains("sing-box exited with code 2", crashFileText);
            Assert.Contains("panic: runtime error: invalid memory address or nil pointer dereference", crashFileText);
            Assert.Contains("/build/protocol/vless/outbound.go:123 +0x45", crashFileText);
        }
        finally
        {
            manager?.Dispose();
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.ClearLocalNativeApi();
            await host.StopAsync();
            await host.DisposeAsync();
            TryDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task StartupCrashBeforeApiReady_CapturesFatalStderrAndWritesCrashFile()
    {
        var (workDir, configPath, fakeBinaryPath, _) = CreateTestWorkspace(
            immediateStartupCrash: true,
            immediateFatalLine: "FATAL[0000] start service: bind: address already in use");
        var unusedLocalApiPort = GetUnusedLoopbackPort();
        var unusedNativeApiPort = GetUnusedLoopbackPort();
        SingBoxManager? manager = null;

        try
        {
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.UpdateLocalApi("127.0.0.1", unusedLocalApiPort, null);
            HttpClientFactory.UpdateLocalNativeApi("127.0.0.1", unusedNativeApiPort, null);

            manager = new SingBoxManager(fakeBinaryPath, workDir, unusedLocalApiPort);
            var kernelLogs = new ConcurrentQueue<KernelLogEntry>();
            manager.LogReceived += (_, entry) => kernelLogs.Enqueue(entry);

            var started = await manager.StartAsync(configPath);

            Assert.False(started);
            Assert.Equal(ServiceStatus.Error, manager.State.Status);
            Assert.NotNull(manager.State.ErrorMessage);
            Assert.Contains("sing-box exited with code 1:", manager.State.ErrorMessage);
            Assert.Contains("bind: address already in use", manager.State.ErrorMessage);

            Assert.Contains(kernelLogs, e =>
                string.Equals(e.Level, "Fatal", StringComparison.OrdinalIgnoreCase) &&
                e.Message.Contains("bind: address already in use", StringComparison.Ordinal));

            var crashLogPath = Path.Combine(workDir, "logs", "sing-box-crash.log");
            Assert.True(File.Exists(crashLogPath), $"Expected crash log at {crashLogPath}");
            var crashFileText = await File.ReadAllTextAsync(crashLogPath);
            Assert.Contains("sing-box exited with code 1", crashFileText);
            Assert.Contains("bind: address already in use", crashFileText);
        }
        finally
        {
            manager?.Dispose();
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.ClearLocalNativeApi();
            TryDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task StopAsync_DoesNotLogCancelledMonitorWarnings()
    {
        var (workDir, configPath, fakeBinaryPath, _) = CreateTestWorkspace(immediateStartupCrash: false);
        var server = new MockSingBoxServer();
        server.AddLogMessage(DaemonLogLevel.Info, "INFO[0000] sing-box started");

        var (grpcPort, host) = MockSingBoxServer.Start(server);
        var unusedLocalApiPort = GetUnusedLoopbackPort();
        SingBoxManager? manager = null;

        try
        {
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.UpdateLocalApi("127.0.0.1", unusedLocalApiPort, MockSingBoxServer.Secret);
            HttpClientFactory.UpdateLocalNativeApi("127.0.0.1", grpcPort, MockSingBoxServer.Secret);

            manager = new SingBoxManager(fakeBinaryPath, workDir, unusedLocalApiPort);
            var logReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var modeReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var managerLogs = new ConcurrentQueue<CartonLogEntry>();

            manager.LogReceived += (_, _) => logReceived.TrySetResult(true);
            manager.ModeChanged += (_, _) => modeReceived.TrySetResult(true);
            manager.ManagerLogEntryReceived += (_, entry) => managerLogs.Enqueue(entry);

            Assert.True(await manager.StartAsync(configPath), $"StartAsync failed: {manager.State.ErrorMessage}");
            Assert.Same(logReceived.Task, await Task.WhenAny(logReceived.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.Same(modeReceived.Task, await Task.WhenAny(modeReceived.Task, Task.Delay(TimeSpan.FromSeconds(10))));

            await manager.StopAsync();
            await Task.Delay(300);

            Assert.DoesNotContain(managerLogs, e =>
                e.Level == CartonLogLevel.Warn &&
                e.Message.Contains("monitor", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            manager?.Dispose();
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.ClearLocalNativeApi();
            await host.StopAsync();
            await host.DisposeAsync();
            TryDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task UnexpectedCrashWithSimultaneousGrpcDisconnect_SuppressesMonitorUnavailableFlood()
    {
        var (workDir, configPath, fakeBinaryPath, triggerPath) = CreateTestWorkspace(immediateStartupCrash: false);
        var server = new MockSingBoxServer();
        server.AddLogMessage(DaemonLogLevel.Info, "INFO[0000] sing-box started");

        var (grpcPort, host) = MockSingBoxServer.Start(server);
        var unusedLocalApiPort = GetUnusedLoopbackPort();
        SingBoxManager? manager = null;

        try
        {
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.UpdateLocalApi("127.0.0.1", unusedLocalApiPort, MockSingBoxServer.Secret);
            HttpClientFactory.UpdateLocalNativeApi("127.0.0.1", grpcPort, MockSingBoxServer.Secret);

            manager = new SingBoxManager(fakeBinaryPath, workDir, unusedLocalApiPort);
            var logReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var modeReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errorReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var managerLogs = new ConcurrentQueue<CartonLogEntry>();

            manager.LogReceived += (_, _) => logReceived.TrySetResult(true);
            manager.ModeChanged += (_, _) => modeReceived.TrySetResult(true);
            manager.ManagerLogEntryReceived += (_, entry) => managerLogs.Enqueue(entry);
            manager.StatusChanged += (_, status) =>
            {
                if (status == ServiceStatus.Error)
                {
                    errorReached.TrySetResult(true);
                }
            };

            Assert.True(await manager.StartAsync(configPath), $"StartAsync failed: {manager.State.ErrorMessage}");
            Assert.Same(logReceived.Task, await Task.WhenAny(logReceived.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.Same(modeReceived.Task, await Task.WhenAny(modeReceived.Task, Task.Delay(TimeSpan.FromSeconds(10))));

            // Tear down the gRPC server right as the child process begins its crash exit
            // (after leaving the wait loop) so all streams observe Unavailable concurrently
            // with Process.Exited, matching a real OS socket teardown on crash.
            var ackPath = Path.Combine(workDir, "crash.ack");
            await File.WriteAllTextAsync(triggerPath, "crash", new UTF8Encoding(false));
            var ackSw = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(ackPath) && ackSw.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(5);
            }
            Assert.True(File.Exists(ackPath), "fake sing-box did not reach crash block in time");
            using (var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            {
                try
                {
                    await host.StopAsync(stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }

            Assert.Same(errorReached.Task, await Task.WhenAny(errorReached.Task, Task.Delay(TimeSpan.FromSeconds(15))));
            await Task.Delay(300);

            Assert.Contains("panic: runtime error: invalid memory address or nil pointer dereference", manager.State.ErrorMessage);
            Assert.DoesNotContain(managerLogs, e =>
                e.Level == CartonLogLevel.Warn &&
                (e.Message.Contains("monitor RPC error", StringComparison.OrdinalIgnoreCase) ||
                 e.Message.Contains("Log monitor error", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            manager?.Dispose();
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.ClearLocalNativeApi();
            await host.DisposeAsync();
            TryDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task Monitors_StopOnTerminalUnauthenticatedFailure()
    {
        var (workDir, configPath, fakeBinaryPath, _) = CreateTestWorkspace(immediateStartupCrash: false);
        var server = new MockSingBoxServer { RequireSecret = true };
        var (grpcPort, host) = MockSingBoxServer.Start(server);
        var unusedLocalApiPort = GetUnusedLoopbackPort();
        SingBoxManager? manager = null;

        try
        {
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.UpdateLocalApi("127.0.0.1", unusedLocalApiPort, "wrong-secret");
            HttpClientFactory.UpdateLocalNativeApi("127.0.0.1", grpcPort, "wrong-secret");

            manager = new SingBoxManager(fakeBinaryPath, workDir, unusedLocalApiPort);
            var logTerminalSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var statusTerminalSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var managerLogs = new ConcurrentQueue<CartonLogEntry>();

            manager.ManagerLogEntryReceived += (_, entry) =>
            {
                managerLogs.Enqueue(entry);
                if (entry.Level == CartonLogLevel.Warn &&
                    entry.Message.Contains("Log monitor terminal error, stopping", StringComparison.Ordinal))
                {
                    logTerminalSeen.TrySetResult(true);
                }
                else if (entry.Level == CartonLogLevel.Warn &&
                         entry.Message.Contains("Status monitor terminal error, stopping", StringComparison.Ordinal))
                {
                    statusTerminalSeen.TrySetResult(true);
                }
            };

            Assert.True(await manager.StartAsync(configPath), $"StartAsync failed: {manager.State.ErrorMessage}");
            Assert.Same(logTerminalSeen.Task, await Task.WhenAny(logTerminalSeen.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.Same(statusTerminalSeen.Task, await Task.WhenAny(statusTerminalSeen.Task, Task.Delay(TimeSpan.FromSeconds(10))));

            await Task.Delay(300);

            Assert.Single(managerLogs, e =>
                e.Level == CartonLogLevel.Warn &&
                e.Message.Contains("Log monitor terminal error, stopping", StringComparison.Ordinal));
            Assert.Single(managerLogs, e =>
                e.Level == CartonLogLevel.Warn &&
                e.Message.Contains("Status monitor terminal error, stopping", StringComparison.Ordinal));
        }
        finally
        {
            manager?.Dispose();
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.ClearLocalNativeApi();
            await host.StopAsync();
            await host.DisposeAsync();
            TryDeleteDirectory(workDir);
        }
    }

    [Fact]
    public async Task ModeMonitor_ResetsConsecutiveFailuresAfterRecovery()
    {
        var (workDir, configPath, fakeBinaryPath, _) = CreateTestWorkspace(immediateStartupCrash: false);
        var server = new MockSingBoxServer();
        server.FailNextSubscribeClashMode(1);

        var (grpcPort, host) = MockSingBoxServer.Start(server);
        var unusedLocalApiPort = GetUnusedLoopbackPort();
        SingBoxManager? manager = null;

        try
        {
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.UpdateLocalApi("127.0.0.1", unusedLocalApiPort, MockSingBoxServer.Secret);
            HttpClientFactory.UpdateLocalNativeApi("127.0.0.1", grpcPort, MockSingBoxServer.Secret);

            manager = new SingBoxManager(fakeBinaryPath, workDir, unusedLocalApiPort);
            var firstWarn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondWarn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var modeRecovered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var modeWarnCount = 0;

            manager.ManagerLogEntryReceived += (_, entry) =>
            {
                if (entry.Level == CartonLogLevel.Warn &&
                    entry.Message.Contains("Outbound mode monitor RPC error:", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref modeWarnCount) == 1)
                    {
                        firstWarn.TrySetResult(true);
                    }
                    else
                    {
                        secondWarn.TrySetResult(true);
                    }
                }
            };
            manager.ModeChanged += (_, mode) =>
            {
                if (mode == "rule")
                {
                    modeRecovered.TrySetResult(true);
                }
            };

            Assert.True(await manager.StartAsync(configPath), $"StartAsync failed: {manager.State.ErrorMessage}");
            Assert.Same(firstWarn.Task, await Task.WhenAny(firstWarn.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.Same(modeRecovered.Task, await Task.WhenAny(modeRecovered.Task, Task.Delay(TimeSpan.FromSeconds(10))));

            server.FailActiveClashModeStream();
            Assert.Same(secondWarn.Task, await Task.WhenAny(secondWarn.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.Equal(2, Volatile.Read(ref modeWarnCount));
        }
        finally
        {
            manager?.Dispose();
            SingBoxApiClientFactory.Reset();
            HttpClientFactory.ClearLocalNativeApi();
            await host.StopAsync();
            await host.DisposeAsync();
            TryDeleteDirectory(workDir);
        }
    }
}
