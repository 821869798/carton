using System.Text;

namespace carton.Core.Services;

internal sealed record KernelExitDiagnostics(
    string SummaryMessage,
    IReadOnlyList<string> CrashLogLines,
    IReadOnlyList<string> CrashFileLines,
    bool HasCrashTrace);

/// <summary>
/// Retains a rolling runtime <c>stderr</c> tail and latches Go/native crash headers
/// (<c>panic:</c>, <c>fatal error:</c>, signals, <c>:FATAL:</c>) so large multi-goroutine
/// dumps never evict the crashing header and stack frames.
/// </summary>
internal sealed class KernelCrashCapture
{
    internal const int MaxStderrTailLines = 80;
    internal const int MaxCrashBlockLines = 64;
    internal const int MaxSummaryLines = 6;
    internal const int MaxSummaryChars = 1200;

    private readonly object _gate = new();
    private readonly Queue<string> _stderrTail = new(MaxStderrTailLines);
    private readonly List<string> _crashLines = new();
    private bool _crashLatched;

    public void Reset()
    {
        lock (_gate)
        {
            _stderrTail.Clear();
            _crashLines.Clear();
            _crashLatched = false;
        }
    }

    public void RecordStderrLine(string? rawLine)
    {
        if (string.IsNullOrEmpty(rawLine))
        {
            return;
        }

        var cleaned = KernelLogCleaner.StripAnsi(rawLine).TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return;
        }

