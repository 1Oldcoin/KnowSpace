//! 托盘与右键菜单：应用常驻后提醒的唯一可见入口。
//!
//! 托盘创建失败只降级（关窗即退出），不能让整个应用起不来。

use std::sync::atomic::Ordering;
use std::sync::Arc;

use tauri::menu::{Menu, MenuBuilder, MenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
use tauri::{AppHandle, Manager};
use tauri_plugin_notification::NotificationExt;

use crate::state::{log, AppState, APP_DISPLAY_NAME};
use crate::window::show_main_window;

/// 创建托盘；成功后把 `tray_ready` 置真，关窗行为才会隐藏到托盘。
pub fn create(app: &AppHandle, state: &Arc<AppState>) -> tauri::Result<()> {
    let menu = build_menu(app, state)?;
    let icon = tauri::image::Image::from_bytes(include_bytes!("../icons/32x32.png"))?;

    TrayIconBuilder::with_id("main-tray")
        .icon(icon)
        .tooltip(APP_DISPLAY_NAME)
        .menu(&menu)
        .show_menu_on_left_click(false)
        .on_menu_event(|app, event| handle_menu(app, event.id().as_ref()))
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click {
                button: MouseButton::Left,
                button_state: MouseButtonState::Up,
                ..
            } = event
            {
                let app = tray.app_handle();
                let state = app.state::<Arc<AppState>>();
                show_main_window(app, state.inner(), None);
            }
        })
        .build(app)?;

    state.tray_ready.store(true, Ordering::SeqCst);
    log("tray created");
    Ok(())
}

fn build_menu(app: &AppHandle, state: &Arc<AppState>) -> tauri::Result<Menu<tauri::Wry>> {
    let open = MenuItem::with_id(app, "open", "打开主界面", true, None::<&str>)?;
    let todos = MenuItem::with_id(app, "todos", "待办清单", true, None::<&str>)?;
    let mute_label = if state.is_muted() {
        "取消静默提醒"
    } else {
        "静默 1 小时"
    };
    let mute = MenuItem::with_id(app, "mute", mute_label, true, None::<&str>)?;
    let quit = MenuItem::with_id(app, "quit", "退出", true, None::<&str>)?;

    MenuBuilder::new(app)
        .item(&open)
        .item(&todos)
        .separator()
        .item(&mute)
        .separator()
        .item(&quit)
        .build()
}

fn handle_menu(app: &AppHandle, id: &str) {
    let state = app.state::<Arc<AppState>>();
    let state = state.inner().clone();

    match id {
        "open" => show_main_window(app, &state, None),
        "todos" => show_main_window(app, &state, Some("todos")),
        "mute" => {
            let next = if state.is_muted() { 0 } else { 60 };
            let (muted, until) = state.set_muted_minutes(next);
            log(&format!(
                "reminders muted={muted} until={}",
                until.unwrap_or_else(|| "now".into())
            ));
            let _ = refresh_menu(app, &state);
        }
        "quit" => crate::begin_quit(app),
        _ => {}
    }
}

/// 静默状态变化后重建菜单，否则文案会停在旧状态。
pub fn refresh_menu(app: &AppHandle, state: &Arc<AppState>) -> tauri::Result<()> {
    if let Some(tray) = app.tray_by_id("main-tray") {
        tray.set_menu(Some(build_menu(app, state)?))?;
    }
    Ok(())
}

/// 首次隐藏到托盘时提示一次；只写一次偏好，避免反复打扰。
pub fn show_tray_hint(app: &AppHandle, state: &Arc<AppState>) {
    if state.prefs().tray_hint_shown {
        return;
    }
    state.patch_prefs(crate::state::PrefsPatch {
        tray_hint_shown: Some(true),
        ..Default::default()
    });

    let _ = app
        .notification()
        .builder()
        .title(APP_DISPLAY_NAME)
        .body("已最小化到托盘，到点仍会弹出提醒。双击右下角图标可重新打开。")
        .show();
}
