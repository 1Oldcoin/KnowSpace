//! .NET sidecar 的生命周期：发现、拉起、就绪、看护、恢复与停止。
//!
//! 行为与原 Electron 主进程保持一致，尤其保留三条“不能省”的约束：
//! 1. 绝不与另一个后端并存（会抢同一个便携 PostgreSQL 与数据目录）；
//! 2. 关窗不关后端时，sidecar 必须脱离父进程继续存活；
//! 3. 主动停止前先让便携 PostgreSQL 干净退出，避免残留 postmaster.pid。

use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Duration;

use serde::Deserialize;
use tauri::{AppHandle, Manager};
use tauri_plugin_dialog::DialogExt;

use crate::state::{
    log, AppState, API_EXE_NAME, HEALTH_TIMEOUT_MS, READY_TIMEOUT_MS, SHUTDOWN_TIMEOUT_MS,
    TOKEN_HEADER,
};
use crate::{reminders, updater, window};

const WATCHDOG_INTERVAL: Duration = Duration::from_secs(15);
const PROBE_FAILURE_THRESHOLD: u32 = 3;
const HEALTH_FAILURE_THRESHOLD: u32 = 6;
const RECOVERY_COOLDOWN_MS: i64 = 5_000;
const RECOVERY_MAX_ATTEMPTS: u32 = 5;

/// 读取运行时发现文件里的 PID（用于“进程还活着但不应答”的判断）。
#[derive(Debug, Deserialize)]
struct RuntimeInfo {
    #[serde(rename = "processId")]
    process_id: Option<u32>,
}

/// 启动后的完整初始化流程。失败时弹框（后台启动只写日志）并退出。
pub fn start_initialization(app: AppHandle, state: Arc<AppState>, background: bool) {
    tauri::async_runtime::spawn(async move {
        if !background {
            window::set_splash_phase(&app, "正在启动知识库服务…");
        }

        if let Err(error) = ensure_backend(&app, &state).await {
            log(&format!("startup failed: {error}"));
            window::close_splash(&app);
            if !background {
                let app_for_dialog = app.clone();
                let message = error.clone();
                let _ = tauri::async_runtime::spawn_blocking(move || {
                    app_for_dialog
                        .dialog()
                        .message(message)
                        .title("启动失败")
                        .blocking_show();
                })
                .await;
            }
            state.quitting.store(true, Ordering::SeqCst);
            if state.backend_owned.load(Ordering::SeqCst) {
                stop_api(&app, &state).await;
            }
            app.exit(1);
            return;
        }

        if !background {
            window::set_splash_phase(&app, "正在载入界面…");
        }
        reminders::start(&app, &state);
        updater::start_periodic(app.clone(), state.clone());
        start_watchdog(app.clone(), state.clone());

        if background {
            log("background launch: tray only, no main window");
        } else {
            // 窗口在这一刻才创建；启动画面由窗口的 page-load 回调关闭，
            // 否则从“关掉启动画面”到“页面真正画出来”之间会闪一段空白。
            window::show_main_window(&app, &state, None);
        }

        log(&format!(
            "API ready at {} ({})",
            state.backend_url().unwrap_or_default(),
            if state.backend_owned.load(Ordering::SeqCst) {
                "spawned"
            } else {
                "attached"
            }
        ));
    });
}