        lock (_gate)
        {
            _stderrTail.Enqueue(cleaned);
            while (_stderrTail.Count > MaxStderrTailLines)
            {
                _stderrTail.Dequeue();
            }

            if (_crashLatched)
            {
                if (_crashLines.Count < MaxCrashBlockLines)
                {
                    _crashLines.Add(cleaned);
                }
            }
            else if (IsCrashStartLine(cleaned))
            {
                _crashLatched = true;
                _crashLines.Add(cleaned);
            }
        }
    }

    public KernelExitDiagnostics BuildExitDiagnostics(
        int exitCode,
        IReadOnlyList<string> fallbackOutputLines)
    {
        string[] stderrTail;
        string[] crashLines;
        lock (_gate)
        {
            stderrTail = _stderrTail.ToArray();
            crashLines = _crashLines.ToArray();
        }

        if (crashLines.Length > 0)
        {
            var summaryDetail = JoinAndCapSummary(crashLines, MaxSummaryLines, MaxSummaryChars);
            return new KernelExitDiagnostics(
                FormatExitSummary(exitCode, summaryDetail),
                crashLines,
                BuildCrashFileLines(crashLines, stderrTail),
                HasCrashTrace: true);
        }

        var lastFatalIndex = -1;
        for (var i = stderrTail.Length - 1; i >= 0; i--)
        {
            if (IsFatalOrPanicLine(stderrTail[i]))
            {
                lastFatalIndex = i;
                break;
            }
        }

        if (lastFatalIndex >= 0)
        {
            var count = Math.Min(MaxCrashBlockLines, stderrTail.Length - lastFatalIndex);
            var crashSlice = new string[count];
            Array.Copy(stderrTail, lastFatalIndex, crashSlice, 0, count);
            var summaryDetail = CapSummary(
                SingBoxManager.SummarizeKernelOutput(crashSlice, MaxSummaryLines),
                MaxSummaryChars);
            return new KernelExitDiagnostics(
                FormatExitSummary(exitCode, summaryDetail),
                crashSlice,
                stderrTail,
                HasCrashTrace: true);
        }

        var fallbackSnapshot = fallbackOutputLines as string[] ?? fallbackOutputLines.ToArray();
        if (stderrTail.Length > 0 && stderrTail.Any(SingBoxManager.IsKernelDiagnosticLine))
        {
            var summaryDetail = CapSummary(
                SingBoxManager.SummarizeKernelOutput(stderrTail, MaxSummaryLines),
                MaxSummaryChars);
            return new KernelExitDiagnostics(
                FormatExitSummary(exitCode, summaryDetail),
                Array.Empty<string>(),
                stderrTail,
                HasCrashTrace: false);
        }

        if (fallbackSnapshot.Any(SingBoxManager.IsKernelDiagnosticLine))
        {
            var fallbackSummary = CapSummary(
                SingBoxManager.SummarizeKernelOutput(fallbackSnapshot, MaxSummaryLines),
                MaxSummaryChars);
            return new KernelExitDiagnostics(
                FormatExitSummary(exitCode, fallbackSummary),
                Array.Empty<string>(),
                CombineCrashFileLines(stderrTail, fallbackSnapshot),
                HasCrashTrace: false);
        }

        if (stderrTail.Length > 0)
        {
            var summaryDetail = CapSummary(
                SingBoxManager.SummarizeKernelOutput(stderrTail, MaxSummaryLines),
                MaxSummaryChars);
            return new KernelExitDiagnostics(
                FormatExitSummary(exitCode, summaryDetail),
                Array.Empty<string>(),
                CombineCrashFileLines(stderrTail, fallbackSnapshot),
                HasCrashTrace: false);
        }

        var plainFallbackSummary = CapSummary(
            SingBoxManager.SummarizeKernelOutput(fallbackSnapshot, MaxSummaryLines),
            MaxSummaryChars);
        return new KernelExitDiagnostics(
            FormatExitSummary(exitCode, plainFallbackSummary),
            Array.Empty<string>(),
            fallbackSnapshot,
            HasCrashTrace: false);
    }

    internal static KernelExitDiagnostics BuildExitDiagnosticsFromText(int exitCode, string? rawErrorText)
    {
        if (string.IsNullOrWhiteSpace(rawErrorText))
        {
            return new KernelExitDiagnostics(
                FormatExitSummary(exitCode, string.Empty),
                Array.Empty<string>(),
                Array.Empty<string>(),
                HasCrashTrace: false);
        }

        var trimmed = rawErrorText.Trim();
        if (!trimmed.Contains('\n') &&
            !trimmed.Contains('\r') &&
            trimmed.StartsWith("sing-box exited", StringComparison.OrdinalIgnoreCase))
        {
            return new KernelExitDiagnostics(
                trimmed,
                Array.Empty<string>(),
                Array.Empty<string>(),
                HasCrashTrace: false);
        }

        var capture = new KernelCrashCapture();
        var lines = trimmed.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        var normalizedLines = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            capture.RecordStderrLine(line);
            var cleaned = KernelLogCleaner.StripAnsi(line).TrimEnd('\r', '\n');
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                normalizedLines.Add(cleaned);
            }
        }

        return capture.BuildExitDiagnostics(exitCode, normalizedLines);
    }

    internal static bool IsCrashStartLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.AsSpan().TrimStart();
        return trimmed.StartsWith("panic:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("fatal error:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("unexpected fault address", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("runtime: out of memory", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("runtime: goroutine stack exceeds", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("runtime: fatal", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("SIGSEGV:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("SIGABRT:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("SIGBUS:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("SIGILL:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Exception 0x", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains(":FATAL:", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsFatalOrPanicLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var remaining = line.AsSpan();
        for (var i = 0; i < 4 && !remaining.IsEmpty; i++)
        {
            remaining = remaining.TrimStart();
            var end = remaining.IndexOf(' ');
            var token = end < 0 ? remaining : remaining[..end];
            remaining = end < 0 ? ReadOnlySpan<char>.Empty : remaining[(end + 1)..];

            var cut = token.IndexOfAny('[', ':');
            if (cut >= 0)
            {
                token = token[..cut];
            }

            if (token.Equals("FATAL", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("PANIC", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (token.Equals("TRACE", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("DEBUG", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("INFO", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("WARN", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("WARNING", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> BuildCrashFileLines(string[] crashLines, string[] stderrTail)
    {
        if (stderrTail.Length == 0)
        {
            return crashLines;
        }

        var result = new List<string>(crashLines.Length + stderrTail.Length);
        result.AddRange(crashLines);
        var seen = new HashSet<string>(crashLines, StringComparer.Ordinal);
        var addedSeparator = false;
        foreach (var line in stderrTail)
        {
            if (seen.Contains(line))
            {
                continue;
            }

            if (!addedSeparator)
            {
                result.Add("--- stderr tail ---");
                addedSeparator = true;
            }

            result.Add(line);
        }

        return result;
    }

    private static IReadOnlyList<string> CombineCrashFileLines(
        string[] stderrTail,
        string[] fallbackSnapshot)
    {
        if (stderrTail.Length == 0)
        {
            return fallbackSnapshot;
        }

        if (fallbackSnapshot.Length == 0)
        {
            return stderrTail;
        }

        var result = new List<string>(stderrTail.Length + fallbackSnapshot.Length + 1);
        result.AddRange(stderrTail);
        result.Add("--- runtime log ---");
        result.AddRange(fallbackSnapshot);
        return result;
    }

    private static string JoinAndCapSummary(IReadOnlyList<string> lines, int maxLines, int maxChars)
    {
        if (lines.Count == 0 || maxLines <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        var count = Math.Min(maxLines, lines.Count);
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(lines[i]);
        }

        return CapSummary(sb.ToString(), maxChars);
    }

    private static string CapSummary(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
        {
            return text;
        }

        const string ellipsis = "...";
        var limit = Math.Max(1, maxChars - ellipsis.Length);
        return text[..limit].TrimEnd() + ellipsis;
    }

    private static string FormatExitSummary(int exitCode, string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return $"sing-box exited with code {exitCode}";
        }

        return detail.Contains('\n')
            ? $"sing-box exited with code {exitCode}:\n{detail}"
            : $"sing-box exited with code {exitCode}: {detail}";
    }
}
