'use strict';

/**
 * Preload 只暴露明确的白名单接口。
 *
 * 注意：本机 API 令牌<b>不</b>在这里暴露。令牌由主进程注入到发往 127.0.0.1 的请求头，
 * 渲染进程既读不到也不需要它。
 */

const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('desktopHost', {
  platform: process.platform,
  openExternal: (url) => ipcRenderer.invoke('desktop:open-external', url),

  /** 版本信息（设置页「关于」用）。 */
  getAppInfo: () => ipcRenderer.invoke('desktop:app-info'),

  /** 自动更新：查询状态 / 手动检查 / 手动下载 / 立即安装并重启。 */
  getUpdateState: () => ipcRenderer.invoke('desktop:update-state'),
  checkForUpdates: () => ipcRenderer.invoke('desktop:update-check'),
  downloadUpdate: () => ipcRenderer.invoke('desktop:update-download'),
  installUpdate: () => ipcRenderer.invoke('desktop:update-install'),

  /**
   * 后台服务：本窗口是自己拉起的（spawned）还是接管了已在运行的服务（attached），
   * 以及关闭程序时是否连后端一起停（stopBackendOnExit）。
   */
  getBackendState: () => ipcRenderer.invoke('desktop:backend-state'),
  getPrefs: () => ipcRenderer.invoke('desktop:prefs-get'),
  setPrefs: (patch) => ipcRenderer.invoke('desktop:prefs-set', patch),

  /**
   * 显示主窗口（可选切到某个视图）。用于页面内「查看待办」之类需要把窗口调到前台的动作。
   * 主进程侧是幂等的：窗口不存在就重建，已最小化就还原。
   */
  showWindow: (view) => ipcRenderer.invoke('desktop:window-show', view),

  /** 全局静默状态（托盘「静默 1 小时」与设置页共用）。 */
  getReminderState: () => ipcRenderer.invoke('desktop:reminders-state'),

  /** 设置全局静默；minutes=0 立即取消。只存在内存里，重启即失效。 */
  setReminderMute: (minutes) => ipcRenderer.invoke('desktop:reminders-mute', minutes),

  /**
   * 告诉主进程「待办排期变了」，让它重新武装 Windows 计划任务。
   * 页面在每次增 / 改 / 删 / 开关 / 延后之后调用；主进程侧是幂等的。
   */
  notifyTodosChanged: () => ipcRenderer.invoke('desktop:todos-changed'),

  /**
   * 订阅主进程发来的导航请求（点通知卡片时跳转到待办页）。
   * 返回取消订阅函数，组件卸载时务必调用。
   */
  onNavigate: (callback) => {
    const listener = (_event, view) => callback(view);
    ipcRenderer.on('desktop:navigate', listener);
    return () => ipcRenderer.removeListener('desktop:navigate', listener);
  },

  /**
   * 订阅更新状态推送。返回取消订阅函数，组件卸载时务必调用，
   * 否则每次重新挂载都会多一个监听器。
   */
  onUpdateStatus: (callback) => {
    const listener = (_event, state) => callback(state);
    ipcRenderer.on('desktop:update-status', listener);
    return () => ipcRenderer.removeListener('desktop:update-status', listener);
  }
});
