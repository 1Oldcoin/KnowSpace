//! 待办提醒：冷启动补发 + `/api/todos/events` SSE 长连接 + 断线重连。
//!
//! 原 Electron 实现用 `fetch` 而不是 `EventSource`，因为渲染进程拿不到令牌。
//! 现在令牌留在 Rust 侧，直接由壳来订阅，语义保持不变。

use std::sync::Arc;
use std::time::Duration;

use futures_util::StreamExt;
use serde::Deserialize;
use tauri::AppHandle;
use tauri_plugin_notification::NotificationExt;

use crate::state::{log, AppState, TOKEN_HEADER};
use crate::todo_tasks;

/// 提醒卡片。字段与 API 的 `/api/todos/due` 响应一致。
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Notice {
    title: String,
    notes: Option<String>,
    event_time: Option<String>,
    end_time: Option<String>,
    occurrence: Option<String>,
}

/// 启动提醒循环；重复调用会先停掉旧任务。
pub fn start(app: &AppHandle, state: &Arc<AppState>) {
    stop(state);
    let app = app.clone();
    let task_state = state.clone();
    let handle = tauri::async_runtime::spawn(async move { run(app, task_state).await });
    *state.reminder_task.lock().unwrap() = Some(handle);
}

/// 停止提醒循环。
pub fn stop(state: &Arc<AppState>) {
    if let Some(handle) = state.reminder_task.lock().unwrap().take() {
        handle.abort();
    }
}

async fn run(app: AppHandle, state: Arc<AppState>) {
    let mut delay = 2_000u64;

    loop {
        if state.quitting.load(std::sync::atomic::Ordering::SeqCst) {
            break;
        }

        if let Some(url) = state.backend_url() {
            catch_up(&app, &state, &url).await;
            todo_tasks::sync(&app, &state).await;

            match stream_once(&app, &state, &url).await {
                Ok(()) => delay = 2_000,
                Err(error) => {
                    if !state.quitting.load(std::sync::atomic::Ordering::SeqCst) {
                        log(&format!("reminder stream interrupted: {error}"));
                    }
                }
            }
        }

        if state.quitting.load(std::sync::atomic::Ordering::SeqCst) {
            break;
        }
        tokio::time::sleep(Duration::from_millis(delay)).await;
        delay = (delay * 2).min(30_000);
    }
}

/// 第二实例/后台拉起时立即补一次；供 main 模块调用。
pub async fn catch_up_now(app: &AppHandle, state: &Arc<AppState>) {
    if let Some(url) = state.backend_url() {
        catch_up(app, state, &url).await;
    }
}

/// 把已经到点但没人弹过的提醒取回来。
async fn catch_up(app: &AppHandle, state: &Arc<AppState>, url: &str) {
    let mut request = state
        .http
        .get(format!("{url}/api/todos/due"))
        .timeout(Duration::from_secs(10));
    if let Some(token) = state.token() {
        request = request.header(TOKEN_HEADER, token);
    }

    match request.send().await {
        Ok(response) if response.status().is_success() => {
            match response.json::<Vec<Notice>>().await {
                Ok(notices) if !notices.is_empty() => {
                    log(&format!("reminder catch-up delivered {} item(s)", notices.len()));
                    for notice in notices {
                        show_notice(app, state, notice).await;
                    }
                }
                Ok(_) => {}
                Err(error) => log(&format!("reminder catch-up decode failed: {error}")),
            }
        }
        Ok(response) => log(&format!(
            "reminder catch-up skipped: HTTP {}",
            response.status()
        )),
        Err(error) => log(&format!("reminder catch-up failed: {error}")),
    }
}

/// 挂上 SSE 长连接；连接断开时返回错误，由上层退避重连。
async fn stream_once(app: &AppHandle, state: &Arc<AppState>, url: &str) -> Result<(), String> {
    let mut request = state
        .http
        .get(format!("{url}/api/todos/events"))
        .timeout(Duration::from_secs(24 * 60 * 60));
    if let Some(token) = state.token() {
        request = request.header(TOKEN_HEADER, token);
    }

    let response = request.send().await.map_err(|error| error.to_string())?;
    if !response.status().is_success() {
        return Err(format!("stream responded {}", response.status()));
    }

    log("reminder stream connected");
    let mut stream = response.bytes_stream();
    let mut buffer: Vec<u8> = Vec::new();

    while let Some(chunk) = stream.next().await {
        let bytes = chunk.map_err(|error| error.to_string())?;
        buffer.extend_from_slice(&bytes);

        while let Some(position) = buffer.windows(2).position(|window| window == b"\n\n") {
            let frame: Vec<u8> = buffer.drain(..position + 2).collect();
            let text = String::from_utf8_lossy(&frame);
            let payload = text
                .lines()
                .filter_map(|line| line.strip_prefix("data:"))
                .map(str::trim)
                .collect::<Vec<_>>()
                .join("\n");

            if payload.is_empty() {
                continue;
            }
            match serde_json::from_str::<Notice>(&payload) {
                Ok(notice) => show_notice(app, state, notice).await,
                Err(error) => log(&format!("bad reminder frame: {error}")),
            }
        }
    }

    Ok(())
}

async fn show_notice(app: &AppHandle, state: &Arc<AppState>, notice: Notice) {
    if notice.title.trim().is_empty() {
        return;
    }
    if state.is_muted() {
        log(&format!("reminder suppressed (muted): {}", notice.title));
        return;
    }

    let time = match (notice.event_time.as_deref(), notice.end_time.as_deref()) {
        (Some(start), Some(end)) => format!("{start}–{end}"),
        (Some(start), None) => start.to_string(),
        _ => String::new(),
    };
    let body = match notice.notes.as_deref() {
        Some(notes) if !notes.is_empty() && !time.is_empty() => format!("{time} · {notes}"),
        Some(notes) if !notes.is_empty() => notes.to_string(),
        _ => time,
    };

    match app
        .notification()
        .builder()
        .title(&notice.title)
        .body(&body)
        .show()
    {
        Ok(()) => log(&format!(
            "reminder shown: {} @ {}",
            notice.title,
            notice.occurrence.as_deref().unwrap_or("now")
        )),
        Err(error) => log(&format!("notification failed: {error}")),
    }

    // 响应处理完，堆顶已经变了：把计划任务重新武装到下一条。
    todo_tasks::sync(app, state).await;
}
