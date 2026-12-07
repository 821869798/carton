using carton.Core.Models;
using carton.Core.Services;
using Xunit;

namespace carton.GUI.Tests.Services;

public sealed class KernelCrashCaptureTests
{
    [Fact]
    public void BuildExitDiagnostics_LatchesPanicHeaderAgainstTrailingGoroutineDumpAndIgnoresFallbackErrors()
    {
        var capture = new KernelCrashCapture();
        capture.RecordStderrLine("panic: runtime error: invalid memory address or nil pointer dereference");
        capture.RecordStderrLine("[signal SIGSEGV: segmentation violation code=0x1 addr=0x0 pc=0x1234]");
        capture.RecordStderrLine("");
        capture.RecordStderrLine("goroutine 42 [running]:");
        capture.RecordStderrLine("github.com/sagernet/sing-box/protocol/vless.(*Outbound).DialContext()");
        capture.RecordStderrLine("\t/build/protocol/vless/outbound.go:123 +0x45");

        for (var i = 0; i < 200; i++)
        {
            capture.RecordStderrLine($"goroutine {100 + i} [select]:");
            capture.RecordStderrLine($"\truntime/proc.go:{i}");
        }

        var fallbackErrors = new[]
        {
            "ERROR connection: open connection to example.com:443 using outbound/direct[direct]: dial tcp 1.2.3.4:443: i/o timeout",
            "ERROR connection: open connection to example.com:443 using outbound/vless[node]: i/o timeout"
        };

        var diagnostics = capture.BuildExitDiagnostics(2, fallbackErrors);

        Assert.True(diagnostics.HasCrashTrace);
        Assert.Equal(KernelCrashCapture.MaxCrashBlockLines, diagnostics.CrashLogLines.Count);
        Assert.StartsWith("panic: runtime error: invalid memory address or nil pointer dereference", diagnostics.CrashLogLines[0]);
        Assert.Equal("\t/build/protocol/vless/outbound.go:123 +0x45", diagnostics.CrashLogLines[4]);
        Assert.Contains("sing-box exited with code 2:", diagnostics.SummaryMessage);
        Assert.Contains("panic: runtime error: invalid memory address or nil pointer dereference", diagnostics.SummaryMessage);
        Assert.DoesNotContain("outbound/direct", diagnostics.SummaryMessage);
        Assert.True(diagnostics.SummaryMessage.Length < 1400);
    }

    [Fact]
    public void BuildExitDiagnostics_LatchesFatalErrorAndLibcronetFatalAndStripsAnsi()
    {
        var goCapture = new KernelCrashCapture();
        goCapture.RecordStderrLine("\u001b[31mfatal error: concurrent map writes\u001b[0m");
        goCapture.RecordStderrLine("goroutine 1 [running]:");
        goCapture.RecordStderrLine("\tmain.go:42 +0x10");

        var goDiag = goCapture.BuildExitDiagnostics(2, Array.Empty<string>());
        Assert.True(goDiag.HasCrashTrace);
        Assert.Equal("fatal error: concurrent map writes", goDiag.CrashLogLines[0]);
        Assert.Equal("\tmain.go:42 +0x10", goDiag.CrashLogLines[2]);

        var cronetCapture = new KernelCrashCapture();
        cronetCapture.RecordStderrLine("[1207/110000.123:FATAL:net/socket.cc(99)] Check failed: false.");
        var cronetDiag = cronetCapture.BuildExitDiagnostics(2, Array.Empty<string>());
        Assert.True(cronetDiag.HasCrashTrace);
        Assert.Single(cronetDiag.CrashLogLines);
        Assert.Contains(":FATAL:net/socket.cc(99)", cronetDiag.SummaryMessage);
    }

    [Fact]
    public void BuildExitDiagnostics_ExtractsFatalTokenLineWhenNoPanicMarkerPresent()
    {
        var capture = new KernelCrashCapture();
        capture.RecordStderrLine("INFO[0000] sing-box started");
        capture.RecordStderrLine("FATAL[0001] start service: listen tcp 127.0.0.1:9090: bind: address already in use");
        capture.RecordStderrLine("exiting");

        var diagnostics = capture.BuildExitDiagnostics(1, new[] { "ERROR fallback should not win" });

        Assert.True(diagnostics.HasCrashTrace);
        Assert.Equal(2, diagnostics.CrashLogLines.Count);
        Assert.Equal("FATAL[0001] start service: listen tcp 127.0.0.1:9090: bind: address already in use", diagnostics.CrashLogLines[0]);
        Assert.Contains("bind: address already in use", diagnostics.SummaryMessage);
        Assert.DoesNotContain("fallback should not win", diagnostics.SummaryMessage);
    }

    [Fact]
    public void BuildExitDiagnostics_FallsBackToBufferedOutputWhenStderrIsEmpty()
    {
        var capture = new KernelCrashCapture();
        var fallback = new[]
        {
            "INFO[0000] router started",
            "ERROR[0001] upstream failure"
        };

        var diagnostics = capture.BuildExitDiagnostics(1, fallback);

        Assert.False(diagnostics.HasCrashTrace);
        Assert.Empty(diagnostics.CrashLogLines);
        Assert.Equal(2, diagnostics.CrashFileLines.Count);
        Assert.Equal("sing-box exited with code 1: ERROR[0001] upstream failure", diagnostics.SummaryMessage);
    }

