//! 自动更新：兼容现有 `latest.yml`（Electron 产物）与 `latest.json`（Tauri 产物）。
//!
//! 刻意没有使用 `tauri-plugin-updater`：它要求 minisign 公钥与新的 `latest.json`，
//! 会让已经在用 Electron 更新源的用户直接断更。这里沿用原来的发布资产：
//! 下载安装器 → 校验 sha512（有就校验）→ 先停后端 → 静默运行 NSIS → 退出。

use std::path::PathBuf;
use std::process::Command;
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Duration;

use base64::Engine;
use futures_util::StreamExt;
use sha2::{Digest, Sha512};
use tauri::{AppHandle, Emitter};
use tokio::io::AsyncWriteExt;

use crate::backend;
use crate::state::{log, AppState, UpdateState};

const DEFAULT_FEED: &str = "https://github.com/1Oldcoin/KnowSpace/releases/latest/download";
const FIRST_CHECK_DELAY: Duration = Duration::from_secs(20);
const RECHECK_INTERVAL: Duration = Duration::from_secs(6 * 60 * 60);

#[derive(Debug)]
struct Manifest {
    version: String,
    notes: Option<String>,
    asset_url: String,
    sha512: Option<String>,
}

/// 启动后延迟检查，之后每 6 小时复查一次。
pub fn start_periodic(app: AppHandle, state: Arc<AppState>) {
    if cfg!(debug_assertions) {
        mutate(&app, &state, |update| {
            update.phase = "disabled".into();
            update.error = Some("开发模式下不检查更新（用安装版验证）。".into());
        });
        return;
    }

    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(FIRST_CHECK_DELAY).await;
        loop {
            let _ = check(&app, &state).await;
            tokio::time::sleep(RECHECK_INTERVAL).await;
        }
    });
}

/// 当前更新状态。
pub fn snapshot(state: &Arc<AppState>) -> UpdateState {
    state.update.lock().unwrap().clone()
}

/// 检查更新；发现新版本会立即开始下载（与原行为一致）。
pub async fn check(app: &AppHandle, state: &Arc<AppState>) -> UpdateState {
    if cfg!(debug_assertions) {
        mutate(app, state, |update| {
            update.phase = "disabled".into();
            update.error = Some("开发模式下不检查更新（用安装版验证）。".into());
        });
        return snapshot(state);
    }

    mutate(app, state, |update| {
        update.phase = "checking".into();
        update.error = None;
    });

    let Some(base) = resolve_feed(state) else {
        mutate(app, state, |update| {
            update.phase = "error".into();
            update.error = Some("未配置更新源。".into());
        });
        return snapshot(state);
    };

    mutate(app, state, |update| {
        update.feed_url = Some(base.clone());
    });

    let manifest = match fetch_manifest(state, &base).await {
        Ok(manifest) => manifest,
        Err(error) => {
            log(&format!("update: check failed {error}"));
            mutate(app, state, |update| {
                update.phase = "error".into();
                update.error = Some(error);
            });
            return snapshot(state);
        }
    };

    if !is_newer(&manifest.version, &state.app_version) {
        log("update: up to date");
        mutate(app, state, |update| {
            update.phase = "up-to-date".into();
            update.version = None;
            update.percent = 0;
            update.error = None;
        });
        return snapshot(state);
    }

    log(&format!("update: available {}", manifest.version));
    mutate(app, state, |update| {
        update.phase = "available".into();
        update.version = Some(manifest.version.clone());
        update.release_notes = manifest.notes.clone();
        update.error = None;
        update.pending_url = Some(manifest.asset_url.clone());
        update.pending_sha512 = manifest.sha512.clone();
        update.pending_path = None;
    });

    if let Err(error) = download_inner(app, state).await {
        log(&format!("update: download failed {error}"));
        mutate(app, state, |update| {
            update.phase = "error".into();
            update.error = Some(error);
        });
    }

    snapshot(state)
}

/// 手动触发下载（正常流程里检查后会自动下载）。
pub async fn download(app: &AppHandle, state: &Arc<AppState>) -> Result<UpdateState, String> {
    download_inner(app, state).await?;
    Ok(snapshot(state))
}

/// 安装并退出：先停 API 与便携数据库，再交给安装器。
pub async fn install(app: &AppHandle, state: &Arc<AppState>) -> Result<(), String> {
    let (phase, path) = {
        let update = state.update.lock().unwrap();
        (update.phase.clone(), update.pending_path.clone())
    };
    if phase != "downloaded" {
        return Err("更新尚未下载完成。".into());
    }
    let Some(path) = path else {
        return Err("安装器路径丢失，请重新检查更新。".into());
    };

    log("update: stopping API before install");
    backend::stop_api(app, state).await;
    state.quitting.store(true, Ordering::SeqCst);

    let mut command = Command::new(&path);
    command.arg("/S");
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x0800_0000);
    }
    command
        .spawn()
        .map_err(|error| format!("无法启动安装器：{error}"))?;

    log("update: installer started; exiting");
    app.exit(0);
    Ok(())
}

