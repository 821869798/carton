use super::{
    HelperRuntime, WindowsHelperStartupLogLine, MAX_CRASH_STDERR_LINES, MAX_RUNTIME_STDERR_LINES,
    MAX_STARTUP_LOG_LINES, MAX_STARTUP_LOG_LINE_LENGTH,
};
use std::fs;
use std::io::{BufRead, BufReader, Write};
use std::sync::{Arc, Mutex};
use std::thread;

impl HelperRuntime {
    pub(super) fn spawn_log_pump<T>(
        &self,
        stream: T,
        log_file: Option<Arc<Mutex<fs::File>>>,
        startup_log_session: u64,
        is_stderr: bool,
    ) where
        T: std::io::Read + Send + 'static,
    {
        let state = Arc::clone(&self.state);
        thread::spawn(move || {
            let mut reader = BufReader::new(stream);
            let mut line_bytes = Vec::new();
            while read_lossy_line(&mut reader, &mut line_bytes) {
                trim_line_ending_bytes(&mut line_bytes);
                let line = String::from_utf8_lossy(&line_bytes);
                let normalized = strip_terminal_decorations(&line).trim_end().to_string();
                if normalized.trim().is_empty() {
                    continue;
                }

                if let Some(file) = log_file.as_ref() {
                    if let Ok(mut file) = file.lock() {
                        let _ = writeln!(file, "{normalized}");
                        let _ = file.flush();
                    }
                }

                if let Ok(mut runtime_state) = state.lock() {
                    if runtime_state.startup_log_session != startup_log_session {
                        continue;
                    }

                    let message = truncate_line_utf8(&normalized, MAX_STARTUP_LOG_LINE_LENGTH);
                    if is_stderr {
                        runtime_state.runtime_stderr.push_back(message.clone());
                        while runtime_state.runtime_stderr.len() > MAX_RUNTIME_STDERR_LINES {
                            runtime_state.runtime_stderr.pop_front();
                        }

                        if runtime_state.crash_stderr_latched {
                            if runtime_state.crash_stderr.len() < MAX_CRASH_STDERR_LINES {
                                runtime_state.crash_stderr.push(message.clone());
                            }
                        } else if is_crash_start_line(&message) {
                            runtime_state.crash_stderr_latched = true;
                            runtime_state.crash_stderr.push(message.clone());
                        }
                    }

                    if !runtime_state.capture_startup_logs {
                        continue;
                    }

                    let sequence = runtime_state.next_startup_log_sequence;
                    runtime_state.next_startup_log_sequence += 1;
                    runtime_state
                        .startup_logs
                        .push_back(WindowsHelperStartupLogLine { sequence, message });

                    while runtime_state.startup_logs.len() > MAX_STARTUP_LOG_LINES {
                        runtime_state.startup_logs.pop_front();
                    }
                }
            }

            if is_stderr {
                if let Ok(mut runtime_state) = state.lock() {
                    if runtime_state.startup_log_session == startup_log_session {
                        runtime_state.stderr_eof = true;
                    }
                }
            }
        });
    }

    pub(super) fn reset_startup_logs(&self) -> u64 {
        let mut state = self.state.lock().unwrap();
        state.startup_log_session = state.startup_log_session.wrapping_add(1);
        state.startup_logs.clear();
        state.runtime_stderr.clear();
        state.crash_stderr.clear();
        state.crash_stderr_latched = false;
        state.stderr_eof = false;
        state.next_startup_log_sequence = 1;
        state.capture_startup_logs = true;
        state.startup_log_session
    }

    pub(super) fn startup_logs_after(
        &self,
        after: u64,
    ) -> (Option<Vec<WindowsHelperStartupLogLine>>, bool) {
        let state = self.state.lock().unwrap();
        if state.startup_logs.is_empty() {
            return (None, false);
        }

        let oldest = state
            .startup_logs
            .front()
            .map(|line| line.sequence)
            .unwrap_or(0);
        let gap = oldest > 1 && after < oldest.saturating_sub(1);
        let logs: Vec<_> = state
            .startup_logs
            .iter()
            .filter(|line| line.sequence > after)
            .cloned()
            .collect();

        (if logs.is_empty() { None } else { Some(logs) }, gap)
    }

    pub(super) fn recent_exit_error_snapshot(&self, max_lines: usize) -> Option<String> {
        let state = self.state.lock().unwrap();
        self.recent_exit_error_snapshot_locked(&state, max_lines)
    }

