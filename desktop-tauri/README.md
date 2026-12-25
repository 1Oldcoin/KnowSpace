# 知间桌面壳（Tauri 2）

本目录是 Windows 桌面壳的 Rust 实现，替换原来的 `desktop-electron/`。
壳只负责窗口、托盘、自动更新、计划任务与 `.NET` sidecar 生命周期，业务全部在
`Zhijian.Api.exe` 里，因此桌面版、Linux 与 Docker 共用同一份后端。

## 与 Electron 版的对应关系

| 能力 | 实现位置 | 说明 |
| --- | --- | --- |
| 启动 sidecar | `src/backend.rs` | 生成令牌、选端口、等 ready 文件、健康检查、看护与恢复 |
| 令牌注入 | `src/proxy.rs` | 只绑 `127.0.0.1` 的随机端口反向代理；渲染进程拿不到令牌 |
| 主窗口 / 启动画面 | `src/window.rs` | 主窗口等后端就绪后才显示 |
| 托盘与菜单 | `src/tray.rs` | 打开主界面、待办、静默 1 小时、退出 |
| 待办提醒 | `src/reminders.rs` | `/api/todos/due` 补发 + `/api/todos/events` SSE |
| 计划任务 | `src/todo_tasks.rs` | `schtasks` + UTF-16LE XML，固定名 `Zhijian-TodoNext` |
| 自动更新 | `src/updater.rs` | 兼容 `latest.yml` 与 `latest.json`，sha512 可选校验 |
| 偏好 | `src/state.rs` | 仍写 `%APPDATA%\myfirstmafagent-desktop\desktop-prefs.json` |

前端不需要改 Vue 组件：初始化脚本会在页面里重建同名 `window.desktopHost`，
并把请求基地址指向本地代理（`window.__ZHIJIAN_API_BASE__`）。

## 安全边界

- 令牌只存在于 Rust 侧与代理进程内，不写入命令行、URL、日志或渲染进程。
- 代理只接受以下 `Origin`：`tauri://localhost`、`http(s)://tauri.localhost`、
  本地 Vite 开发页（`localhost:5173` / `127.0.0.1:5173`）。其它网页无法借代理读数据。
- 代理不转发 `Host` / `Content-Length` / `Accept-Encoding`，并原样流式转发响应，
  因此 SSE 问答与视频 Range 都能正常工作。

## 构建

```powershell
# 1. 构建前端（Tauri 编译期会嵌入 dist）
npm --prefix FrontEnd/myfist-agent run build

# 2. 发布 .NET sidecar + 裁剪资源
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-Portable.ps1 -Target desktop -SkipFrontend

# 3. 打 NSIS 安装包（内部会再跑一次 tauri build）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-TauriInstaller.ps1 -SkipPublish -SkipFrontend
```

产物：`publish/releases/Zhijian-<version>-setup.exe` 与 `latest.json`。
仅编壳（不打包）：`cd desktop-tauri; npx tauri build --no-bundle`。

首次构建需要 Rust MSVC 工具链与 WebView2 Runtime（Windows 10/11 通常已自带）。
Cargo/NSIS 需要可写的临时目录；仓库位于受保护目录时，脚本会把 `TEMP`
指到仓库内的 `.build-temp/`。

受限网络下，Tauri bundler 下载 NSIS 插件会超时。脚本会优先复用
`%LOCALAPPDATA%\tauri\NSIS`（存在 `Bin\makensis.exe` 时设置 `NSIS_PATH`）；
若插件缓存缺失，可加镜像参数：

```powershell
powershell -File scripts\Build-TauriInstaller.ps1 -SkipPublish -SkipFrontend -ToolsMirror https://gh-proxy.com
```

`Cargo.toml` 的 release 配置使用 `strip = "debuginfo"`。不要改成 `strip = true`：
那会把 `__TAURI_BUNDLE_TYPE` 标记一起删掉，打包时警告 `variable not found`，
内置更新器可能无法识别安装包类型。

## 数据位置（与 Electron 版一致）

- 数据根：`%LOCALAPPDATA%\MyFirstMafAgentData`（`MAF_DATA_ROOT` 可覆盖）
- 偏好：`%APPDATA%\myfirstmafagent-desktop\desktop-prefs.json`
- 壳日志：`{数据根}\logs\tauri-shell.log`
- API 控制台：同目录 `api-console.log`
- 运行时发现：`{数据根}\runtime\{desktop.json,token,local-port.json}`

## 升级说明（必须知道）

Tauri 的安装器身份、注册表项与自动更新描述文件都与 electron-builder 不同：

- 老用户不能原地升级，需要先卸载 Electron 版再安装 Tauri 版；
- 数据目录与 `identifier` 语义保持不变，卸载不会删除用户资料；
- 自动更新源从 `latest.yml` 切换为 `latest.json`（壳同时兼容两者）。

## 明确不做的事

- 不启用 Native AOT / `PublishTrimmed`：SqlSugar、Agents AI、ONNX 依赖反射，
  裁剪会在运行期缺类型。当前使用 ReadyToRun + 资源裁剪。
- 不通过“删除 PostgreSQL 的视图/存储过程”来瘦身：应用从未使用这些对象，
  便携库只裁剪文档、头文件、未用扩展与工具（见 `scripts/Trim-PortablePostgres.ps1`）。
