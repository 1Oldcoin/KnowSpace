//! 渲染进程可调用的命令白名单。
//!
//! 与 Electron preload 暴露的 `desktopHost` 一一对应；令牌、文件系统、进程控制
//! 都不在这里出现。

use std::sync::atomic::Ordering;
use std::sync::Arc;

use chrono::TimeZone;
use serde::Serialize;
use tauri::{AppHandle, State};
use tauri_plugin_opener::OpenerExt;

use crate::state::{AppState, Prefs, PrefsPatch, UpdateState};
use crate::{todo_tasks, tray, updater, window};

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AppInfo {
    pub version: String,
    /// 保留字段名以兼容前端；值改为桌面运行时名称。
    pub electron: String,
    pub platform: String,
    pub packaged: bool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BackendState {
    pub mode: &'static str,
    pub process_id: Option<u32>,
    pub stop_backend_on_exit: bool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ReminderState {
    pub muted: bool,
    pub muted_until: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct ActionResult {
    pub ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

#[tauri::command]
pub fn desktop_app_info(state: State<'_, Arc<AppState>>) -> AppInfo {
    AppInfo {
        version: state.app_version.clone(),
        electron: "Tauri 2".into(),
        platform: "win32".into(),
        packaged: !cfg!(debug_assertions),
    }
}

#[tauri::command]
pub fn desktop_open_external(app: AppHandle, url: String) {
    if !(url.starts_with("http://") || url.starts_with("https://")) {
        return;
    }
    if let Err(error) = app.opener().open_url(&url, None::<&str>) {
        crate::state::log(&format!("open external failed: {error}"));
    }
}

#[tauri::command]
pub fn desktop_update_state(state: State<'_, Arc<AppState>>) -> UpdateState {
    updater::snapshot(state.inner())
}

#[tauri::command]
pub async fn desktop_update_check(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<UpdateState, String> {
    Ok(updater::check(&app, state.inner()).await)
}

#[tauri::command]
pub async fn desktop_update_download(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResult, String> {
    match updater::download(&app, state.inner()).await {
        Ok(_) => Ok(ActionResult {
            ok: true,
            error: None,
        }),
        Err(error) => Ok(ActionResult {
            ok: false,
            error: Some(error),
        }),
    }
}

#[tauri::command]
pub async fn desktop_update_install(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResult, String> {
    match updater::install(&app, state.inner()).await {
        Ok(()) => Ok(ActionResult {
            ok: true,
            error: None,
        }),
        Err(error) => Ok(ActionResult {
            ok: false,
            error: Some(error),
        }),
    }
}

#[tauri::command]
pub fn desktop_backend_state(state: State<'_, Arc<AppState>>) -> BackendState {
    let pid = state.backend_pid.load(Ordering::SeqCst);
    BackendState {
        mode: if state.backend_owned.load(Ordering::SeqCst) {
            "spawned"
        } else {
            "attached"
        },
        process_id: (pid > 0).then_some(pid),
        stop_backend_on_exit: state.prefs().stop_backend_on_exit,
    }
}

#[tauri::command]
pub fn desktop_prefs_get(state: State<'_, Arc<AppState>>) -> Prefs {
    state.prefs()
}

#[tauri::command]
pub fn desktop_prefs_set(state: State<'_, Arc<AppState>>, patch: PrefsPatch) -> Prefs {
    state.patch_prefs(patch)
}

#[tauri::command]
pub fn desktop_window_show(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    view: Option<String>,
) {
    window::show_main_window(&app, state.inner(), view.as_deref());
}

#[tauri::command]
pub fn desktop_reminders_state(state: State<'_, Arc<AppState>>) -> ReminderState {
    let muted = state.is_muted();
    let muted_until = if muted {
        chrono::Local
            .timestamp_millis_opt(state.muted_until_ms.load(Ordering::SeqCst))
            .single()
            .map(|value| value.to_rfc3339())
    } else {
        None
    };
    ReminderState {
        muted,
        muted_until,
    }
}

#[tauri::command]
pub fn desktop_reminders_mute(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    minutes: i64,
) -> ReminderState {
    let (muted, muted_until) = state.set_muted_minutes(minutes);
    crate::state::log(&format!(
        "reminders muted={muted} until={}",
        muted_until.clone().unwrap_or_else(|| "now".into())
    ));
    let _ = tray::refresh_menu(&app, state.inner());
    ReminderState {
        muted,
        muted_until,
    }
}

#[tauri::command]
pub fn desktop_todos_changed(app: AppHandle, state: State<'_, Arc<AppState>>) {
    let state = state.inner().clone();
    tauri::async_runtime::spawn(async move {
        todo_tasks::sync(&app, &state).await;
    });
}