/// 确保有一个可用后端：先接管，再考虑拉起；失败返回中文原因。
pub async fn ensure_backend(app: &AppHandle, state: &Arc<AppState>) -> Result<(), String> {
    if attach_existing(state).await.is_some() {
        return Ok(());
    }

    // 运行时文件指向的进程还活着但探活失败：可能只是数据库 checkpoint / GC。
    // 这时绝不能拉起第二个实例，给它一个宽限期。
    if let Some(info) = crate::state::read_json_file(&state.paths.runtime_info_path())
        .and_then(|value| serde_json::from_value::<RuntimeInfo>(value).ok())
    {
        if info.process_id.is_some_and(process_alive) {
            log(&format!(
                "runtime file points at live pid={} but no response; waiting for it",
                info.process_id.unwrap_or(0)
            ));
            for _ in 0..5 {
                tokio::time::sleep(Duration::from_secs(2)).await;
                if attach_existing(state).await.is_some() {
                    return Ok(());
                }
            }
            return Err(format!(
                "已有后端进程（pid={}）但不响应请求；为避免两个实例争抢数据库，不再启动第二个。",
                info.process_id.unwrap_or(0)
            ));
        }
    }

    let exe = resolve_api_executable(app).ok_or_else(|| {
        format!(
            "未找到 {API_EXE_NAME}。请先执行 scripts\\Publish-Portable.ps1，或设置 MAF_API_EXE 指向已发布的可执行文件。"
        )
    })?;

    let ready = state.paths.ready_file_path();
    let _ = std::fs::remove_file(&ready);

    let token = random_token();
    state.set_token(Some(token.clone()));
    state.backend_owned.store(true, Ordering::SeqCst);
    state.intentional_stop.store(false, Ordering::SeqCst);

    let listen = choose_listen_url(state, &exe);
    let child = spawn_api(state, &exe, &ready, &listen, &token).map_err(|error| {
        format!("无法启动 {API_EXE_NAME}：{error}")
    })?;

    let pid = child.id();
    log(&format!("starting API sidecar on {listen} (pid={pid})"));
    *state.child.lock().unwrap() = Some(child);
    state.backend_pid.store(pid, Ordering::SeqCst);

    spawn_child_watcher(app.clone(), state.clone(), pid);

    let url = wait_for_ready(&ready).await?;
    state.set_backend_url(Some(url.clone()));
    wait_for_health(state, &url, &token).await?;
    log(&format!("health ok at {url}"));
    Ok(())
}

/// 读发现文件并探活；成功则接管（不 spawn）。
pub async fn attach_existing(state: &Arc<AppState>) -> Option<String> {
    let info = crate::state::read_json_file(&state.paths.runtime_info_path())?;
    let url = info.get("url")?.as_str()?.to_string();
    if !url.starts_with("http://127.0.0.1:") {
        return None;
    }

    let token = std::fs::read_to_string(state.paths.runtime_token_path())
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty());

    let probe = probe_backend(state, &url, token.as_deref()).await?;
    let pid = probe
        .get("processId")
        .and_then(|value| value.as_u64())
        .unwrap_or(0) as u32;

    state.set_backend_url(Some(url.clone()));
    state.set_token(token);
    state.backend_owned.store(false, Ordering::SeqCst);
    state.backend_pid.store(pid, Ordering::SeqCst);
    log(&format!("attached to running API at {url} (pid={pid})"));
    Some(url)
}

fn resolve_api_executable(app: &AppHandle) -> Option<PathBuf> {
    if let Ok(value) = std::env::var("MAF_API_EXE") {
        let path = PathBuf::from(value);
        if path.is_file() {
            return Some(path);
        }
    }

    let mut candidates = Vec::new();
    if let Ok(resource) = app.path().resource_dir() {
        candidates.push(resource.join("api").join(API_EXE_NAME));
    }
    if let Ok(cwd) = std::env::current_dir() {
        candidates.push(cwd.join("publish").join("desktop").join(API_EXE_NAME));
        candidates.push(
            cwd.join("..")
                .join("publish")
                .join("desktop")
                .join(API_EXE_NAME),
        );
        candidates.push(
            cwd.join("..")
                .join("..")
                .join("publish")
                .join("desktop")
                .join(API_EXE_NAME),
        );
    }
    candidates.into_iter().find(|path| path.is_file())
}

/// 决定监听地址：专属端口可用就用，被占用则用相邻确定性端口，最后才随机。
fn choose_listen_url(state: &Arc<AppState>, exe: &Path) -> String {
    let fixed = std::env::var("MAF_FIXED_LOCAL_PORT")
        .ok()
        .and_then(|value| value.trim().parse::<u16>().ok())
        .or_else(|| read_persisted_port(state))
        .or_else(|| read_appsettings_port(exe))
        .unwrap_or(0);

    if fixed == 0 {
        log("using a random loopback port");
        return "http://127.0.0.1:0".into();
    }

    for offset in 0..=16u32 {
        let candidate = u32::from(fixed) + offset;
        if candidate == 0 || candidate > u32::from(u16::MAX) {
            continue;
        }
        let candidate = candidate as u16;
        if can_bind(candidate) {
            if offset == 0 {
                log(&format!("using fixed local port {candidate}"));
            } else {
                log(&format!(
                    "fixed local port {fixed} is in use; using deterministic fallback port {candidate}"
                ));
            }
            persist_port(state, candidate);
            return format!("http://127.0.0.1:{candidate}");
        }
    }

    log(&format!(
        "fixed local port {fixed} and its 16 neighbours are all in use; falling back to a random loopback port"
    ));
    "http://127.0.0.1:0".into()
}

