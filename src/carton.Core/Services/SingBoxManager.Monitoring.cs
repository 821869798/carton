using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Grpc.Core;
using carton.Core.Models;
using carton.Core.Utilities;

namespace carton.Core.Services;

public partial class SingBoxManager
{
    public long? GetRunningProcessMemoryBytes()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Refresh();
                return _process.WorkingSet64;
            }

            if (_elevatedPid.HasValue && _elevatedPid.Value > 0)
            {
                using var process = Process.GetProcessById(_elevatedPid.Value);
                process.Refresh();
                return process.WorkingSet64;
            }
        }
        catch
        {
        }

        return null;
    }

    private void EnsureRuntimeMonitorsRunning()
    {
        var replacingCanceledMonitors = _monitorCancellation?.IsCancellationRequested == true;
        var cancellationToken = EnsureRuntimeMonitorCancellationToken();
        if (replacingCanceledMonitors || _logMonitorTask is not { IsCompleted: false })
        {
            _logMonitorTask = Task.Run(() => StartLogMonitorAsync(cancellationToken));
        }

        if (replacingCanceledMonitors || _statusMonitorTask is not { IsCompleted: false })
        {
            _statusMonitorTask = Task.Run(() => StartStatusMonitorAsync(cancellationToken));
        }

        if (replacingCanceledMonitors ||
            _connectionsMonitorTask is not { IsCompleted: false } ||
            _groupsMonitorTask is not { IsCompleted: false } ||
            _modeMonitorTask is not { IsCompleted: false })
        {
            StartStreamingMonitors();
        }
    }

    private CancellationToken EnsureRuntimeMonitorCancellationToken()
    {
        if (_monitorCancellation is { IsCancellationRequested: false } current)
        {
            return current.Token;
        }

        _monitorCancellation = new CancellationTokenSource();
        return _monitorCancellation.Token;
    }

    private static readonly TimeSpan MonitorDisconnectGraceDelay = TimeSpan.FromMilliseconds(150);

    private bool IsMonitorSessionEnding(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested ||
            _disposed ||
            _state.Status != ServiceStatus.Running)
        {
            return true;
        }

        var process = _process;
        if (process != null)
        {
            try
            {
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> ShouldSuppressMonitorDisconnectWarningAsync(
        StatusCode statusCode,
        int previousConsecutiveFailures,
        CancellationToken cancellationToken)
    {
        if (IsMonitorSessionEnding(cancellationToken))
        {
            return true;
        }

        if (previousConsecutiveFailures == 0 && statusCode == StatusCode.Unavailable)
        {
            await DelaySafelyAsync(MonitorDisconnectGraceDelay, cancellationToken).ConfigureAwait(false);
            return IsMonitorSessionEnding(cancellationToken);
        }

        return false;
    }

    private void CancelRuntimeMonitors()
    {
        try
        {
            _monitorCancellation?.Cancel();
        }
        catch
        {
        }

        StopConnectionsMonitor();
    }

    private async Task StartLogMonitorAsync(CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        // Snapshot as the FALLBACK only: every (re)subscribe first asks the kernel
        // for its CURRENT level via GetDefaultLogLevel, so the threshold tracks the
        // live instance instead of the config file that launched it (the daemon
        // answers from the running factory and honors reloads the manager never
        // observed; the gRPC log channel itself is unfiltered, all levels).
        var fallbackLevel = _logMonitorLevel;
        LogDebug($"Log monitor starting (fallback level: {fallbackLevel})");

        while (_state.Status == ServiceStatus.Running && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var apiClient = CreateApiClient();

                // Ask the kernel for its live level on every (re)subscribe: the
                // config snapshot only covers launch time, while this handles
                // reloads and any out-of-band level changes. On failure keep the
                // last known value (never block the log stream on the query).
                var runtimeLevel = await apiClient.GetRuntimeLogLevelAsync().ConfigureAwait(false);
                if (runtimeLevel is { } liveLevel)
                {
                    fallbackLevel = MapDaemonLevelToConfigName(liveLevel);
                    _logMonitorLevel = fallbackLevel;
                    LogDebug($"Log monitor threshold aligned to live kernel level: {fallbackLevel}");
                }

                var monitorLevel = fallbackLevel;
                EventHandler? resetHandler = null;
                resetHandler = (_, _) =>
                {
                    // Kernel reset its log buffer (reload/restart replay): drop buffered
                    // diagnostics so the history replay below is not duplicated. The
                    // next loop iteration re-queries the live level after this stream
                    // ends; the official dashboard refetches GetDefaultLogLevel on reset
                    // the same way.
                    ClearKernelErrorOutput();
                    KernelLogsReset?.Invoke(this, EventArgs.Empty);
                };
                apiClient.LogsReset += resetHandler;
                try
                {
                    await foreach (var entry in apiClient.SubscribeLogsAsync(monitorLevel, cancellationToken))
                    {
                        if (_state.Status != ServiceStatus.Running)
                        {
                            break;
                        }

                        StopStartupLogCapture();
                        consecutiveFailures = 0;
                        LogKernel(entry);
                    }
                }
                finally
                {
                    apiClient.LogsReset -= resetHandler;
                }

                if (_state.Status == ServiceStatus.Running)
                {
                    await DelaySafelyAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (RpcException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (RpcException e)
            {
                if (IsTerminalRpcFailure(e.StatusCode))
                {
                    LogWarn($"Log monitor terminal error, stopping: {e.StatusCode} {e.Message}");
                    break;
                }

                if (await ShouldSuppressMonitorDisconnectWarningAsync(e.StatusCode, consecutiveFailures, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                consecutiveFailures++;
                if (consecutiveFailures == 1 || consecutiveFailures % 10 == 0)
                {
                    LogWarn($"Log monitor RPC error: {e.StatusCode} {e.Message}");
                }

                await DelaySafelyAsync(TimeSpan.FromSeconds(Math.Min(5, consecutiveFailures)), cancellationToken);
            }
            catch (Exception e)
            {
                if (IsMonitorSessionEnding(cancellationToken))
                {
                    break;
                }

                consecutiveFailures++;
                if (consecutiveFailures == 1 || consecutiveFailures % 10 == 0)
                {
                    LogWarn($"Log monitor error: {e.Message}");
                }

                await DelaySafelyAsync(TimeSpan.FromSeconds(Math.Min(5, Math.Max(1, consecutiveFailures))), cancellationToken);
            }
        }
    }

    /// <summary>
    /// Single multiplexed SubscribeStatus stream feeding both traffic and memory
    /// updates. Totals come from the kernel's uplinkTotal/downlinkTotal counters
    /// (exact even across monitor reconnects); the client-side accumulation is only
    /// a fallback for kernels that do not report traffic availability.
    /// </summary>
    private async Task StartStatusMonitorAsync(CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        var fallbackTotalUplink = 0L;
        var fallbackTotalDownlink = 0L;

        while (_state.Status == ServiceStatus.Running && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var apiClient = CreateApiClient();
                await foreach (var status in apiClient.SubscribeAggregatedStatusAsync(cancellationToken))
                {
                    if (_state.Status != ServiceStatus.Running)
                    {
                        break;
                    }

                    consecutiveFailures = 0;
                    _state.UploadSpeed = status.Uplink;
                    _state.DownloadSpeed = status.Downlink;
                    _state.Goroutines = status.Goroutines;
                    _state.ConnectionsIn = status.ConnectionsIn;
                    _state.ConnectionsOut = status.ConnectionsOut;
                    if (status.TrafficAvailable)
                    {
                        _state.TotalUpload = status.UplinkTotal;
                        _state.TotalDownload = status.DownlinkTotal;
                    }
                    else
                    {
                        // No kernel-tracked totals: accumulate per-interval deltas locally.
                        fallbackTotalUplink += status.Uplink;
                        fallbackTotalDownlink += status.Downlink;
                        _state.TotalUpload = fallbackTotalUplink;
                        _state.TotalDownload = fallbackTotalDownlink;
                    }

                    TrafficUpdated?.Invoke(this, new TrafficInfo
                    {
                        Uplink = status.Uplink,
                        Downlink = status.Downlink,
                        Goroutines = status.Goroutines,
                        ConnectionsIn = status.ConnectionsIn,
                        ConnectionsOut = status.ConnectionsOut
                    });

                    if (_state.MemoryInUse != (long)status.Memory)
                    {
                        // Only fire on actual changes; a constant memory read stays quiet.
                        _state.MemoryInUse = (long)status.Memory;
                        MemoryUpdated?.Invoke(this, (long)status.Memory);
                    }
                }

                if (_state.Status == ServiceStatus.Running)
                {
                    await DelaySafelyAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (RpcException) when (cancellationToken.IsCancellationRequested)
            {
                // Deliberate stop/restart: the monitors are being torn down, the
                // cancelled streams are expected and are not user-facing failures.
                break;
            }
            catch (RpcException e)
            {
                if (IsTerminalRpcFailure(e.StatusCode))
                {
                    LogWarn($"Status monitor terminal error, stopping: {e.StatusCode} {e.Message}");
                    break;
                }

                if (_process == null &&
                    _state.Status == ServiceStatus.Running &&
                    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                    !string.IsNullOrWhiteSpace(_windowsElevatedHelperToken) &&
                    await TryHandleWindowsElevatedRuntimeExitAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                if (await ShouldSuppressMonitorDisconnectWarningAsync(e.StatusCode, consecutiveFailures, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                consecutiveFailures++;
                if (consecutiveFailures == 1 || consecutiveFailures % 10 == 0)
                {
                    LogWarn($"Status monitor RPC error: {e.StatusCode} {e.Message}");
                }

                await DelaySafelyAsync(TimeSpan.FromSeconds(Math.Min(5, consecutiveFailures)), cancellationToken);
            }
            catch (Exception e)
            {
                if (IsMonitorSessionEnding(cancellationToken))
                {
                    break;
                }

                consecutiveFailures++;
                if (consecutiveFailures == 1 || consecutiveFailures % 10 == 0)
                {
                    LogWarn($"Status monitor error: {e.Message}");
                }

                await DelaySafelyAsync(TimeSpan.FromSeconds(Math.Min(5, Math.Max(1, consecutiveFailures))), cancellationToken);
            }
        }
    }

    private async Task<bool> TryHandleWindowsElevatedRuntimeExitAsync(CancellationToken cancellationToken)
    {
        var expectedSession = Volatile.Read(ref _startupLogCaptureSession);
        var expectedPid = _elevatedPid;

        try
        {
            var helperStatus = await TryGetWindowsHelperProcessStatusAsync(includeStartupLogs: false)
                .ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested ||
                _disposed ||
                _state.Status != ServiceStatus.Running ||
                Volatile.Read(ref _startupLogCaptureSession) != expectedSession)
            {
                return true;
            }

            if (!ShouldReportElevatedRuntimeExit(
                    cancellationToken.IsCancellationRequested,
                    _disposed,
                    _state.Status,
                    expectedSession,
                    Volatile.Read(ref _startupLogCaptureSession),
                    expectedPid,
                    _elevatedPid,
                    helperStatus))
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _elevatedRuntimeExitReported, 1, 0) != 0)
            {
                return true;
            }

            var exitCode = helperStatus!.ExitCode ?? -1;
            var diagnostics = KernelCrashCapture.BuildExitDiagnosticsFromText(exitCode, helperStatus.Error);
            CancelRuntimeMonitors();
            ReportUnexpectedKernelExit(exitCode, diagnostics);
            return true;
        }
        catch (Exception ex)
        {
            LogWarn($"Failed to query Windows elevated helper after RPC disconnect: {ex.Message}");
            return false;
        }
    }

    internal static bool ShouldReportElevatedRuntimeExit(
        bool isCanceled,
        bool isDisposed,
        ServiceStatus currentStatus,
        int expectedSession,
        int currentSession,
        int? expectedPid,
        int? currentPid,
        WindowsHelperProcessStatusResponse? helperStatus)
    {
        if (isCanceled ||
            isDisposed ||
            currentStatus != ServiceStatus.Running ||
            currentSession != expectedSession ||
            currentPid != expectedPid)
        {
            return false;
        }

        if (helperStatus is not { HasProcess: true, IsRunning: false })
        {
            return false;
        }

        if (expectedPid.HasValue && helperStatus.Pid != expectedPid.Value)
        {
            return false;
        }

        return true;
    }

    private string ReadLogMonitorLevel(string configPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(configPath));
            if (document.RootElement.TryGetProperty("log", out var logElement) &&
                logElement.ValueKind == JsonValueKind.Object &&
                logElement.TryGetProperty("level", out var levelElement) &&
                levelElement.ValueKind == JsonValueKind.String)
            {
                return SingBoxLogLevelHelper.Normalize(levelElement.GetString());
            }
        }
        catch (Exception ex)
        {
            LogWarn($"Failed to inspect config log level: {ex.Message}");
        }

        return LogMonitorFallbackLevel;
    }

    /// <summary>
    /// Maps the daemon's protobuf LogLevel enum (PANIC=0 ... TRACE=6, ascending
    /// verbosity) to the config-level name the log subscription understands.
    /// The daemon's live level comes from GetDefaultLogLevel; unmapped values fall
    /// back to the constant fallback level ("info"), matching the config reader.
    /// </summary>
    private static string MapDaemonLevelToConfigName(Daemon.LogLevel level)
    {
        return level switch
        {
            Daemon.LogLevel.Panic => "panic",
            Daemon.LogLevel.Fatal => "fatal",
            Daemon.LogLevel.Error => "error",
            Daemon.LogLevel.Warn => "warn",
            Daemon.LogLevel.Info => "info",
            Daemon.LogLevel.Debug => "debug",
            Daemon.LogLevel.Trace => "trace",
            _ => LogMonitorFallbackLevel
        };
    }
}