fn resolve_feed(state: &Arc<AppState>) -> Option<String> {
    if let Ok(value) = std::env::var("MAF_UPDATE_URL") {
        let value = value.trim();
        if !value.is_empty() {
            return Some(value.to_string());
        }
    }

    let override_path = state.paths.user_data.join("update-feed.json");
    if let Some(value) = crate::state::read_json_file(&override_path) {
        if let Some(url) = value.get("url").and_then(|url| url.as_str()) {
            let url = url.trim();
            if !url.is_empty() {
                return Some(url.to_string());
            }
        }
    }

    Some(DEFAULT_FEED.to_string())
}

async fn fetch_manifest(state: &Arc<AppState>, base: &str) -> Result<Manifest, String> {
    let trimmed = base.trim_end_matches('/');
    if trimmed.ends_with(".json") {
        return fetch_json_manifest(state, trimmed).await;
    }
    if trimmed.ends_with(".yml") || trimmed.ends_with(".yaml") {
        return fetch_yml_manifest(state, trimmed, base).await;
    }

    match fetch_json_manifest(state, &format!("{trimmed}/latest.json")).await {
        Ok(manifest) => Ok(manifest),
        Err(json_error) => {
            log(&format!(
                "update: latest.json unavailable ({json_error}); trying latest.yml"
            ));
            fetch_yml_manifest(state, &format!("{trimmed}/latest.yml"), base).await
        }
    }
}

async fn fetch_json_manifest(state: &Arc<AppState>, url: &str) -> Result<Manifest, String> {
    let response = state
        .http
        .get(url)
        .timeout(Duration::from_secs(20))
        .send()
        .await
        .map_err(|error| format!("无法访问更新源：{error}"))?;
    if !response.status().is_success() {
        return Err(format!("更新源返回 HTTP {}", response.status()));
    }
    let value: serde_json::Value = response
        .json()
        .await
        .map_err(|error| format!("更新源 JSON 解析失败：{error}"))?;

    let version = value
        .get("version")
        .and_then(|value| value.as_str())
        .ok_or_else(|| "更新源缺少 version".to_string())?
        .to_string();
    let notes = value.get("notes").map(|notes| {
        notes
            .as_str()
            .map(str::to_string)
            .unwrap_or_else(|| notes.to_string())
    });
    let asset_url = value
        .get("platforms")
        .and_then(|platforms| platforms.get("windows-x86_64"))
        .and_then(|platform| platform.get("url"))
        .and_then(|url| url.as_str())
        .ok_or_else(|| "更新源缺少 windows-x86_64 资产".to_string())?
        .to_string();
    // Own latest.json may carry a top-level sha512; the Tauri spec uses minisign
    // signatures instead, so this field is optional.
    let sha512 = value
        .get("sha512")
        .and_then(|value| value.as_str())
        .map(str::to_string);

    Ok(Manifest {
        version,
        notes,
        asset_url: absolute(base_dir(url), &asset_url),
        sha512,
    })
}

async fn fetch_yml_manifest(
    state: &Arc<AppState>,
    url: &str,
    base: &str,
) -> Result<Manifest, String> {
    let response = state
        .http
        .get(url)
        .timeout(Duration::from_secs(20))
        .send()
        .await
        .map_err(|error| format!("无法访问更新源：{error}"))?;
    if !response.status().is_success() {
        return Err(format!("更新源返回 HTTP {}", response.status()));
    }
    let text = response
        .text()
        .await
        .map_err(|error| format!("更新源读取失败：{error}"))?;
    let value: serde_yaml::Value =
        serde_yaml::from_str(&text).map_err(|error| format!("latest.yml 解析失败：{error}"))?;

    let version = value
        .get("version")
        .and_then(|value| value.as_str())
        .ok_or_else(|| "latest.yml 缺少 version".to_string())?
        .to_string();
    let notes = value
        .get("releaseNotes")
        .and_then(|value| value.as_str())
        .map(str::to_string);

    let file = value
        .get("files")
        .and_then(|files| files.as_sequence())
        .and_then(|files| files.first());
    let asset = file
        .and_then(|file| file.get("url"))
        .and_then(|value| value.as_str())
        .or_else(|| value.get("path").and_then(|value| value.as_str()))
        .ok_or_else(|| "latest.yml 缺少安装包路径".to_string())?;
    let sha512 = file
        .and_then(|file| file.get("sha512"))
        .and_then(|value| value.as_str())
        .or_else(|| value.get("sha512").and_then(|value| value.as_str()))
        .map(str::to_string);

    Ok(Manifest {
        version,
        notes,
        asset_url: absolute(base, asset),
        sha512,
    })
}

