//! 主窗口、启动画面与渲染进程桥接脚本。
//!
//! 前端只认 `window.desktopHost`（Electron 时代就有的契约），所以这里不要求改 Vue 代码：
//! 初始化脚本用 `window.__TAURI__` 现场拼出同名对象，并把 API 基地址指向本地反向代理。

use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Duration;

use tauri::webview::PageLoadEvent;
use tauri::{AppHandle, Emitter, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};

use crate::state::{log, AppState, APP_DISPLAY_NAME};

/// 启动画面延迟出现：快路径（接管已运行后端）不该闪一下。
const SPLASH_DELAY_MS: u64 = 180;

/// 主窗口页面加载的兜底超时：超过这个时间还没显示，就强制显示并关掉启动画面。
const MAIN_WINDOW_FALLBACK_MS: u64 = 10_000;

/// 创建启动阶段的窗口。`--background` 不建任何窗口。
///
/// 这里只建启动画面：主窗口一旦 build，WebView 会立刻加载页面，而此刻 sidecar 还没
/// 就绪，前端 onMounted 的首屏请求（知识库列表、设置、学习统计）会全部失败并停在空状态。
/// 因此主窗口统一交给后端就绪后的 [`show_main_window`] 创建。
pub fn create_startup_windows(app: &AppHandle, background: bool) {
    if background {
        return;
    }

    if let Err(error) = create_splash(app) {
        log(&format!("splash unavailable: {error}"));
    }
}

fn create_splash(app: &AppHandle) -> tauri::Result<()> {
    let splash = WebviewWindowBuilder::new(app, "splash", WebviewUrl::App("splash.html".into()))
        .title(APP_DISPLAY_NAME)
        .inner_size(380.0, 250.0)
        .resizable(false)
        .maximizable(false)
        .minimizable(false)
        .decorations(false)
        .center()
        .skip_taskbar(true)
        .visible(false)
        .build()?;

    let version = app.package_info().version.to_string();
    set_on_window(&splash, "version", &format!("版本 {version}"));

    let app_for_timer = app.clone();
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(Duration::from_millis(SPLASH_DELAY_MS)).await;
        let main_visible = app_for_timer
            .get_webview_window("main")
            .and_then(|window| window.is_visible().ok())
            .unwrap_or(false);
        if !main_visible {
            if let Some(splash) = app_for_timer.get_webview_window("splash") {
                let _ = splash.show();
                log("splash shown");
            }
        }
    });

    Ok(())
}

/// 创建（或重建）主窗口。`initial_view` 用于“从托盘打开待办页”时页面尚未挂载的场景。
pub fn create_main_window(
    app: &AppHandle,
    state: &Arc<AppState>,
    initial_view: Option<&str>,
) -> tauri::Result<WebviewWindow> {
    let port = state.proxy_port.load(Ordering::SeqCst);
    let script = bridge_script(port, initial_view);

    let state_for_load = state.clone();
    let window = WebviewWindowBuilder::new(app, "main", WebviewUrl::App("index.html".into()))
        .title(APP_DISPLAY_NAME)
        .inner_size(1280.0, 860.0)
        .min_inner_size(960.0, 640.0)
        .center()
        .visible(false)
        .initialization_script(&script)
        .on_page_load(move |window, payload| {
            if payload.event() != PageLoadEvent::Finished {
                return;
            }
            // 正常路径下窗口只在后端就绪后创建；这里保留判断，防止后端在加载期间挂掉时
            // 把用户丢进一个所有请求都失败的界面。
            if state_for_load.backend_url().is_some() {
                let _ = window.show();
                let _ = window.set_focus();
                close_splash(window.app_handle());
                log("main window shown after page load");
            }
        })
        .build()?;

    // 兜底：页面若因为加载失败没有触发 Finished，窗口会一直隐藏、启动画面永不消失。
    // 到点强制显示，宁可露出一个空白页，也不要让用户以为程序卡死。
    let app_for_fallback = app.clone();
    let window_for_fallback = window.clone();
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(Duration::from_millis(MAIN_WINDOW_FALLBACK_MS)).await;
        // 窗口已被关闭/重建时 is_visible 会失败，此时直接放弃，别去动别的窗口。
        let Ok(visible) = window_for_fallback.is_visible() else {
            return;
        };
        if visible {
            return;
        }
        let _ = window_for_fallback.show();
        let _ = window_for_fallback.set_focus();
        close_splash(&app_for_fallback);
        log("main window force shown (page load fallback)");
    });

    Ok(window)
}