    pub(super) fn recent_exit_error_snapshot_locked(
        &self,
        state: &super::HelperState,
        max_lines: usize,
    ) -> Option<String> {
        if !state.crash_stderr.is_empty() {
            return Some(state.crash_stderr.join("\n"));
        }

        if !state.capture_startup_logs && !state.runtime_stderr.is_empty() {
            let skip = state.runtime_stderr.len().saturating_sub(max_lines.max(1));
            let messages: Vec<_> = state
                .runtime_stderr
                .iter()
                .skip(skip)
                .map(String::as_str)
                .collect();
            return Some(messages.join("\n"));
        }

        self.recent_startup_log_snapshot_locked(state, max_lines)
    }

    pub(super) fn recent_startup_log_snapshot_locked(
        &self,
        state: &super::HelperState,
        max_lines: usize,
    ) -> Option<String> {
        if state.startup_logs.is_empty() {
            return None;
        }

        let skip = state.startup_logs.len().saturating_sub(max_lines.max(1));
        let messages: Vec<_> = state
            .startup_logs
            .iter()
            .skip(skip)
            .map(|line| line.message.as_str())
            .collect();

        Some(messages.join(" | "))
    }
}

fn truncate_line_utf8(line: &str, max_bytes: usize) -> String {
    if line.len() <= max_bytes {
        return line.to_string();
    }

    let mut end = max_bytes.min(line.len());
    while end > 0 && !line.is_char_boundary(end) {
        end -= 1;
    }

    let mut truncated = line[..end].to_string();
    truncated.push_str("...");
    truncated
}

pub(super) fn is_crash_start_line(line: &str) -> bool {
    let trimmed = line.trim_start();
    if trimmed.is_empty() {
        return false;
    }

    let lower = trimmed.to_ascii_lowercase();
    lower.starts_with("panic:")
        || lower.starts_with("fatal error:")
        || lower.starts_with("unexpected fault address")
        || lower.starts_with("runtime: out of memory")
        || lower.starts_with("runtime: goroutine stack exceeds")
        || lower.starts_with("runtime: fatal")
        || lower.starts_with("sigsegv:")
        || lower.starts_with("sigabrt:")
        || lower.starts_with("sigbus:")
        || lower.starts_with("sigill:")
        || lower.starts_with("exception 0x")
        || lower.contains(":fatal:")
}

fn read_lossy_line<R: BufRead>(reader: &mut R, buffer: &mut Vec<u8>) -> bool {
    buffer.clear();
    loop {
        match reader.read_until(b'\n', buffer) {
            Ok(0) => return !buffer.is_empty(),
            Ok(_) => return true,
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(_) => return false,
        }
    }
}

fn trim_line_ending_bytes(buffer: &mut Vec<u8>) {
    if buffer.last() == Some(&b'\n') {
        buffer.pop();
    }
    if buffer.last() == Some(&b'\r') {
        buffer.pop();
    }
}

fn strip_terminal_decorations(message: &str) -> String {
    let mut output = String::with_capacity(message.len());
    let chars: Vec<char> = message.chars().collect();
    let mut i = 0;
    while i < chars.len() {
        let ch = chars[i];
        if ch == '\u{1b}' && i + 1 < chars.len() && chars[i + 1] == '[' {
            if let Some(end) = find_csi_terminator(&chars, i + 2) {
                i = end + 1;
                continue;
            }
        }

        if ch == '[' && i + 1 < chars.len() && is_csi_parameter_char(chars[i + 1]) {
            if let Some(end) = find_csi_terminator(&chars, i + 1) {
                i = end + 1;
                continue;
            }
        }

        if !ch.is_control() || ch == '\r' || ch == '\n' || ch == '\t' {
            output.push(ch);
        }
        i += 1;
    }

    output
}

fn find_csi_terminator(chars: &[char], start: usize) -> Option<usize> {
    for (index, ch) in chars.iter().enumerate().skip(start) {
        if ch.is_ascii_alphabetic() {
            return Some(index);
        }

        if !is_csi_parameter_char(*ch) {
            return None;
        }
    }

    None
}

fn is_csi_parameter_char(ch: char) -> bool {
    ch.is_ascii_digit() || ch == ';'
}

#[cfg(test)]
mod tests {
    use super::{
        is_crash_start_line, read_lossy_line, strip_terminal_decorations, trim_line_ending_bytes,
        truncate_line_utf8, HelperRuntime, MAX_CRASH_STDERR_LINES,
    };
    use super::super::{LaunchOptions, WindowsHelperStartupLogLine};
    use std::io::{BufReader, Cursor};
    use std::thread;
    use std::time::{Duration, Instant};