    [Fact]
    public void BuildExitDiagnostics_CapsLongSummaryWhilePreservingFullCrashLogLines()
    {
        var capture = new KernelCrashCapture();
        capture.RecordStderrLine("panic: " + new string('x', 500));
        for (var i = 0; i < 10; i++)
        {
            capture.RecordStderrLine($"\tframe_{i}_" + new string('y', 300));
        }

        var diagnostics = capture.BuildExitDiagnostics(2, Array.Empty<string>());

        Assert.True(diagnostics.HasCrashTrace);
        Assert.Equal(11, diagnostics.CrashLogLines.Count);
        Assert.True(diagnostics.SummaryMessage.Length < 1400);
        Assert.EndsWith("...", diagnostics.SummaryMessage);
    }

    [Fact]
    public void BuildExitDiagnosticsFromText_ParsesMultiLineHelperCrashText()
    {
        var helperError = string.Join("\n", new[]
        {
            "panic: runtime error: slice bounds out of range [:10] with capacity 4",
            "goroutine 7 [running]:",
            "\tmain.handle() +0x20"
        });

        var diagnostics = KernelCrashCapture.BuildExitDiagnosticsFromText(2, helperError);

        Assert.True(diagnostics.HasCrashTrace);
        Assert.Equal(3, diagnostics.CrashLogLines.Count);
        Assert.Contains("sing-box exited with code 2:", diagnostics.SummaryMessage);
        Assert.Contains("slice bounds out of range", diagnostics.SummaryMessage);
    }

    [Fact]
    public void BuildExitDiagnostics_WhenStderrHasOnlyInfo_PrefersFatalFromFallbackOutputAndIncludesBothInCrashFile()
    {
        var capture = new KernelCrashCapture();
        capture.RecordStderrLine("INFO[0000] sing-box started");

        var fallback = new[]
        {
            "INFO[0001] inbound ready",
            "FATAL[0012] service failed"
        };

        var diagnostics = capture.BuildExitDiagnostics(2, fallback);

        Assert.False(diagnostics.HasCrashTrace);
        Assert.Contains("FATAL[0012] service failed", diagnostics.SummaryMessage);
        Assert.DoesNotContain("sing-box started", diagnostics.SummaryMessage);
        Assert.Contains("INFO[0000] sing-box started", diagnostics.CrashFileLines);
        Assert.Contains("FATAL[0012] service failed", diagnostics.CrashFileLines);
    }

    [Fact]
    public void ShouldReportElevatedRuntimeExit_RejectsStaleSessionAndMismatchedPid()
    {
        var exitedStatus = new WindowsHelperProcessStatusResponse
        {
            HasProcess = true,
            IsRunning = false,
            Pid = 1001,
            ExitCode = 2,
            Error = "panic: boom"
        };

        Assert.True(SingBoxManager.ShouldReportElevatedRuntimeExit(
            isCanceled: false,
            isDisposed: false,
            currentStatus: ServiceStatus.Running,
            expectedSession: 5,
            currentSession: 5,
            expectedPid: 1001,
            currentPid: 1001,
            exitedStatus));

        // Session restarted while helper query was in flight.
        Assert.False(SingBoxManager.ShouldReportElevatedRuntimeExit(
            isCanceled: false,
            isDisposed: false,
            currentStatus: ServiceStatus.Running,
            expectedSession: 5,
            currentSession: 6,
            expectedPid: 1001,
            currentPid: 2002,
            exitedStatus));

        // Canceled monitor token must not report.
        Assert.False(SingBoxManager.ShouldReportElevatedRuntimeExit(
            isCanceled: true,
            isDisposed: false,
            currentStatus: ServiceStatus.Running,
            expectedSession: 5,
            currentSession: 5,
            expectedPid: 1001,
            currentPid: 1001,
            exitedStatus));

        // Helper reports exit of a different PID than the current session's PID.
        Assert.False(SingBoxManager.ShouldReportElevatedRuntimeExit(
            isCanceled: false,
            isDisposed: false,
            currentStatus: ServiceStatus.Running,
            expectedSession: 5,
            currentSession: 5,
            expectedPid: 2002,
            currentPid: 2002,
            exitedStatus));

        // Helper returns Pid=null while the active session already has a known PID.
        var nullPidStatus = new WindowsHelperProcessStatusResponse
        {
            HasProcess = true,
            IsRunning = false,
            Pid = null,
            ExitCode = 2,
            Error = "panic: stale"
        };
        Assert.False(SingBoxManager.ShouldReportElevatedRuntimeExit(
            isCanceled: false,
            isDisposed: false,
            currentStatus: ServiceStatus.Running,
            expectedSession: 5,
            currentSession: 5,
            expectedPid: 1001,
            currentPid: 1001,
            nullPidStatus));
    }

    [Fact]
    public void BuildExitDiagnostics_WhenStderrHasOnlyInfo_PrefersStructuredGrpcFatalWithoutPrefix()
    {
        var capture = new KernelCrashCapture();
        capture.RecordStderrLine("INFO[0000] sing-box started");

        var structuredFallback = new[]
        {
            SingBoxManager.FormatKernelErrorOutputLine(new KernelLogEntry("Fatal", "service failed"))
        };

        var diagnostics = capture.BuildExitDiagnostics(2, structuredFallback);

        Assert.False(diagnostics.HasCrashTrace);
        Assert.Contains("FATAL service failed", diagnostics.SummaryMessage);
        Assert.DoesNotContain("sing-box started", diagnostics.SummaryMessage);
        Assert.Contains("INFO[0000] sing-box started", diagnostics.CrashFileLines);
        Assert.Contains("FATAL service failed", diagnostics.CrashFileLines);
    }
}