fn read_persisted_port(state: &Arc<AppState>) -> Option<u16> {
    let value = crate::state::read_json_file(&state.paths.local_port_path())?;
    value
        .get("port")
        .and_then(|value| value.as_u64())
        .and_then(|value| u16::try_from(value).ok())
        .filter(|value| *value > 0)
}

fn read_appsettings_port(exe: &Path) -> Option<u16> {
    let settings_path = exe.parent()?.join("appsettings.json");
    let text = std::fs::read_to_string(settings_path).ok()?;
    let value: serde_json::Value = serde_json::from_str(&text).ok()?;
    value
        .get("Server")
        .and_then(|server| server.get("FixedLocalPort"))
        .and_then(|port| port.as_u64())
        .and_then(|port| u16::try_from(port).ok())
        .filter(|port| *port > 0)
}

fn persist_port(state: &Arc<AppState>, port: u16) {
    let path = state.paths.local_port_path();
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let body = serde_json::json!({ "port": port });
    if let Err(error) = std::fs::write(&path, body.to_string()) {
        log(&format!("persist local port failed: {error}"));
    }
}

fn can_bind(port: u16) -> bool {
    std::net::TcpListener::bind(("127.0.0.1", port)).is_ok()
}

fn random_token() -> String {
    use rand::RngCore;
    let mut bytes = [0u8; 32];
    rand::rngs::OsRng.fill_bytes(&mut bytes);
    hex::encode(bytes)
}

fn spawn_api(
    state: &Arc<AppState>,
    exe: &Path,
    ready: &Path,
    listen: &str,
    token: &str,
) -> std::io::Result<Child> {
    let logs = state.paths.logs_dir();
    let _ = std::fs::create_dir_all(&logs);
    let console_path = logs.join("api-console.log");
    if std::fs::metadata(&console_path).is_ok_and(|meta| meta.len() > 2 * 1024 * 1024) {
        let _ = std::fs::remove_file(&console_path);
    }
    let file = std::fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(&console_path)?;
    let stderr = file.try_clone()?;

    let mut command = Command::new(exe);
    command
        .arg("--urls")
        .arg(listen)
        .arg("--no-browser")
        .arg("--desktop-ready-file")
        .arg(ready)
        .arg("--desktop-data-root")
        .arg(&state.paths.data_root)
        .current_dir(exe.parent().unwrap_or_else(|| Path::new(".")))
        .env("DESKTOP_API_TOKEN", token)
        .env("DESKTOP_STRICT_CSP", "1")
        .stdin(Stdio::null())
        .stdout(Stdio::from(file))
        .stderr(Stdio::from(stderr));

    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        // DETACHED_PROCESS | CREATE_NO_WINDOW：关窗不关后端时子进程要能独立存活。
        command.creation_flags(0x0000_0008 | 0x0800_0000);
    }

    command.spawn()
}

async fn wait_for_ready(ready: &Path) -> Result<String, String> {
    let deadline = std::time::Instant::now() + Duration::from_millis(READY_TIMEOUT_MS);
    while std::time::Instant::now() < deadline {
        if let Some(value) = crate::state::read_json_file(ready) {
            if let Some(url) = value.get("url").and_then(|url| url.as_str()) {
                if !url.is_empty() {
                    log(&format!("ready file detected: {url}"));
                    return Ok(url.to_string());
                }
            }
        }
        tokio::time::sleep(Duration::from_millis(60)).await;
    }
    Err("等待 API 就绪超时（ready 文件未出现）。".into())
}

async fn wait_for_health(state: &Arc<AppState>, url: &str, token: &str) -> Result<(), String> {
    let deadline = std::time::Instant::now() + Duration::from_millis(HEALTH_TIMEOUT_MS);
    while std::time::Instant::now() < deadline {
        if probe_health(state, url, Some(token)).await {
            return Ok(());
        }
        tokio::time::sleep(Duration::from_millis(120)).await;
    }
    Err("API 健康检查超时。".into())
}

async fn probe_backend(
    state: &Arc<AppState>,
    url: &str,
    token: Option<&str>,
) -> Option<serde_json::Value> {
    let mut request = state
        .http
        .get(format!("{url}/api/desktop/info"))
        .timeout(Duration::from_secs(3));
    if let Some(token) = token {
        request = request.header(TOKEN_HEADER, token);
    }
    let response = request.send().await.ok()?;
    if !response.status().is_success() {
        return None;
    }
    response.json().await.ok()
}