    #[test]
    fn reads_lines_with_invalid_utf8_without_stopping() {
        let input = b"good\nbad-\xff-line\nnext\n";
        let mut reader = BufReader::new(&input[..]);
        let mut buffer = Vec::new();

        assert!(read_lossy_line(&mut reader, &mut buffer));
        trim_line_ending_bytes(&mut buffer);
        assert_eq!(String::from_utf8_lossy(&buffer), "good");

        assert!(read_lossy_line(&mut reader, &mut buffer));
        trim_line_ending_bytes(&mut buffer);
        assert_eq!(String::from_utf8_lossy(&buffer), "bad-\u{fffd}-line");

        assert!(read_lossy_line(&mut reader, &mut buffer));
        trim_line_ending_bytes(&mut buffer);
        assert_eq!(String::from_utf8_lossy(&buffer), "next");

        assert!(!read_lossy_line(&mut reader, &mut buffer));
    }

    #[test]
    fn strip_terminal_decorations_removes_csi_and_keeps_tabs() {
        assert_eq!(
            strip_terminal_decorations("\u{1b}[31merror\u{1b}[0m\tok"),
            "error\tok"
        );
        assert_eq!(strip_terminal_decorations("[31morphan"), "orphan");
        assert_eq!(strip_terminal_decorations("plain"), "plain");
    }

    #[test]
    fn startup_logs_after_reports_gap_and_filters_sequences() {
        let runtime = HelperRuntime::new(LaunchOptions {
            port: 1,
            token: "token".into(),
            parent_pid: 0,
        });

        {
            let mut state = runtime.state.lock().unwrap();
            state.startup_logs.push_back(WindowsHelperStartupLogLine {
                sequence: 5,
                message: "a".into(),
            });
            state.startup_logs.push_back(WindowsHelperStartupLogLine {
                sequence: 6,
                message: "b".into(),
            });
            state.next_startup_log_sequence = 7;
        }

        let (logs, gap) = runtime.startup_logs_after(0);
        assert!(gap);
        let logs = logs.expect("logs");
        assert_eq!(logs.len(), 2);
        assert_eq!(logs[0].sequence, 5);
        assert_eq!(logs[1].message, "b");

        let (filtered, gap) = runtime.startup_logs_after(5);
        assert!(!gap);
        let filtered = filtered.expect("filtered");
        assert_eq!(filtered.len(), 1);
        assert_eq!(filtered[0].sequence, 6);

        let (none, gap) = runtime.startup_logs_after(6);
        assert!(none.is_none());
        assert!(!gap);
    }

    #[test]
    fn startup_logs_after_empty_returns_none_without_gap() {
        let runtime = HelperRuntime::new(LaunchOptions {
            port: 1,
            token: "token".into(),
            parent_pid: 0,
        });

        let (logs, gap) = runtime.startup_logs_after(0);
        assert!(logs.is_none());
        assert!(!gap);
    }

    #[test]
    fn stderr_pump_retains_latched_crash_after_startup_capture_stops() {
        let runtime = HelperRuntime::new(LaunchOptions {
            port: 1,
            token: "token".into(),
            parent_pid: 0,
        });
        let session = runtime.reset_startup_logs();
        {
            let mut state = runtime.state.lock().unwrap();
            state.startup_logs.push_back(WindowsHelperStartupLogLine {
                sequence: 1,
                message: "INFO startup ok".into(),
            });
            state.capture_startup_logs = false;
        }

        let mut payload = String::from(
            "panic: runtime error: invalid memory address\ngoroutine 1 [running]:\n\tmain.go:10 +0x20\n",
        );
        for i in 0..150 {
            payload.push_str(&format!("goroutine {i} [select]:\n"));
        }

        runtime.spawn_log_pump(Cursor::new(payload.into_bytes()), None, session, true);

        let deadline = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline {
            if runtime.state.lock().unwrap().stderr_eof {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }

        let state = runtime.state.lock().unwrap();
        assert!(state.stderr_eof);
        assert_eq!(state.crash_stderr.len(), MAX_CRASH_STDERR_LINES);
        assert_eq!(
            state.crash_stderr[0],
            "panic: runtime error: invalid memory address"
        );
        assert_eq!(state.crash_stderr[2], "\tmain.go:10 +0x20");

        let error_text = runtime
            .recent_exit_error_snapshot_locked(&state, 16)
            .expect("exit error");
        assert!(error_text.starts_with("panic: runtime error: invalid memory address\n"));
        assert!(!error_text.contains("INFO startup ok"));
    }

    #[test]
    fn truncate_line_utf8_respects_char_boundaries_and_crash_markers() {
        let text = "错误".repeat(20);
        let truncated = truncate_line_utf8(&text, 7);
        assert_eq!(truncated, "错误...");
        assert!(is_crash_start_line("  panic: boom"));
        assert!(is_crash_start_line("fatal error: concurrent map writes"));
        assert!(is_crash_start_line("[1207/1100:FATAL:foo.cc] check"));
        assert!(!is_crash_start_line("ERROR connection: dial tcp: i/o timeout"));
    }
}