/// 显示主窗口；窗口不存在时按需重建。
pub fn show_main_window(app: &AppHandle, state: &Arc<AppState>, view: Option<&str>) {
    if state.quitting.load(Ordering::SeqCst) {
        return;
    }

    if let Some(window) = app.get_webview_window("main") {
        let _ = window.unminimize();
        let _ = window.show();
        let _ = window.set_focus();
        close_splash(app);
        if let Some(view) = view {
            let _ = app.emit_to("main", "desktop:navigate", view.to_string());
        }
        return;
    }

    // 后端还没就绪时不能建窗口：页面会在 API 起来之前加载，首屏数据全部拿不到。
    // 正在启动的流程结束时会再调一次本函数，届时窗口自然被创建出来。
    if state.backend_url().is_none() {
        log("main window deferred: backend not ready yet");
        return;
    }

    log("recreating main window on demand");
    if let Err(error) = create_main_window(app, state, view) {
        log(&format!("recreate main window failed: {error}"));
    }
}

/// 关闭启动画面：先让页面淡出，再销毁。
pub fn close_splash(app: &AppHandle) {
    let Some(splash) = app.get_webview_window("splash") else {
        return;
    };
    let _ = splash.eval("document.documentElement.classList.add('leaving')");
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(Duration::from_millis(200)).await;
        if let Some(splash) = app.get_webview_window("splash") {
            let _ = splash.close();
        }
    });
}

/// 更新启动画面的状态文案。
pub fn set_splash_phase(app: &AppHandle, text: &str) {
    if let Some(splash) = app.get_webview_window("splash") {
        set_on_window(&splash, "phase", text);
    }
}

fn set_on_window(window: &WebviewWindow, element_id: &str, text: &str) {
    let Ok(text) = serde_json::to_string(text) else {
        return;
    };
    let script = format!(
        "(() => {{ const el = document.getElementById({element_id:?}); if (el) el.textContent = {text}; }})()"
    );
    let _ = window.eval(&script);
}

/// 渲染进程桥接脚本：`desktopHost` + API 基地址。
fn bridge_script(port: u32, initial_view: Option<&str>) -> String {
    let initial_view = initial_view
        .map(|value| serde_json::to_string(value).unwrap_or_else(|_| "null".into()))
        .unwrap_or_else(|| "null".into());

    let template = r#"
(function () {
  try {
    var port = __PORT__;
    var initialView = __INITIAL_VIEW__;
    var tauri = window.__TAURI__;
    if (!tauri || !tauri.core || !tauri.event) {
      console.error('[zhijian] Tauri API unavailable; desktopHost not installed');
      return;
    }
    var invoke = tauri.core.invoke;
    var listen = tauri.event.listen;

    // 请求层只读这个变量；令牌永远不进入渲染进程。
    window.__ZHIJIAN_API_BASE__ = 'http://127.0.0.1:' + port;

    window.desktopHost = {
      platform: 'win32',
      openExternal: function (url) { return invoke('desktop_open_external', { url: url }); },
      getAppInfo: function () { return invoke('desktop_app_info'); },
      getUpdateState: function () { return invoke('desktop_update_state'); },
      checkForUpdates: function () { return invoke('desktop_update_check'); },
      downloadUpdate: function () { return invoke('desktop_update_download'); },
      installUpdate: function () { return invoke('desktop_update_install'); },
      getBackendState: function () { return invoke('desktop_backend_state'); },
      getPrefs: function () { return invoke('desktop_prefs_get'); },
      setPrefs: function (patch) { return invoke('desktop_prefs_set', { patch: patch }); },
      showWindow: function (view) { return invoke('desktop_window_show', { view: view || null }); },
      getReminderState: function () { return invoke('desktop_reminders_state'); },
      setReminderMute: function (minutes) { return invoke('desktop_reminders_mute', { minutes: minutes }); },
      notifyTodosChanged: function () { return invoke('desktop_todos_changed'); },
      onNavigate: function (callback) {
        var unlisten = listen('desktop:navigate', function (event) { callback(event.payload); });
        if (initialView) {
          setTimeout(function () { callback(initialView); }, 0);
        }
        return function () { unlisten.then(function (fn) { fn(); }); };
      },
      onUpdateStatus: function (callback) {
        var unlisten = listen('desktop:update-status', function (event) { callback(event.payload); });
        return function () { unlisten.then(function (fn) { fn(); }); };
      }
    };
  } catch (error) {
    console.error('[zhijian] desktopHost bridge failed', error);
  }
})();
"#;

    template
        .replace("__PORT__", &port.to_string())
        .replace("__INITIAL_VIEW__", &initial_view)
}
