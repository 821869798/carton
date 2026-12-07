use super::{
    http, kill_process_tree, HelperRuntime, WindowsHelperActionResponse,
    WindowsHelperProcessStatusResponse, WindowsHelperStartRequest, CREATE_NO_WINDOW,
};
use std::fs::{self, OpenOptions};
use std::io;
use std::os::windows::ffi::OsStrExt;
use std::process::{Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use std::os::windows::process::CommandExt;
use windows_sys::Win32::Storage::FileSystem::{
    MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH,
};

impl HelperRuntime {
    pub(super) fn start_sing_box(
        &self,
        request: WindowsHelperStartRequest,
    ) -> WindowsHelperActionResponse {
        let startup_log_session = self.reset_startup_logs();

        let response = if !fs::metadata(&request.sing_box_path)
            .map(|metadata| metadata.is_file())
            .unwrap_or(false)
        {
            let response = WindowsHelperActionResponse {
                success: false,
                pid: None,
                error: Some(format!(
                    "sing-box binary not found: {}",
                    request.sing_box_path
                )),
            };
            self.remember_start_failure(&request, &response);
            response
        } else if !fs::metadata(&request.config_path)
            .map(|metadata| metadata.is_file())
            .unwrap_or(false)
        {
            let response = WindowsHelperActionResponse {
                success: false,
                pid: None,
                error: Some(format!("config file not found: {}", request.config_path)),
            };
            self.remember_start_failure(&request, &response);
            response
        } else {
            self.start_sing_box_process(&request, startup_log_session)
        };

        self.write_response_file(&request.result_file_path, &response);
        response
    }

    fn start_sing_box_process(
        &self,
        request: &WindowsHelperStartRequest,
        startup_log_session: u64,
    ) -> WindowsHelperActionResponse {
        let _ = self.stop_sing_box(true, None);

        let log_file = if request.log_path.trim().is_empty() {
            None
        } else {
            if let Some(parent) = std::path::Path::new(&request.log_path).parent() {
                let _ = fs::create_dir_all(parent);
            }
            match OpenOptions::new()
                .create(true)
                .append(true)
                .open(&request.log_path)
            {
                Ok(file) => Some(Arc::new(Mutex::new(file))),
                Err(error) => {
                    return WindowsHelperActionResponse {
                        success: false,
                        pid: None,
                        error: Some(error.to_string()),
                    }
                }
            }
        };

        let mut command = Command::new(&request.sing_box_path);
        command
            .arg("run")
            .arg("-c")
            .arg(&request.config_path)
            .current_dir(&request.working_directory)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .creation_flags(CREATE_NO_WINDOW);

        let mut child = match command.spawn() {
            Ok(child) => child,
            Err(error) => {
                return WindowsHelperActionResponse {
                    success: false,
                    pid: None,
                    error: Some(error.to_string()),
                }
            }
        };

        let pid = child.id();
        if let Some(stdout) = child.stdout.take() {
            self.spawn_log_pump(stdout, log_file.clone(), startup_log_session, false);
        }
        if let Some(stderr) = child.stderr.take() {
            self.spawn_log_pump(stderr, log_file.clone(), startup_log_session, true);
        }

        {
            let mut state = self.state.lock().unwrap();
            state.child = Some(child);
            state.log_file = log_file;
            state.startup_log_session = startup_log_session;
            state.last_known_pid = Some(pid);
            state.last_known_exit_code = None;
            state.last_known_error = None;
            state.last_api_address = Some(request.api_address.clone());
            state.last_api_secret = request.api_secret.clone();
            state.capture_startup_logs = true;
        }

        if let Some(exit_code) = self.wait_for_early_exit(Duration::from_millis(300)) {
            let recent_log = self.recent_exit_error_snapshot(16);
            let error =
                recent_log.unwrap_or_else(|| format!("sing-box exited with code {exit_code}"));
            return WindowsHelperActionResponse {
                success: false,
                pid: None,
                error: Some(error),
            };
        }

        WindowsHelperActionResponse {
            success: true,
            pid: Some(pid),
            error: None,
        }
    }

    pub(super) fn stop_sing_box(
        &self,
        force: bool,
        fallback_pid: Option<u32>,
    ) -> WindowsHelperActionResponse {
        let child = {
            let mut state = self.state.lock().unwrap();
            state.capture_startup_logs = false;
            state.log_file = None;
            state.child.take()
        };

        if let Some(mut child) = child {
            let pid = child.id();
            kill_process_tree(pid);
            let deadline = Instant::now() + Duration::from_millis(if force { 1500 } else { 3000 });
            while Instant::now() < deadline {
                match child.try_wait() {
                    Ok(Some(status)) => {
                        let mut state = self.state.lock().unwrap();
                        state.last_known_pid = Some(pid);
                        state.last_known_exit_code = status.code();
                        return WindowsHelperActionResponse {
                            success: true,
                            pid: None,
                            error: None,
                        };
                    }
                    Ok(None) => thread::sleep(Duration::from_millis(50)),
                    Err(error) => {
                        return WindowsHelperActionResponse {
                            success: false,
                            pid: None,
                            error: Some(error.to_string()),
                        }
                    }
                }
            }

            return WindowsHelperActionResponse {
                success: false,
                pid: None,
                error: Some(format!("sing-box process {pid} did not exit after kill")),
            };
        }

        if let Some(pid) = fallback_pid {
            kill_process_tree(pid);
            let mut state = self.state.lock().unwrap();
            state.last_known_pid = Some(pid);
            state.last_known_exit_code = None;
        }

        WindowsHelperActionResponse {
            success: true,
            pid: None,
            error: None,
        }
    }

    pub(super) fn process_status(
        &self,
        after_startup_log_sequence: Option<u64>,
    ) -> Result<WindowsHelperProcessStatusResponse, Box<dyn std::error::Error + Send + Sync>> {
        let mut pid = None;
        let mut exit_code = None;
        let mut error = None;
        let mut has_process = false;
        let mut is_running = false;
        let mut api_address = None;
        let mut api_secret = None;

        let exited_session_for_drain = {
            let mut state = self.state.lock().unwrap();
            let mut exited_session = None;
            if let Some(child) = state.child.as_mut() {
                match child.try_wait()? {
                    Some(status) => {
                        state.last_known_pid = Some(child.id());
                        state.last_known_exit_code = status.code();
                        state.child = None;
                        if state.last_known_error.is_none() {
                            exited_session = Some((status.code(), state.startup_log_session));
                        }
                    }
                    None => {
                        pid = Some(child.id());
                        has_process = true;
                        is_running = true;
                        error = state.last_known_error.clone();
                        api_address = state.last_api_address.clone();
                        api_secret = state.last_api_secret.clone();
                    }
                }
            }
            exited_session
        };

        if let Some((code, session)) = exited_session_for_drain {
            self.wait_for_stderr_eof(session, Duration::from_millis(250));
            let mut state = self.state.lock().unwrap();
            if state.startup_log_session == session && state.last_known_error.is_none() {
                state.last_known_error = self
                    .recent_exit_error_snapshot_locked(&state, 16)
                    .or_else(|| {
                        Some(format!(
                            "sing-box exited with code {}",
                            code.unwrap_or(-1)
                        ))
                    });
            }
        }

        if !is_running {
            let state = self.state.lock().unwrap();
            pid = state.last_known_pid;
            exit_code = state.last_known_exit_code;
            error = state.last_known_error.clone();
            has_process = state.last_known_pid.is_some() || state.last_known_error.is_some();
            api_address = state.last_api_address.clone();
            api_secret = state.last_api_secret.clone();
        }

        let mut api_ready = is_running && http::is_api_ready(api_address, api_secret);

        // The API probe can take up to one second. Re-check the child afterwards so a
        // startup failure that happened during the probe (for example, a bind error)
        // is returned with its captured stderr instead of a stale "running" status.
        if is_running {
            let post_probe_exit = {
                let mut state = self.state.lock().unwrap();
                if let Some(child) = state.child.as_mut() {
                    if let Some(status) = child.try_wait()? {
                        state.last_known_pid = Some(child.id());
                        state.last_known_exit_code = status.code();
                        state.child = None;
                        Some((status.code(), state.startup_log_session))
                    } else {
                        None
                    }
                } else {
                    None
                }
            };

            if let Some((code, session)) = post_probe_exit {
                self.wait_for_stderr_eof(session, Duration::from_millis(250));
                let mut state = self.state.lock().unwrap();
                if state.startup_log_session == session && state.last_known_error.is_none() {
                    state.last_known_error = self
                        .recent_exit_error_snapshot_locked(&state, 16)
                        .or_else(|| {
                            Some(format!(
                                "sing-box exited with code {}",
                                code.unwrap_or(-1)
                            ))
                        });
                }

                pid = state.last_known_pid;
                exit_code = state.last_known_exit_code;
                error = state.last_known_error.clone();
                has_process = true;
                is_running = false;
                api_ready = false;
            }
        }

        if api_ready {
            let mut state = self.state.lock().unwrap();
            state.capture_startup_logs = false;
        }

        let (startup_logs, startup_log_gap) = after_startup_log_sequence
            .map(|after| self.startup_logs_after(after))
            .unwrap_or((None, false));

        Ok(WindowsHelperProcessStatusResponse {
            has_process,
            is_running,
            api_ready,
            pid,
            exit_code,
            error,
            startup_log_gap,
            startup_logs,
        })
    }

    fn wait_for_early_exit(&self, timeout: Duration) -> Option<i32> {
        let deadline = Instant::now() + timeout;
        while Instant::now() < deadline {
            let exited = {
                let mut state = self.state.lock().unwrap();
                if let Some(child) = state.child.as_mut() {
                    if let Ok(Some(status)) = child.try_wait() {
                        let exit_code = status.code().unwrap_or(-1);
                        state.last_known_exit_code = Some(exit_code);
                        state.child = None;
                        Some((exit_code, state.startup_log_session))
                    } else {
                        None
                    }
                } else {
                    None
                }
            };

            if let Some((exit_code, session)) = exited {
                self.wait_for_stderr_eof(session, Duration::from_millis(250));
                let mut state = self.state.lock().unwrap();
                if state.startup_log_session == session && state.last_known_error.is_none() {
                    state.last_known_error = self
                        .recent_exit_error_snapshot_locked(&state, 16)
                        .or_else(|| Some(format!("sing-box exited with code {exit_code}")));
                }
                return Some(exit_code);
            }
            thread::sleep(Duration::from_millis(20));
        }

        None
    }

    fn wait_for_stderr_eof(&self, startup_log_session: u64, timeout: Duration) {
        let deadline = Instant::now() + timeout;
        loop {
            let done = {
                let state = self.state.lock().unwrap();
                state.startup_log_session != startup_log_session || state.stderr_eof
            };
            if done || Instant::now() >= deadline {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
    }

    fn remember_start_failure(
        &self,
        request: &WindowsHelperStartRequest,
        response: &WindowsHelperActionResponse,
    ) {
        let mut state = self.state.lock().unwrap();
        state.last_api_address = Some(request.api_address.clone());
        state.last_api_secret = request.api_secret.clone();
        state.last_known_pid = None;
        state.last_known_exit_code = None;
        state.last_known_error = response.error.clone();
        state.capture_startup_logs = false;
    }

    fn write_response_file(&self, path: &str, response: &WindowsHelperActionResponse) {
        if path.trim().is_empty() {
            return;
        }

        let result = (|| -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
            if let Some(parent) = std::path::Path::new(path).parent() {
                fs::create_dir_all(parent)?;
            }

            let temp_path = format!("{path}.{}.tmp", std::process::id());
            fs::write(&temp_path, serde_json::to_vec(response)?)?;
            replace_file(std::path::Path::new(&temp_path), std::path::Path::new(path))?;
            Ok(())
        })();
        let _ = result;
    }
}

fn replace_file(source: &std::path::Path, destination: &std::path::Path) -> io::Result<()> {
    let source_wide = path_to_wide(source);
    let destination_wide = path_to_wide(destination);
    let result = unsafe {
        MoveFileExW(
            source_wide.as_ptr(),
            destination_wide.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    };
    if result == 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

fn path_to_wide(path: &std::path::Path) -> Vec<u16> {
    path.as_os_str().encode_wide().chain(Some(0)).collect()
}

#[cfg(test)]
mod tests {
    use super::super::{HelperRuntime, LaunchOptions, WindowsHelperStartRequest};
    use std::fs;
    use std::thread;
    use std::time::{Duration, Instant};

    #[test]
    fn process_status_captures_runtime_stderr_panic_after_startup_capture_stops() {
        let work_dir = std::env::temp_dir().join(format!(
            "carton-helper-crash-e2e-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&work_dir);
        fs::create_dir_all(&work_dir).unwrap();

        let config_path = work_dir.join("config.json");
        fs::write(&config_path, "{}").unwrap();

        let payload_path = work_dir.join("panic_payload.txt");
        let mut payload = String::from(
            "panic: runtime error: invalid memory address or nil pointer dereference\n\
             [signal SIGSEGV: segmentation violation code=0x1 addr=0x0 pc=0x1234]\n\
             goroutine 42 [running]:\n\
             github.com/sagernet/sing-box/protocol/vless.(*Outbound).DialContext()\n\
             \t/build/protocol/vless/outbound.go:123 +0x45\n",
        );
        for i in 0..120 {
            payload.push_str(&format!("goroutine {} [select]:\n\truntime/proc.go:{i}\n", 100 + i));
        }
        fs::write(&payload_path, payload).unwrap();

        let script_path = work_dir.join("fake-sing-box.cmd");
        let script = "@echo off\r\n\
            echo INFO[0000] sing-box started 1>&2\r\n\
            :waitloop\r\n\
            if exist \"%~dp0crash.trigger\" goto docrash\r\n\
            ping -n 2 127.0.0.1 >nul\r\n\
            goto waitloop\r\n\
            :docrash\r\n\
            type \"%~dp0panic_payload.txt\" 1>&2\r\n\
            exit /b 2\r\n";
        fs::write(&script_path, script).unwrap();

        let runtime = HelperRuntime::new(LaunchOptions {
            port: 1,
            token: "token".into(),
            parent_pid: 0,
        });

        let start_response = runtime.start_sing_box(WindowsHelperStartRequest {
            sing_box_path: script_path.to_string_lossy().into_owned(),
            config_path: config_path.to_string_lossy().into_owned(),
            working_directory: work_dir.to_string_lossy().into_owned(),
            log_path: String::new(),
            result_file_path: String::new(),
            api_address: String::new(),
            api_secret: None,
        });
        assert!(
            start_response.success,
            "start failed: {:?}",
            start_response.error
        );
        assert!(start_response.pid.is_some());

        // Simulate post-startup state once API becomes ready.
        {
            let mut state = runtime.state.lock().unwrap();
            state.capture_startup_logs = false;
        }

        fs::write(work_dir.join("crash.trigger"), "crash").unwrap();

        let deadline = Instant::now() + Duration::from_secs(15);
        let final_status = loop {
            let status = runtime.process_status(None).unwrap();
            if !status.is_running {
                break status;
            }
            if Instant::now() >= deadline {
                let stderr_dump = {
                    let state = runtime.state.lock().unwrap();
                    format!(
                        "startup_logs={:?}, runtime_stderr={:?}, crash_stderr={:?}, stderr_eof={}",
                        state.startup_logs, state.runtime_stderr, state.crash_stderr, state.stderr_eof
                    )
                };
                let _ = runtime.stop_sing_box(true, None);
                let _ = fs::remove_dir_all(&work_dir);
                panic!("timed out waiting for fake sing-box process to exit; {stderr_dump}");
            }
            thread::sleep(Duration::from_millis(50));
        };

        let _ = runtime.stop_sing_box(true, None);
        let _ = fs::remove_dir_all(&work_dir);

        assert!(final_status.has_process);
        assert!(!final_status.is_running);
        assert_eq!(final_status.exit_code, Some(2));
        let error = final_status.error.expect("expected panic error text");
        assert!(
            error.starts_with("panic: runtime error: invalid memory address or nil pointer dereference\n"),
            "unexpected error: {error}"
        );
        assert!(error.contains("\t/build/protocol/vless/outbound.go:123 +0x45"));
        assert!(!error.contains("INFO[0000] sing-box started"));
    }
}
