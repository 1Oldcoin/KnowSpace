//! 进程级共享状态、路径约定与偏好持久化。
//!
//! 这里刻意不改动 Electron 时代的数据位置：
//! - 数据根：`%LOCALAPPDATA%\MyFirstMafAgentData`（可由 `MAF_DATA_ROOT` 覆盖）
//! - 壳偏好：`%APPDATA%\myfirstmafagent-desktop\desktop-prefs.json`
//! - 运行时文件：`{数据根}\runtime\{desktop.json,token,local-port.json}`
//!
//! 改这些路径等于让用户的资料、令牌与偏好“消失”，因此 Tauri 迁移只换进程，不换位置。

use chrono::TimeZone;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU32, Ordering};
use std::sync::{Mutex, OnceLock, RwLock};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Manager};

/// 用户可见的产品名；与 tauri.conf.json 的 `productName` 一致。
pub const APP_DISPLAY_NAME: &str = "知间-本地知识库";

/// 计划任务固定名；与 installer-hooks.nsh 中的 `/TN` 一致。
pub const TODO_TASK_NAME: &str = "Zhijian-TodoNext";
/// sidecar 文件名（csproj 的 AssemblyName）。
pub const API_EXE_NAME: &str = "Zhijian.Api.exe";
/// 本机 API 鉴权头。
pub const TOKEN_HEADER: &str = "X-Api-Token";

/// 后端就绪等待上限。
pub const READY_TIMEOUT_MS: u64 = 180_000;
/// 健康检查等待上限。
pub const HEALTH_TIMEOUT_MS: u64 = 180_000;
/// 等 sidecar 优雅退出的上限（便携 PostgreSQL checkpoint 最长 60 秒）。
pub const SHUTDOWN_TIMEOUT_MS: u64 = 90_000;

/// 壳日志路径。启动早期就会初始化；读不到时静默放弃写日志。
static LOG_PATH: OnceLock<PathBuf> = OnceLock::new();

/// 写一行壳日志。日志失败绝不影响启动。
pub fn log(message: &str) {
    if let Some(path) = LOG_PATH.get() {
        if let Some(parent) = path.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        let line = format!(
            "{} {}\n",
            chrono::Local::now().format("%Y-%m-%dT%H:%M:%S%.3f%:z"),
            message
        );
        use std::io::Write;
        if let Ok(mut file) = std::fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(path)
        {
            let _ = file.write_all(line.as_bytes());
        }
    }
}

/// 定位并创建数据根与壳数据目录。
#[derive(Clone, Debug)]
pub struct Paths {
    /// 业务数据根（pgdata / uploads / oauth / runtime）。
    pub data_root: PathBuf,
    /// 壳自己的数据目录（偏好、日志、更新缓存）。
    pub user_data: PathBuf,
}

impl Paths {
    /// 按与 Electron 壳完全相同的规则解析路径。
    pub fn resolve(app: &AppHandle) -> Self {
        let data_root = std::env::var("MAF_DATA_ROOT")
            .ok()
            .filter(|value| !value.trim().is_empty())
            .map(PathBuf::from)
            .unwrap_or_else(|| {
                let base = std::env::var("LOCALAPPDATA")
                    .map(PathBuf::from)
                    .unwrap_or_else(|_| PathBuf::from("."));
                base.join("MyFirstMafAgentData")
            });

        let roaming = app
            .path()
            .config_dir()
            .unwrap_or_else(|_| data_root.clone());
        let user_data = roaming.join("myfirstmafagent-desktop");

        let _ = std::fs::create_dir_all(&data_root);
        let _ = std::fs::create_dir_all(data_root.join("runtime"));
        let _ = std::fs::create_dir_all(&user_data);

        Self {
            data_root,
            user_data,
        }
    }

    /// `{数据根}\runtime`
    pub fn runtime_dir(&self) -> PathBuf {
        self.data_root.join("runtime")
    }

    /// `{数据根}\runtime\desktop.json`
    pub fn runtime_info_path(&self) -> PathBuf {
        self.runtime_dir().join("desktop.json")
    }

    /// `{数据根}\runtime\token`
    pub fn runtime_token_path(&self) -> PathBuf {
        self.runtime_dir().join("token")
    }

    /// `{数据根}\runtime\local-port.json`
    pub fn local_port_path(&self) -> PathBuf {
        self.runtime_dir().join("local-port.json")
    }

    /// 就绪文件（API 写入后由壳读取）。
    ///
    /// 每次壳启动用独立文件名：固定名一旦残留（上一次崩溃、`%APPDATA%` 不可写、
    /// 用户自己跑着另一个实例），壳可能读到旧 URL 并接到错误的后端上。
    pub fn ready_file_path(&self) -> PathBuf {
        self.runtime_dir()
            .join(format!("api-ready-{}.json", std::process::id()))
    }

