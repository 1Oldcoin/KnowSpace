//! 知间-本地知识库 桌面壳（Tauri 2）。
//!
//! 进程边界与 Electron 版一致：壳只负责窗口、托盘、更新与 sidecar 生命周期，
//! 业务全部在 `Zhijian.Api.exe` 里。令牌只存在于壳与本地反向代理，不进入渲染进程。

#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod backend;
mod commands;
mod proxy;
mod reminders;
mod state;
mod todo_tasks;
mod tray;
mod updater;
mod window;

use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Duration;

use tauri::{AppHandle, Manager};

use crate::state::{log, AppState, SHUTDOWN_TIMEOUT_MS};

fn main() {
    let background_launch = is_background_launch(std::env::args());

    let builder = tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, argv, _cwd| {
            handle_second_instance(app, &argv);
        }))
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_notification::init())
        .invoke_handler(tauri::generate_handler![
            commands::desktop_app_info,
            commands::desktop_open_external,
            commands::desktop_update_state,
            commands::desktop_update_check,
            commands::desktop_update_download,
            commands::desktop_update_install,
            commands::desktop_backend_state,
            commands::desktop_prefs_get,
            commands::desktop_prefs_set,
            commands::desktop_window_show,
            commands::desktop_reminders_state,
            commands::desktop_reminders_mute,
            commands::desktop_todos_changed,
        ])
        .setup(move |app| {
            let paths = state::Paths::resolve(app.handle());
            state::init_log(&paths);
            log(&format!(
                "shell starting (background={background_launch}, version={})",
                app.package_info().version
            ));

            let app_state = Arc::new(AppState::new(
                paths,
                app.package_info().version.to_string(),
            ));
            app.manage(app_state.clone());

            if let Err(error) = proxy::start(app_state.clone()) {
                log(&format!("proxy startup failed: {error}"));
                return Err(Box::new(error) as Box<dyn std::error::Error>);
            }

            if let Err(error) = tray::create(app.handle(), &app_state) {
                log(&format!("tray unavailable: {error}"));
            }

            window::create_startup_windows(app.handle(), background_launch);
            backend::start_initialization(
                app.handle().clone(),
                app_state,
                background_launch,
            );

            Ok(())
        })
        .on_window_event(|window, event| {
            if let tauri::WindowEvent::CloseRequested { api, .. } = event {
                if window.label() != "main" {
                    return;
                }
                let state = window.state::<Arc<AppState>>();
                let keep_resident = !state.quitting.load(Ordering::SeqCst)
                    && state.tray_ready.load(Ordering::SeqCst)
                    && state.prefs().close_to_tray;
                if keep_resident {
                    api.prevent_close();
                    let _ = window.hide();
                    tray::show_tray_hint(window.app_handle(), state.inner());
                    log("main window hidden to tray");
                }
            }
        });

    let app = match builder.build(tauri::generate_context!()) {
        Ok(app) => app,
        Err(error) => {
            log(&format!("fatal: {error}"));
            return;
        }
    };

    app.run(move |app_handle, event| {
        if let tauri::RunEvent::ExitRequested { api, .. } = event {
            let state = app_handle.state::<Arc<AppState>>();
            if state.quitting.load(Ordering::SeqCst) {
                return;
            }
            // 后台模式（计划任务拉起）没有窗口，必须常驻，不能因为“无窗口”而退出。
            // 即使托盘创建失败也要保活：它的职责是发提醒，不是展示界面。
            if background_launch {
                api.prevent_exit();
                return;
            }
            api.prevent_exit();
            begin_quit(app_handle);
        }
    });
}

/// 命令行是否要求“只后台工作”（计划任务传入）。
fn is_background_launch(args: impl IntoIterator<Item = String>) -> bool {
    args.into_iter().any(|arg| arg == "--background")
}

/// 第二个实例：后台模式只补发提醒；普通模式把窗口叫到前台。
fn handle_second_instance(app: &AppHandle, argv: &[String]) {
    let state = app.state::<Arc<AppState>>();
    let state = state.inner().clone();

    if is_background_launch(argv.iter().cloned()) {
        log("second instance requested in background mode; keeping the main window hidden");
        let app = app.clone();
        tauri::async_runtime::spawn(async move {
            reminders::catch_up_now(&app, &state).await;
            todo_tasks::sync(&app, &state).await;
        });
        return;
    }

    window::show_main_window(app, &state, None);
}

/// 统一退出路径：停提醒 → 最后一次同步计划任务 → 按偏好停后端 → 退出。
pub fn begin_quit(app: &AppHandle) {
    let state = app.state::<Arc<AppState>>();
    if state.quitting.swap(true, Ordering::SeqCst) {
        return;
    }

    // 硬退出兜底：清理卡住也不能留下占着单实例锁的僵尸进程。
    std::thread::spawn(|| {
        std::thread::sleep(Duration::from_millis(SHUTDOWN_TIMEOUT_MS * 2 + 20_000));
        log("quit cleanup timed out; forcing exit");
        std::process::exit(1);
    });

    let app = app.clone();
    let state = state.inner().clone();
    tauri::async_runtime::spawn(async move {
        reminders::stop(&state);
        todo_tasks::sync(&app, &state).await;

        if state.prefs().stop_backend_on_exit {
            backend::stop_api(&app, &state).await;
        } else {
            log("leaving backend running (stopBackendOnExit=false)");
        }

        log("quit cleanup finished");
        app.exit(0);
    });
}
