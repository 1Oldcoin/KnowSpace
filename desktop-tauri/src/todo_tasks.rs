//! Windows 计划任务：应用没在跑时也能到点拉起提醒。
//!
//! 与原 `todoTasks.js` 完全同构：一条固定名任务、XML 定义、UTF-16LE + BOM、
//! `InteractiveToken` + `LeastPrivilege`（不弹 UAC）。任何失败都只降级为
//! “仅在应用运行时提醒”，不阻断其它功能。

use std::path::Path;
use std::process::Command;
use std::sync::Arc;
use std::time::Duration;

use chrono::{DateTime, Local};
use serde::Deserialize;
use tauri::AppHandle;

use crate::state::{log, AppState, API_EXE_NAME, TODO_TASK_NAME, TOKEN_HEADER};

#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct NextWake {
    next_at: Option<String>,
    count: u32,
}

/// 让计划任务与当前堆顶保持一致。
pub async fn sync(_app: &AppHandle, state: &Arc<AppState>) {
    if !cfg!(windows) {
        return;
    }
    if cfg!(debug_assertions) && std::env::var("MAF_FORCE_TODO_TASK").as_deref() != Ok("1") {
        return;
    }

    let Some(url) = state.backend_url() else {
        return;
    };

    let mut request = state
        .http
        .get(format!("{url}/api/todos/next-wake"))
        .timeout(Duration::from_secs(5));
    if let Some(token) = state.token() {
        request = request.header(TOKEN_HEADER, token);
    }

    let response = match request.send().await {
        Ok(response) => response,
        Err(error) => {
            log(&format!("todo task sync failed: {error}"));
            return;
        }
    };
    if !response.status().is_success() {
        log(&format!(
            "todo task sync skipped: HTTP {}",
            response.status()
        ));
        return;
    }

    let summary: NextWake = match response.json().await {
        Ok(value) => value,
        Err(error) => {
            log(&format!("todo task sync decode failed: {error}"));
            return;
        }
    };

    let Some(next_at) = summary.next_at else {
        remove_task().await;
        return;
    };
    if summary.count == 0 {
        remove_task().await;
        return;
    }

    let Ok(target) = DateTime::parse_from_rfc3339(&next_at) else {
        log(&format!("todo task skipped: unparsable nextAt \"{next_at}\""));
        return;
    };
    let target = target.with_timezone(&Local);
    if target <= Local::now() {
        log(&format!("todo task skipped: nextAt {next_at} is not in the future"));
        return;
    }

    let xml_path = state.paths.todo_task_xml();
    if let Some(parent) = xml_path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let xml = build_xml(
        &target.format("%Y-%m-%dT%H:%M:%S").to_string(),
        &std::env::current_exe()
            .map(|path| path.display().to_string())
            .unwrap_or_else(|_| API_EXE_NAME.to_string()),
    );

    if let Err(error) = write_utf16le(&xml_path, &xml) {
        log(&format!("todo task xml write failed: {error}"));
        return;
    }

    let path_arg = xml_path.display().to_string();
    let result = tokio::task::spawn_blocking(move || {
        Command::new("schtasks.exe")
            .args([
                "/Create",
                "/TN",
                TODO_TASK_NAME,
                "/XML",
                path_arg.as_str(),
                "/F",
            ])
            .output()
    })
    .await;

    match result {
        Ok(Ok(output)) if output.status.success() => log(&format!(
            "todo task armed for {} ({} pending)",
            target.format("%Y-%m-%dT%H:%M:%S"),
            summary.count
        )),
        Ok(Ok(output)) => log(&format!(
            "todo task create failed (code={:?}): {}",
            output.status.code(),
            String::from_utf8_lossy(&output.stderr)
        )),
        Ok(Err(error)) => log(&format!("todo task create failed: {error}")),
        Err(error) => log(&format!("todo task create join failed: {error}")),
    }
}

async fn remove_task() {
    let result = tokio::task::spawn_blocking(|| {
        Command::new("schtasks.exe")
            .args(["/Delete", "/TN", TODO_TASK_NAME, "/F"])
            .output()
    })
    .await;

    match result {
        Ok(Ok(output)) if output.status.success() => log("todo task removed"),
        Ok(Ok(output)) => log(&format!(
            "todo task delete exit code={:?}",
            output.status.code()
        )),
        Ok(Err(error)) => log(&format!("todo task delete failed: {error}")),
        Err(error) => log(&format!("todo task delete join failed: {error}")),
    }
}

fn build_xml(start_boundary: &str, command: &str) -> String {
    let escape = |value: &str| {
        value
            .replace('&', "&amp;")
            .replace('<', "&lt;")
            .replace('>', "&gt;")
            .replace('"', "&quot;")
    };

    [
        "<?xml version=\"1.0\" encoding=\"UTF-16\"?>",
        "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">",
        "  <RegistrationInfo>",
        "    <Description>知间：下一条待办提醒</Description>",
        "  </RegistrationInfo>",
        "  <Triggers>",
        "    <TimeTrigger>",
        &format!("      <StartBoundary>{}</StartBoundary>", escape(start_boundary)),
        "      <Enabled>true</Enabled>",
        "    </TimeTrigger>",
        "  </Triggers>",
        "  <Settings>",
        "    <StartWhenAvailable>true</StartWhenAvailable>",
        "    <WakeToRun>false</WakeToRun>",
        "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>",
        "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>",
        "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>",
        "    <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>",
        "  </Settings>",
        "  <Actions Context=\"Author\">",
        "    <Exec>",
        &format!("      <Command>{}</Command>", escape(command)),
        "      <Arguments>--background</Arguments>",
        "    </Exec>",
        "  </Actions>",
        "  <Principals>",
        "    <Principal id=\"Author\">",
        "      <LogonType>InteractiveToken</LogonType>",
        "      <RunLevel>LeastPrivilege</RunLevel>",
        "    </Principal>",
        "  </Principals>",
        "</Task>",
        "",
    ]
    .join("\r\n")
}

fn write_utf16le(path: &Path, text: &str) -> std::io::Result<()> {
    let mut bytes = vec![0xFF, 0xFE];
    for unit in text.encode_utf16() {
        bytes.extend_from_slice(&unit.to_le_bytes());
    }
    std::fs::write(path, bytes)
}