    /// 壳偏好文件。
    pub fn prefs_path(&self) -> PathBuf {
        self.user_data.join("desktop-prefs.json")
    }

    /// 壳日志目录（与 API 日志同放在数据根下）。
    pub fn logs_dir(&self) -> PathBuf {
        self.data_root.join("logs")
    }

    /// 更新缓存目录。
    pub fn updates_dir(&self) -> PathBuf {
        self.user_data.join("updates")
    }

    /// 计划任务 XML 的固定落点。
    pub fn todo_task_xml(&self) -> PathBuf {
        self.runtime_dir().join("todo-task.xml")
    }
}

/// 初始化壳日志；只允许第一次调用生效。
///
/// 日志放数据根而不是 `%APPDATA%`：数据根本来就是应用要写入的位置（pgdata/uploads），
/// 在受保护目录/低完整性进程下也能写；`%APPDATA%` 只保留给兼容旧的偏好文件。
pub fn init_log(paths: &Paths) {
    let log_dir = paths.data_root.join("logs");
    let _ = std::fs::create_dir_all(&log_dir);
    let _ = LOG_PATH.set(log_dir.join("tauri-shell.log"));
}

/// 桌面壳偏好。缺字段的旧文件按默认值读取。
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Prefs {
    /// 退出时是否连后端（及其便携数据库）一起停。
    pub stop_backend_on_exit: bool,
    /// 点窗口 × 是否隐藏到托盘。
    pub close_to_tray: bool,
    /// 是否已经提示过“已最小化到托盘”。
    pub tray_hint_shown: bool,
}

impl Default for Prefs {
    fn default() -> Self {
        Self {
            stop_backend_on_exit: false,
            close_to_tray: true,
            tray_hint_shown: false,
        }
    }
}

/// 偏好补丁；只覆盖显式传入的字段。
#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PrefsPatch {
    pub stop_backend_on_exit: Option<bool>,
    pub close_to_tray: Option<bool>,
    pub tray_hint_shown: Option<bool>,
}

/// 自动更新状态；字段名与前端 `DesktopUpdateState` 对齐。
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateState {
    pub phase: String,
    pub current_version: String,
    pub version: Option<String>,
    pub release_notes: Option<String>,
    pub percent: u32,
    pub error: Option<String>,
    pub feed_url: Option<String>,
    /// 待下载资产的绝对地址（不发给前端）。
    #[serde(skip)]
    pub pending_url: Option<String>,
    /// Electron `latest.yml` 的 sha512（base64）；Tauri 的 `latest.json` 没有这个字段。
    #[serde(skip)]
    pub pending_sha512: Option<String>,
    /// 已下载完成的安装器路径。
    #[serde(skip)]
    pub pending_path: Option<String>,
}

impl UpdateState {
    /// 初始状态。
    pub fn idle(current_version: &str) -> Self {
        Self {
            phase: "idle".into(),
            current_version: current_version.into(),
            version: None,
            release_notes: None,
            percent: 0,
            error: None,
            feed_url: None,
            pending_url: None,
            pending_sha512: None,
            pending_path: None,
        }
    }
}

/// 进程级共享状态。
pub struct AppState {
    pub paths: Paths,
    pub app_version: String,
    /// 当前 sidecar 令牌；不写入任何前端可读通道。
    pub token: RwLock<Option<String>>,
    /// 当前 sidecar 基地址；代理每次请求都重新读取，后端换端口无需重建代理。
    pub backend_url: RwLock<Option<String>>,
    pub backend_owned: AtomicBool,
    pub backend_pid: AtomicU32,
    pub child: Mutex<Option<std::process::Child>>,
    pub quitting: AtomicBool,
    pub intentional_stop: AtomicBool,
    /// 全局静默截止时刻（毫秒）；0 表示未静默，只存在内存里。
    pub muted_until_ms: AtomicI64,
    pub tray_ready: AtomicBool,
    pub prefs: Mutex<Prefs>,
    pub update: Mutex<UpdateState>,
    /// 本地反向代理的随机回环端口。
    pub proxy_port: AtomicU32,
    pub recovery_in_flight: AtomicBool,
    pub recovery_attempts: AtomicU32,
    pub last_recovery_ms: AtomicI64,
    /// `/api/desktop/info` 连续失败次数（后端进程是否还在应答）。
    pub probe_failures: AtomicU32,
    /// `/api/health` 连续失败次数（数据库/连接池是否可用）。
    pub health_failures: AtomicU32,
    pub reminder_task: Mutex<Option<tauri::async_runtime::JoinHandle<()>>>,
    pub http: reqwest::Client,
}