async fn probe_health(state: &Arc<AppState>, url: &str, token: Option<&str>) -> bool {
    let mut request = state
        .http
        .get(format!("{url}/api/health"))
        .timeout(Duration::from_secs(8));
    if let Some(token) = token {
        request = request.header(TOKEN_HEADER, token);
    }
    request
        .send()
        .await
        .map(|response| response.status().is_success())
        .unwrap_or(false)
}

fn spawn_child_watcher(app: AppHandle, state: Arc<AppState>, initial_pid: u32) {
    tauri::async_runtime::spawn(async move {
        let mut watched_pid = initial_pid;
        loop {
            tokio::time::sleep(Duration::from_secs(1)).await;
            if state.quitting.load(Ordering::SeqCst) {
                break;
            }

            let exited = {
                let mut guard = state.child.lock().unwrap();
                match guard.as_mut() {
                    Some(child) => {
                        let pid = child.id();
                        if pid != watched_pid {
                            watched_pid = pid;
                        }
                        match child.try_wait() {
                            Ok(Some(status)) => {
                                *guard = None;
                                state.backend_pid.store(0, Ordering::SeqCst);
                                Some(status.code())
                            }
                            _ => None,
                        }
                    }
                    None => None,
                }
            };

            if let Some(code) = exited {
                log(&format!("API sidecar exited (code={code:?})"));
                if state.quitting.load(Ordering::SeqCst)
                    || state.intentional_stop.load(Ordering::SeqCst)
                {
                    continue;
                }
                recover_backend(&app, &state, "后端进程意外退出", true).await;
            }
        }
    });
}

fn start_watchdog(app: AppHandle, state: Arc<AppState>) {
    tauri::async_runtime::spawn(async move {
        loop {
            tokio::time::sleep(WATCHDOG_INTERVAL).await;
            if state.quitting.load(Ordering::SeqCst)
                || state.intentional_stop.load(Ordering::SeqCst)
                || state.recovery_in_flight.load(Ordering::SeqCst)
            {
                continue;
            }
            let Some(url) = state.backend_url() else {
                continue;
            };
            let token = state.token();

            if probe_backend(&state, &url, token.as_deref()).await.is_some() {
                state.probe_failures.store(0, Ordering::SeqCst);
                if probe_health(&state, &url, token.as_deref()).await {
                    state.health_failures.store(0, Ordering::SeqCst);
                    continue;
                }

                let failures = state.health_failures.fetch_add(1, Ordering::SeqCst) + 1;
                log(&format!(
                    "watchdog: health failed ({failures}/{HEALTH_FAILURE_THRESHOLD})"
                ));
                if failures >= HEALTH_FAILURE_THRESHOLD {
                    state.health_failures.store(0, Ordering::SeqCst);
                    recover_backend(&app, &state, "数据库连接不可用", true).await;
                }
                continue;
            }

            state.health_failures.store(0, Ordering::SeqCst);
            let failures = state.probe_failures.fetch_add(1, Ordering::SeqCst) + 1;
            log(&format!(
                "watchdog: probe failed ({failures}/{PROBE_FAILURE_THRESHOLD})"
            ));
            if failures >= PROBE_FAILURE_THRESHOLD {
                state.probe_failures.store(0, Ordering::SeqCst);
                recover_backend(&app, &state, "长时间没有响应", true).await;
            }
        }
    });
}

async fn recover_backend(
    app: &AppHandle,
    state: &Arc<AppState>,
    reason: &str,
    allow_spawn: bool,
) {
    if state.quitting.load(Ordering::SeqCst)
        || state.intentional_stop.load(Ordering::SeqCst)
        || state
            .recovery_in_flight
            .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
            .is_err()
    {
        return;
    }

    let result = recover_inner(app, state, reason, allow_spawn).await;
    state.recovery_in_flight.store(false, Ordering::SeqCst);
    if let Err(error) = result {
        log(&format!("recovery failed: {error}"));
    }
}