fn base_dir(url: &str) -> &str {
    url.rsplit_once('/').map(|(base, _)| base).unwrap_or(url)
}

fn absolute(base: &str, asset: &str) -> String {
    if asset.starts_with("http://") || asset.starts_with("https://") {
        asset.to_string()
    } else {
        format!(
            "{}/{}",
            base.trim_end_matches('/'),
            asset.trim_start_matches('/')
        )
    }
}

fn is_newer(remote: &str, current: &str) -> bool {
    match (
        semver::Version::parse(remote.trim_start_matches('v')),
        semver::Version::parse(current.trim_start_matches('v')),
    ) {
        (Ok(remote), Ok(current)) => remote > current,
        _ => remote != current,
    }
}

async fn download_inner(app: &AppHandle, state: &Arc<AppState>) -> Result<(), String> {
    if cfg!(debug_assertions) {
        return Err("开发模式下不下载更新。".into());
    }

    let (url, sha512, version) = {
        let update = state.update.lock().unwrap();
        (
            update.pending_url.clone(),
            update.pending_sha512.clone(),
            update.version.clone(),
        )
    };
    let Some(url) = url else {
        return Err("没有待下载的更新。".into());
    };

    mutate(app, state, |update| {
        update.phase = "downloading".into();
        update.percent = 0;
        update.error = None;
    });

    let response = state
        .http
        .get(&url)
        .timeout(Duration::from_secs(30 * 60))
        .send()
        .await
        .map_err(|error| format!("下载失败：{error}"))?;
    if !response.status().is_success() {
        return Err(format!("下载失败：HTTP {}", response.status()));
    }

    let total = response.content_length();
    let path = download_path(state, &url);
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let mut file = tokio::fs::File::create(&path)
        .await
        .map_err(|error| format!("创建下载文件失败：{error}"))?;

    let mut hasher = Sha512::new();
    let mut written = 0u64;
    let mut last_percent = 0u32;
    let mut stream = response.bytes_stream();

    while let Some(chunk) = stream.next().await {
        let bytes = chunk.map_err(|error| format!("下载中断：{error}"))?;
        hasher.update(&bytes);
        file.write_all(&bytes)
            .await
            .map_err(|error| format!("写入下载文件失败：{error}"))?;
        written += bytes.len() as u64;

        if let Some(total) = total.filter(|total| *total > 0) {
            let percent = ((written.saturating_mul(100)) / total).min(100) as u32;
            if percent != last_percent {
                last_percent = percent;
                mutate(app, state, |update| {
                    update.phase = "downloading".into();
                    update.percent = percent;
                });
            }
        }
    }

    file.flush()
        .await
        .map_err(|error| format!("刷新下载文件失败：{error}"))?;
    drop(file);

    if let Some(expected) = sha512 {
        let expected = base64::engine::general_purpose::STANDARD
            .decode(expected.trim())
            .map_err(|error| format!("sha512 解码失败：{error}"))?;
        let actual = hasher.finalize();
        if expected.as_slice() != actual.as_slice() {
            let _ = std::fs::remove_file(&path);
            return Err("安装包校验失败（sha512 不匹配）。".into());
        }
        log("update: sha512 verified");
    }

    log(&format!(
        "update: downloaded {version:?} -> {}",
        path.display()
    ));
    mutate(app, state, |update| {
        update.phase = "downloaded".into();
        update.percent = 100;
        update.pending_path = Some(path.display().to_string());
        update.error = None;
    });

    Ok(())
}

fn download_path(state: &Arc<AppState>, url: &str) -> PathBuf {
    let name = url
        .split('/')
        .next_back()
        .filter(|value| !value.is_empty())
        .unwrap_or("update.exe");
    let sanitized: String = name
        .chars()
        .map(|ch| {
            if ch.is_ascii_alphanumeric() || matches!(ch, '.' | '-' | '_') {
                ch
            } else {
                '_'
            }
        })
        .collect();
    state.paths.updates_dir().join(sanitized)
}

fn mutate(app: &AppHandle, state: &Arc<AppState>, change: impl FnOnce(&mut UpdateState)) {
    let snapshot = {
        let mut update = state.update.lock().unwrap();
        change(&mut update);
        update.clone()
    };
    if let Err(error) = app.emit("desktop:update-status", &snapshot) {
        log(&format!("update status emit failed: {error}"));
    }
}
