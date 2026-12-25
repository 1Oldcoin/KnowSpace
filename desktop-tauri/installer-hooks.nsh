; Tauri NSIS 安装钩子。
;
; 安装/升级/卸载前必须先把正在运行的壳与 sidecar 停掉：
;   * 壳默认「关窗不关后端」(stop_backend_on_exit = false)，退出后 Zhijian.Api.exe 仍在跑；
;   * 该进程锁住 $INSTDIR\api 下的 DLL，NSIS 覆盖时报
;     「无法打开要写入的文件: ...\api\Microsoft.AspNetCore.*.dll」；
;   * postgres.exe 锁住 ExternalTools\pgSQL，卸载删目录也会失败。
;
; 顺序很重要：先杀壳（否则它会把 sidecar 重新拉起来）→ 用 sidecar 自带钩子优雅停库 → 再杀 sidecar。
; Tauri 把 bundle.resources 直接映射到 $INSTDIR，所以路径是 api\ 而不是 Electron 时代的 resources\api\。
;
; 任务名必须与 src/state.rs 的 TODO_TASK_NAME 一致。

; 按镜像名结束进程。首次安装时进程不存在，taskkill 返回非零，忽略即可。
!macro ZhijianKillProcess IMAGE
  DetailPrint "Stopping ${IMAGE}..."
  nsExec::ExecToLog 'taskkill.exe /F /IM "${IMAGE}" /T'
  Pop $0
  DetailPrint "${IMAGE} stop exit code: $0"
!macroend

; 优雅停库：只有 API 知道便携数据根，硬杀 postgres 有脏关闭风险，所以必须先试它。
; --stop-portable-postgres 不启动 Web 主机，停完集群就退出。
!macro ZhijianStopPortablePostgres
  DetailPrint "Stopping portable PostgreSQL..."
  nsExec::ExecToLog '"$INSTDIR\api\Zhijian.Api.exe" --stop-portable-postgres'
  Pop $0
  DetailPrint "Portable PostgreSQL stop exit code: $0"
!macroend

!macro ZhijianRemoveTodoTask
  DetailPrint "Removing todo reminder task..."
  nsExec::ExecToLog 'schtasks.exe /Delete /TN "Zhijian-TodoNext" /F'
  Pop $0
  DetailPrint "Todo task removal exit code: $0"
!macroend

; 「让安装目录重新可写」的完整序列。
!macro ZhijianStopRunningApp
  !insertmacro ZhijianKillProcess "Zhijian.exe"
  !insertmacro ZhijianStopPortablePostgres
  !insertmacro ZhijianKillProcess "Zhijian.Api.exe"
!macroend

!macro NSIS_HOOK_PREINSTALL
  !insertmacro ZhijianStopRunningApp
!macroend

!macro NSIS_HOOK_PREUNINSTALL
  !insertmacro ZhijianStopRunningApp
  !insertmacro ZhijianRemoveTodoTask
!macroend