async fn recover_inner(
    app: &AppHandle,
    state: &Arc<AppState>,
    reason: &str,
    allow_spawn: bool,
) -> Result<(), String> {
    let since_last = crate::state::now_ms() - state.last_recovery_ms.load(Ordering::SeqCst);
    if since_last < RECOVERY_COOLDOWN_MS {
        tokio::time::sleep(Duration::from_millis(
            (RECOVERY_COOLDOWN_MS - since_last) as u64,
        ))
        .await;
    }
    state
        .last_recovery_ms
        .store(crate::state::now_ms(), Ordering::SeqCst);

    let attempts = state.recovery_attempts.fetch_add(1, Ordering::SeqCst) + 1;
    if attempts > RECOVERY_MAX_ATTEMPTS {
        log(&format!("recovery: giving up after {attempts} attempts"));
        let message = format!(
            "{reason}。已自动重试 {attempts} 次仍未成功。\n\n日志：{}\n\n请确认没有安全软件拦截后端进程，然后重新启动应用。",
            state.paths.logs_dir().display()
        );
        let app_for_dialog = app.clone();
        let _ = tauri::async_runtime::spawn_blocking(move || {
            app_for_dialog
                .dialog()
                .message(message)
                .title("知识库服务无法恢复")
                .blocking_show();
        })
        .await;
        return Ok(());
    }

    log(&format!("recovery attempt {attempts}: {reason}"));

    if attach_existing(state).await.is_none() {
        if !allow_spawn {
            return Ok(());
        }
        ensure_backend(app, state).await?;
    }

    state.probe_failures.store(0, Ordering::SeqCst);
    state.health_failures.store(0, Ordering::SeqCst);
    state.recovery_attempts.store(0, Ordering::SeqCst);

    // 代理的端口不变，前端不需要重新导航；只要把窗口叫回前台。
    window::show_main_window(app, state, None);
    log(&format!(
        "recovery succeeded, backend at {}",
        state.backend_url().unwrap_or_default()
    ));
    Ok(())
}

/// 主动停止后端：先请求优雅退出，超时则先停便携库再强杀。
pub async fn stop_api(app: &AppHandle, state: &Arc<AppState>) {
    if state.backend_url().is_none() {
        return;
    }
    state.intentional_stop.store(true, Ordering::SeqCst);

    if let Some(url) = state.backend_url() {
        let mut request = state
            .http
            .post(format!("{url}/api/desktop/shutdown"))
            .timeout(Duration::from_secs(5));
        if let Some(token) = state.token() {
            request = request.header(TOKEN_HEADER, token);
        }
        if let Err(error) = request.send().await {
            log(&format!("shutdown request failed: {error}"));
        } else {
            log("shutdown requested");
        }
    }

    let mut child = state.child.lock().unwrap().take();
    if !state.backend_owned.load(Ordering::SeqCst) {
        return;
    }
    let Some(child_ref) = child.as_mut() else {
        return;
    };

    let deadline = std::time::Instant::now() + Duration::from_millis(SHUTDOWN_TIMEOUT_MS);
    while std::time::Instant::now() < deadline {
        match child_ref.try_wait() {
            Ok(Some(_)) => {
                log("API sidecar stopped gracefully");
                state.backend_pid.store(0, Ordering::SeqCst);
                return;
            }
            _ => tokio::time::sleep(Duration::from_millis(150)).await,
        }
    }

    log("API sidecar did not stop in time; stopping PostgreSQL then killing");
    stop_portable_postgres(app).await;
    let _ = child_ref.kill();
    state.backend_pid.store(0, Ordering::SeqCst);
}

/// 同步停便携 PostgreSQL（最长 90 秒），失败只记日志。
async fn stop_portable_postgres(app: &AppHandle) {
    let Some(exe) = resolve_api_executable(app) else {
        return;
    };

    let mut child = match Command::new(&exe)
        .arg("--stop-portable-postgres")
        .current_dir(exe.parent().unwrap_or_else(|| Path::new(".")))
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
    {
        Ok(child) => child,
        Err(error) => {
            log(&format!("portable PostgreSQL stop hook failed: {error}"));
            return;
        }
    };

    let deadline = std::time::Instant::now() + Duration::from_secs(90);
    while std::time::Instant::now() < deadline {
        match child.try_wait() {
            Ok(Some(status)) => {
                log(&format!(
                    "portable PostgreSQL stop hook exited (code={:?})",
                    status.code()
                ));
                return;
            }
            _ => tokio::time::sleep(Duration::from_millis(150)).await,
        }
    }

    let _ = child.kill();
    log("portable PostgreSQL stop hook timed out");
}

#[cfg(windows)]
fn process_alive(pid: u32) -> bool {
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::System::Threading::{
        GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    };

    // STILL_ACTIVE = 259（STATUS_PENDING）；windows-sys 没有导出该常量。
    const STILL_ACTIVE: u32 = 259;

    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if handle.is_null() {
            return false;
        }
        let mut code = 0u32;
        let ok = GetExitCodeProcess(handle, &mut code);
        CloseHandle(handle);
        ok != 0 && code == STILL_ACTIVE
    }
}

#[cfg(not(windows))]
fn process_alive(_pid: u32) -> bool {
    false
}