impl AppState {
    /// 构造状态；请求体不设默认超时，需要超时的调用自己加。
    pub fn new(paths: Paths, app_version: String) -> Self {
        let prefs = read_prefs(&paths);
        let http = reqwest::Client::builder()
            .user_agent(format!("zhijian-desktop/{}", app_version))
            .build()
            .unwrap_or_else(|_| reqwest::Client::new());

        Self {
            paths,
            app_version: app_version.clone(),
            token: RwLock::new(None),
            backend_url: RwLock::new(None),
            backend_owned: AtomicBool::new(false),
            backend_pid: AtomicU32::new(0),
            child: Mutex::new(None),
            quitting: AtomicBool::new(false),
            intentional_stop: AtomicBool::new(false),
            muted_until_ms: AtomicI64::new(0),
            tray_ready: AtomicBool::new(false),
            prefs: Mutex::new(prefs),
            update: Mutex::new(UpdateState::idle(&app_version)),
            proxy_port: AtomicU32::new(0),
            recovery_in_flight: AtomicBool::new(false),
            recovery_attempts: AtomicU32::new(0),
            last_recovery_ms: AtomicI64::new(0),
            probe_failures: AtomicU32::new(0),
            health_failures: AtomicU32::new(0),
            reminder_task: Mutex::new(None),
            http,
        }
    }

    /// 当前令牌。
    pub fn token(&self) -> Option<String> {
        self.token.read().unwrap().clone()
    }

    /// 更新令牌。
    pub fn set_token(&self, value: Option<String>) {
        *self.token.write().unwrap() = value;
    }

    /// 当前后端地址。
    pub fn backend_url(&self) -> Option<String> {
        self.backend_url.read().unwrap().clone()
    }

    /// 更新后端地址。
    pub fn set_backend_url(&self, value: Option<String>) {
        *self.backend_url.write().unwrap() = value;
    }

    /// 当前偏好快照。
    pub fn prefs(&self) -> Prefs {
        self.prefs.lock().unwrap().clone()
    }

    /// 合并并持久化偏好。
    pub fn patch_prefs(&self, patch: PrefsPatch) -> Prefs {
        let mut next = self.prefs.lock().unwrap().clone();
        if let Some(value) = patch.stop_backend_on_exit {
            next.stop_backend_on_exit = value;
        }
        if let Some(value) = patch.close_to_tray {
            next.close_to_tray = value;
        }
        if let Some(value) = patch.tray_hint_shown {
            next.tray_hint_shown = value;
        }
        *self.prefs.lock().unwrap() = next.clone();
        write_prefs(&self.paths, &next);
        next
    }

    /// 是否处于全局静默。
    pub fn is_muted(&self) -> bool {
        self.muted_until_ms.load(Ordering::Relaxed) > now_ms()
    }

    /// 设置全局静默；0 表示立即取消。
    pub fn set_muted_minutes(&self, minutes: i64) -> (bool, Option<String>) {
        let value = minutes.max(0);
        if value == 0 {
            self.muted_until_ms.store(0, Ordering::Relaxed);
            (false, None)
        } else {
            let until = now_ms() + value * 60_000;
            self.muted_until_ms.store(until, Ordering::Relaxed);
            let text = chrono::Local
                .timestamp_millis_opt(until)
                .single()
                .map(|dt| dt.to_rfc3339());
            (true, text)
        }
    }
}

/// 读偏好；坏文件回落到默认值，而不是让应用起不来。
pub fn read_prefs(paths: &Paths) -> Prefs {
    std::fs::read_to_string(paths.prefs_path())
        .ok()
        .and_then(|text| serde_json::from_str(&text).ok())
        .unwrap_or_default()
}

/// 写偏好；失败只记日志。
pub fn write_prefs(paths: &Paths, prefs: &Prefs) {
    if let Some(parent) = paths.prefs_path().parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    match serde_json::to_string_pretty(prefs) {
        Ok(text) => {
            if let Err(error) = std::fs::write(paths.prefs_path(), text) {
                log(&format!("write prefs failed: {error}"));
            }
        }
        Err(error) => log(&format!("serialize prefs failed: {error}")),
    }
}

/// 当前毫秒时间戳。
pub fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|value| value.as_millis() as i64)
        .unwrap_or(0)
}

/// 读 JSON 文件；不存在或损坏时返回 None。
pub fn read_json_file(path: &Path) -> Option<serde_json::Value> {
    std::fs::read_to_string(path)
        .ok()
        .and_then(|text| serde_json::from_str(&text).ok())
}
