'use strict';

/**
 * Electron 主进程（原生 Electron + .NET API sidecar）。
 *
 * 职责边界：
 *  - 管理窗口、菜单与应用退出（安装包由 electron-builder 生成，见 electron-builder.yml；
 *    自动更新尚未接，见 docs/ROADMAP.md）；
 *  - 生成一次性本机 API 令牌，通过环境变量交给 API 进程，自己持有并注入请求头；
 *  - 拉起 / 等待 / 停止 .NET API（不重复实现任何业务逻辑）。
 *
 * 令牌处理原则：不写入命令行、不写入 URL、不写入日志、不写入 ready 文件、不下发给渲染进程。
 */

const { app, BrowserWindow, Menu, Tray, Notification, nativeImage, dialog, shell, session, ipcMain } = require('electron');
const { spawn, execFile } = require('node:child_process');
const crypto = require('node:crypto');
const fs = require('node:fs');
const net = require('node:net');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { createUpdater } = require('./updater');
/**
 * 计划任务注册器（`todoTasks.js`）：只在 Windows 且已打包时使用，属于可选增强能力。
 *
 * 这里刻意用 try/catch 包住 require。它是主进程唯一的可选本地模块，而「关掉应用后能否
 * 按时提醒」不该成为能否启动的前提。曾经的真实故障（2026-11-22）：打包配置的 `files`
 * 列表漏了 `todoTasks.js`，顶层 require 抛错 → 主进程在创建任何窗口前就崩掉，用户看到的是
 * 「A JavaScript error occurred in the main process / Cannot find module './todoTasks'」
 * 并完全无法进入界面。降级成「未注册计划任务」才是正确的失败方式。
 *
 * 不在模块加载期打日志：`log()` 要读 `app.getPath('userData')`，留到
 * `createTodoTaskRegistrarIfPossible()` 里报，那里的上下文也更清楚。
 */
let createTodoTaskRegistrar = null;
let todoTasksModuleError = null;
try {
  ({ createTodoTaskRegistrar } = require('./todoTasks'));
} catch (error) {
  todoTasksModuleError = error;
}

const TOKEN_HEADER = 'X-Api-Token';
/**
 * 用户看到的产品名。与 electron-builder.yml 的 productName 保持一致。
 * 磁盘上的 exe 叫 Zhijian.exe（executableName），两者故意不同，见该文件的命名说明。
 */
const APP_DISPLAY_NAME = '知间-本地知识库';
/**
 * 通知归属用的应用 ID，必须与 electron-builder.yml 的 appId 完全一致。
 *
 * Windows toast 靠 AUMID 找开始菜单快捷方式来显示图标与名称；
 * 不设置时通知要么不显示，要么显示成 electron.app。
 */
const APP_USER_MODEL_ID = 'com.myfirstmafagent.desktop';
/**
 * Windows 计划任务的固定名。
 *
 * 不拼 guid：固定名意味着「发现即覆盖」，升级、重装、换数据目录都不会留下孤儿任务；
 * 库里所有待办也只对应这一条（无待办时删掉）。
 */
const TODO_TASK_NAME = 'Zhijian-TodoNext';
/** 后台 sidecar 的文件名（.csproj 里的 AssemblyName，不是项目目录名）。 */
const API_EXE_NAME = 'Zhijian.Api.exe';
const READY_TIMEOUT_MS = 180_000;
const HEALTH_TIMEOUT_MS = 180_000;
/**
 * 等后端自己退出的时长。
 *
 * 后端收到 /api/desktop/shutdown 后会走优雅停止，其中 <c>pg_ctl stop -m fast</c>
 * 最长可以等 60 秒做 checkpoint（见 PortablePostgresHost.StopAsync）。
 * 原来这里是 20 秒，比 PG 那一步还短，于是每次关闭都变成「等 20 秒 → 强杀」，
 * 而强杀会把 pg_ctl 腰断，留下一个「进程还在、但不接受连接」的 PostgreSQL——
 * 下次启动就会因为数据目录里残留的 postmaster.pid 而起不来。
 * 所以这个值必须明显大于后端的停止预算。
 */
const SHUTDOWN_TIMEOUT_MS = 90_000;
/**
 * 后端存活看护。
 *
 * 为什么需要：窗口在 createWindow 时就把地址固化了（loadURL、令牌头过滤器、will-navigate
 * 判定都依赖它），而桌面版默认用随机回环端口，后端一旦重启就会换端口。
 * 以前没有任何重连逻辑，于是“挂着不动一段时间就用不了”——其实后端在另一个端口上活着，
 * 只是这个窗口永远指着旧地址。
 */
const WATCHDOG_INTERVAL_MS = 15_000;
/** 连续失败这么多次才判定“后端丢了”，避免单次抖动或数据库 checkpoint 卡顿触发重连。 */
const WATCHDOG_FAILURE_THRESHOLD = 3;
/**
 * 连续多少次 /api/health 失败就重启后端。
 *
 * 比上面的阈值更宽松：后端进程还在，只是数据库层不可用，重启是有代价的（要重开数据库），
 * 所以要确认它真的不会自己好了再动手。15s × 6 ≈ 1.5 分钟。
 */
const HEALTH_FAILURE_THRESHOLD = 6;
/** 自动恢复的冷却时间，避免恢复失败时高频重试。 */
const RECOVERY_COOLDOWN_MS = 5_000;
/** 连续恢复失败上限：达到后弹框告知用户，而不是无限重启。 */
const RECOVERY_MAX_ATTEMPTS = 5;
/**
 * 启动画面延迟出现的时间。
 *
 * 后端已经在后台跑（关窗不关服务）时，从双击到窗口出现只有几百毫秒；这种情况下再闪一个
 * 启动画面反而是噪音。所以画面先建好但按住不发，超过这个时间主窗口还没就绪才显示；
 * 正常冷启动（要拉起数据库）一定超过，用户看到的是"立刻有反馈"。
 */
const SPLASH_DELAY_MS = 180;

let mainWindow = null;
let splashWindow = null;
let splashShowTimer = null;
let splashClosed = false;
/** will-download 是挂在 session 上的全局监听：重建窗口时不要再注册一遍（会重复弹保存框）。 */
let downloadHandlerInstalled = false;
/** 最后一次设置的状态文案：页面加载完成后用它补写（见 createSplash）。 */
let lastSplashPhase = '';
let apiProcess = null;
let apiBaseUrl = null;
let apiToken = null;
let apiOwned = false;
let isQuitting = false;
let updater = null;
/** 看护定时器与连续失败计数（见 WATCHDOG_* 常量）。 */
let watchdogTimer = null;
let probeFailures = 0;
/** /api/health 连续失败次数：与 probeFailures 分开计，因为两者代表不同故障。 */
let healthFailures = 0;
/** 恢复流程互斥：同一时刻只跑一个，避免定时器与 exit 回调同时触发拉起两个后端。 */
let recoveryInFlight = null;
let lastRecoveryAt = 0;
let recoveryAttempts = 0;
/**
 * 主动停止（退出应用、安装更新）时置真。
 * 此时 child 的 exit 是预期内的，不能当成“后端崩了”去恢复，否则会重拉一个后端
 * 把安装器要替换的文件重新锁住。
 */
let intentionalStop = false;
/** 进程启动时刻：启动画面与日志用它算「用户等了多久」。 */
const startupBeganAt = Date.now();

/**
 * 托盘图标对象。常驻不销毁：Windows 上销毁再新建会在通知区留下残影。
 */
let tray = null;
/**
 * 全局静默截止时刻（毫秒）。0 表示未静默。
 *
 * 刻意只存在内存里：静默是「我现在在开会」这种临时状态，重启后还静默着会很危险
 * ——用户会以为提醒坏了。单条静音才是持久化的（todos.muted）。
 */
let remindersMutedUntil = 0;
/** 提醒流的 abort 句柄：退出、静默、后端换端口时用它断开旧连接。 */
let reminderAbort = null;
/** 重连定时器与退避次数。 */
let reminderRetryTimer = null;
let reminderRetryDelay = 2000;
/** 是否已提示过「已最小化到托盘」：只提示一次，写进 prefs。 */
let trayHintShownInSession = false;
/** toast 支持探测结果：只探一次，避免每条提醒都写一行同样的日志。 */
let toastSupportChecked = false;
let toastSupported = false;
/** 计划任务注册器；非 Windows / 未打包时为空（空时所有同步都是 no-op）。 */
let todoTasks = null;

/**
 * 运行时发现文件与共享令牌，路径与 API 侧 DesktopRuntimeFile 必须一致：
 * {数据根}/runtime/desktop.json + {数据根}/runtime/token。
 */
function runtimeDirectory() {
  return path.join(userDataRoot(), 'runtime');
}

function runtimeInfoPath() {
  return path.join(runtimeDirectory(), 'desktop.json');
}

function runtimeTokenPath() {
  return path.join(runtimeDirectory(), 'token');
}

function readJsonFile(file) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch {
    return null;
  }
}

function prefsPath() {
  return path.join(app.getPath('userData'), 'desktop-prefs.json');
}

/**
 * 桌面壳偏好。三项都有默认值，缺字段的旧文件也能正常读。
 *
 * - stopBackendOnExit：设置页「关闭所有服务」，默认 false（关窗口不动后台）。
 * - closeToTray：点 × 是否隐藏到托盘，默认 **true**（否则关窗后到点提醒就没了）。
 * - trayHintShown：是否已经提示过「已最小化到托盘」，只提示一次。
 */
function readPrefs() {
  const stored = readJsonFile(prefsPath()) ?? {};
  return {
    stopBackendOnExit: stored.stopBackendOnExit === true,
    closeToTray: stored.closeToTray !== false,
    trayHintShown: stored.trayHintShown === true
  };
}

function writePrefs(patch) {
  const next = { ...readPrefs(), ...(patch ?? {}) };
  try {
    fs.mkdirSync(path.dirname(prefsPath()), { recursive: true });
    fs.writeFileSync(prefsPath(), JSON.stringify(next, null, 2));
  } catch (error) {
    log(`write prefs failed: ${error.message}`);
  }
  return next;
}

function userDataRoot() {
  return process.env.MAF_DATA_ROOT
    || path.join(process.env.LOCALAPPDATA || app.getPath('appData'), 'MyFirstMafAgentData');
}

function logFile() {
  const directory = path.join(app.getPath('userData'), 'logs');
  fs.mkdirSync(directory, { recursive: true });
  return path.join(directory, 'electron-shell.log');
}

function log(message) {
  const line = `${new Date().toISOString()} ${message}`;
  try {
    fs.appendFileSync(logFile(), line + '\n');
  } catch {
    // 日志失败不应阻止应用启动。
  }
}

function resolveApiExecutable() {
  if (process.env.MAF_API_EXE) return process.env.MAF_API_EXE;

  const candidates = [
    path.join(process.resourcesPath || '', 'api', API_EXE_NAME),
    path.join(__dirname, '..', 'publish', 'desktop', API_EXE_NAME),
    path.join(__dirname, '..', 'publish', 'console', API_EXE_NAME)
  ];

  for (const candidate of candidates) {
    if (candidate && fs.existsSync(candidate)) return candidate;
  }

  return null;
}

/**
 * 读取 sidecar 的 appsettings.json 里的 Server:FixedLocalPort。
 *
 * 默认 5056（本产品的「专属端口」），便于把 MCP 配置、书签、脚本里的地址写死；
 * 设成 0 = 每次随机回环端口。两种都只绑 127.0.0.1，不改变安全前提。
 *
 * 优先级：环境变量 > appsettings.json > 0。
 * 环境变量显式设成 0 时**直接返回 0**（表示「我要随机」），不再回落到配置文件——
 * 否则用户想临时恢复随机端口却做不到，只能去改安装目录里的 json。
 */
function resolveFixedLocalPort(exePath) {
  const rawFromEnv = process.env.MAF_FIXED_LOCAL_PORT;
  if (rawFromEnv !== undefined && String(rawFromEnv).trim() !== '') {
    const fromEnv = Number.parseInt(rawFromEnv, 10);
    if (Number.isInteger(fromEnv) && fromEnv >= 0 && fromEnv < 65536) {
      if (fromEnv === 0) log('MAF_FIXED_LOCAL_PORT=0 — using a random loopback port');
      return fromEnv;
    }
    log(`ignoring invalid MAF_FIXED_LOCAL_PORT='${rawFromEnv}'`);
  }

  // 用户数据目录里记住的端口。
  //
  // 这一层是为了解决一个具体的事故：以前端口只写在安装目录的 appsettings.json
  // （Server:FixedLocalPort），而升级安装会整目录替换 resources/api，用户手工改过的
  // 端口就被静默重置了。表现是「升级后 MCP 配置里的地址全失效」，而 MCP 客户端只会
  // 说一句连不上。把端口放到 {数据根}/runtime/local-port.json 后，升级不再影响它。
  const persisted = readPersistedLocalPort();
  if (persisted !== null) return persisted;

  try {
    const settingsPath = path.join(path.dirname(exePath), 'appsettings.json');
    if (!fs.existsSync(settingsPath)) return 0;

    const settings = JSON.parse(fs.readFileSync(settingsPath, 'utf8'));
    const port = Number.parseInt(settings?.Server?.FixedLocalPort, 10);
    if (Number.isInteger(port) && port > 0 && port < 65536) return port;
  } catch (error) {
    log(`failed to read Server:FixedLocalPort: ${error.message}`);
  }

  return 0;
}

/** 用户数据目录里记住的「专属端口」文件；升级安装不会碰到它。 */
function localPortPath() {
  return path.join(userDataRoot(), 'runtime', 'local-port.json');
}

function readPersistedLocalPort() {
  const info = readJsonFile(localPortPath());
  const port = Number.parseInt(info?.port, 10);
  if (Number.isInteger(port) && port > 0 && port < 65536) return port;
  return null;
}

/** 把这次实际采用的端口记下来，下次启动优先用它。 */
function persistLocalPort(port) {
  if (!Number.isInteger(port) || port <= 0 || port >= 65536) return;
  try {
    const target = localPortPath();
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, JSON.stringify({ port }, null, 2));
  } catch (error) {
    log(`persist local port failed: ${error.message}`);
  }
}

/**
 * 端口现在能不能绑上。
 *
 * 只用来**提前**发现「专属端口被别的程序占了」，好回退到随机端口；
 * 探测与真正 spawn 之间仍有毫秒级竞态，但后端 bind 失败会退出、走恢复流程，
 * 那时会再探测一次并回退，所以不会卡死。
 */
function canBindPort(port) {
  return new Promise((resolve) => {
    const probe = net.createServer();
    probe.once('error', () => resolve(false));
    probe.once('listening', () => probe.close(() => resolve(true)));
    // 显式绑 127.0.0.1：与后端一致，避免「0.0.0.0 上被占但回环可用」这类误判。
    probe.listen(port, '127.0.0.1');
  });
}

/**
 * 决定这次启动的监听地址。
 *
 * 专属端口可用就用它；被占用时**自动回退随机端口**，而不是让应用起不来。
 * 这一点比"端口绝对固定"更重要：一次端口冲突不该演变成「应用打不开」。
 */
async function chooseListenUrl(exePath) {
  const fixedPort = resolveFixedLocalPort(exePath);
  if (fixedPort <= 0) return 'http://127.0.0.1:0';

  if (await canBindPort(fixedPort)) {
    log(`using fixed local port ${fixedPort}`);
    // 记住它：升级安装会整目录替换 resources/api（连带 appsettings.json），
    // 把端口落到用户数据目录才能保证「升级后 MCP 配置里的地址仍然有效」。
    persistLocalPort(fixedPort);
    return `http://127.0.0.1:${fixedPort}`;
  }

  // 专属端口被占用时**不要直接跳到随机端口**。
  // 随机端口每次重启都可能变，用户写死的 MCP 配置、书签、脚本就跟着失效——
  // 这正是「地址总在变」的根源。改为在专属端口附近找确定性的备用端口，
  // 这样即使被占用，地址依然是可预测的（5056 → 5057 → 5058 …）。
  for (let offset = 1; offset <= 16; offset += 1) {
    const candidate = fixedPort + offset;
    if (candidate > 65535) break;
    if (await canBindPort(candidate)) {
      log(`fixed local port ${fixedPort} is in use; using deterministic fallback port ${candidate}`);
      return `http://127.0.0.1:${candidate}`;
    }
  }

  log(`fixed local port ${fixedPort} and its 16 neighbours are all in use; falling back to a random loopback port`);
  return 'http://127.0.0.1:0';
}

function startApi(exePath, readyFile, listenUrl) {
  // 令牌经环境变量传入，不出现在命令行（命令行可被同机其它进程读到）。
  const environment = {
    ...process.env,
    DESKTOP_API_TOKEN: apiToken,
    DESKTOP_STRICT_CSP: '1'
  };

  log(`starting API sidecar on ${listenUrl}`);

  // 以前这里固定 stdio:'ignore'，后端的未处理异常堆栈全部被丢掉：崩溃只剩下一个
  // 0xE0434352（.NET 未处理异常）退出码，「关掉再打开就起不来」因此无从排查。
  // 现在把子进程的 stdout/stderr 写进日志文件；写不进去也不阻止启动。
  let consoleTarget = 'ignore';
  try {
    const logDirectory = path.join(app.getPath('userData'), 'logs');
    fs.mkdirSync(logDirectory, { recursive: true });
    const consoleLog = path.join(logDirectory, 'api-console.log');
    // 简易轮转：超过 2 MB 就清空，避免长年运行无限增长。
    try {
      if (fs.statSync(consoleLog).size > 2 * 1024 * 1024) fs.truncateSync(consoleLog, 0);
    } catch {
      // 文件还不存在。
    }
    consoleTarget = fs.openSync(consoleLog, 'a');
  } catch (error) {
    log(`failed to open api console log: ${error.message}`);
  }

  const child = spawn(exePath, [
    '--urls', listenUrl,
    '--no-browser',
    '--desktop-ready-file', readyFile,
    '--desktop-data-root', userDataRoot()
  ], {
    cwd: path.dirname(exePath),
    env: environment,
    windowsHide: true,
    // 关窗口不关后台：子进程必须脱离父进程的管道与控制台，
    // 否则父进程一退出它就会收到 EPIPE。日志由 API 自己写文件。
    detached: true,
    stdio: ['ignore', consoleTarget, consoleTarget]
  });

  child.on('exit', (code, signal) => {
    log(`API sidecar exited (code=${code}, signal=${signal})`);
    if (apiProcess === child) apiProcess = null;
    if (isQuitting || intentionalStop) return;

    // 以前这里直接 dialog.showErrorBox + app.exit(1)：后端一崩，窗口连同未保存的输入
    // 一起被强杀。现在先尝试自动恢复（重新拉起，或接管另一个还活着的实例）。
    void recoverBackend('后端进程意外退出', { allowSpawn: true });
  });

  // 让本进程可以退出而不等待子进程；后台服务的生命周期不挂在窗口上。
  child.unref();

  return child;
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function waitForReadyFile(readyFile) {
  const deadline = Date.now() + READY_TIMEOUT_MS;

  while (Date.now() < deadline) {
    if (isQuitting) throw new Error('应用正在退出。');

    if (fs.existsSync(readyFile)) {
      try {
        const payload = JSON.parse(fs.readFileSync(readyFile, 'utf8'));
        if (payload && typeof payload.url === 'string' && payload.url.length > 0) {
          log(`ready file detected after ${Date.now() - startupBeganAt}ms`);
          return payload.url;
        }
      } catch {
        // 可能是写入过程中的半截文件，稍后重试。
      }
    }

    // 60ms 而不是 200ms：文件出现到我们看见它，平均白等 100ms，而每次 stat 只要几十微秒。
    await sleep(60);
  }

  throw new Error('等待 API 就绪超时（ready 文件未出现）。');
}

async function waitForHealth(baseUrl) {
  const deadline = Date.now() + HEALTH_TIMEOUT_MS;

  while (Date.now() < deadline) {
    if (isQuitting) throw new Error('应用正在退出。');

    try {
      const response = await fetch(`${baseUrl}/api/health`, {
        headers: apiToken ? { [TOKEN_HEADER]: apiToken } : {}
      });
      if (response.ok) {
        log(`health ok after ${Date.now() - startupBeganAt}ms`);
        return;
      }
    } catch {
      // 端口已开但 Kestrel 尚未就绪，继续等待。
    }

    // ready 文件已经写过，健康检查基本只会失败一次（端口刚绑定），间隔别设太大。
    await sleep(120);
  }

  throw new Error('API 健康检查超时。');
}

/**
 * 给发往本机后端的请求注入令牌。
 *
 * <p>
 * 关键是**只注册一次、地址动态判断**：以前的实现把 `baseUrl` 闭包进过滤器 URL，
 * 后端换了端口（重启必然换，因为默认是随机端口）之后这个过滤器就再也匹配不上，
 * 于是所有请求都缺令牌、界面直接 401/离线。现在过滤器只限定 `127.0.0.1`，
 * 具体端口在回调里跟当前的 `apiBaseUrl` 比对。
 * </p>
 *
 * <p>
 * Chrome 匹配模式不含端口（端口被当作通配），所以 `http://127.0.0.1/*` 能覆盖任意端口。
 * </p>
 */
function installTokenHeader() {
  session.defaultSession.webRequest.onBeforeSendHeaders(
    { urls: ['http://127.0.0.1/*', 'http://localhost/*'] },
    (details, callback) => {
      // apiToken 为空（接管命令行启动的实例）时不发头；
      // 也不能提前 return 不注册监听器——那样一旦后期自动恢复拉起了带令牌的新后端，
      // 就再也没机会补上注入，界面会变成全部 401。
      if (apiToken && apiBaseUrl && details.url.startsWith(apiBaseUrl)) {
        details.requestHeaders[TOKEN_HEADER] = apiToken;
      }
      callback({ requestHeaders: details.requestHeaders });
    }
  );
}

/**
 * 应用图标在运行时的真实位置。
 *
 * 开发时 main.js 在 desktop-electron/，上一级就是仓库根的 assets/app.ico；
 * 打包后 main.js 位于 resources/app.asar，__dirname 的上一级是 resources/，
 * 图标由 electron-builder 的 extraResources 放到 resources/assets/app.ico。
 * 两个位置都要认——只认前一个的话，安装版取不到图标，Tray 会是一块空白。
 */
function appIconPath() {
  const candidates = [
    path.join(__dirname, '..', 'assets', 'app.ico'),
    path.join(process.resourcesPath || '', 'assets', 'app.ico')
  ];
  return candidates.find(candidate => fs.existsSync(candidate)) ?? candidates[0];
}

/**
 * 命令行是否要求「只后台工作」。
 *
 * 计划任务到点拉起的就是这一种（--background），它只该弹右下角通知。
 * 若按普通双击处理，主窗口会被顶到前台并抢焦点——那正是需求明确禁止的行为。
 */
function isBackgroundLaunch(argv) {
  return Array.isArray(argv) && argv.includes('--background');
}

function createWindow(baseUrl) {
  mainWindow = new BrowserWindow({
    width: 1280,
    height: 860,
    minWidth: 960,
    minHeight: 640,
    show: false,
    backgroundColor: '#f5f7f4',
    title: APP_DISPLAY_NAME,
    icon: appIconPath(),
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      webSecurity: true,
      spellcheck: false
    }
  });

  // 外链一律交给系统浏览器，禁止在应用内导航到其它源。
  mainWindow.webContents.setWindowOpenHandler(({ url }) => {
    openExternal(url);
    return { action: 'deny' };
  });

  mainWindow.webContents.on('will-navigate', (event, url) => {
    // 比对当前的 apiBaseUrl 而不是启动时捕获的那个：自动恢复后地址会变，
    // 用旧值会把恢复后的正常导航也拦下来。
    if (!apiBaseUrl || !url.startsWith(apiBaseUrl)) {
      event.preventDefault();
      openExternal(url);
    }
  });

  mainWindow.webContents.on('will-attach-webview', (event) => event.preventDefault());

  // 浏览器兜底下载（例如导出知识库包）也要让用户自己选目录：
  // 不接管的话 Electron 会默默丢进系统下载目录，用户既没选过、也找不到。
  // 只在第一次建窗时注册：second-instance 重建窗口会再次走到这里，
  // 重复注册会让同一次下载弹两个保存对话框。
  if (!downloadHandlerInstalled) {
    downloadHandlerInstalled = true;
    session.defaultSession.on('will-download', (_event, item) => {
      const target = dialog.showSaveDialogSync(mainWindow, {
        title: '保存文件',
        defaultPath: path.join(app.getPath('downloads'), item.getFilename()),
        buttonLabel: '保存'
      });

      if (!target) {
        item.cancel();
        return;
      }

      item.setSavePath(target);
      item.once('done', (_doneEvent, state) => log(`download ${item.getFilename()} -> ${target} (${state})`));
    });
  }

  mainWindow.once('ready-to-show', () => {
    if (mainWindow) mainWindow.show();
    // 主窗口一出来就把启动画面收掉：两个窗口同时存在会抢焦点。
    closeSplash();
    log(`main window shown at ${Date.now() - startupBeganAt}ms`);
  });

  // 点 × 不退出：隐藏到托盘，否则关窗后到点提醒就没人发了。
  // 托盘「退出」/ 更新安装 / 系统关机都会先置 isQuitting，这时必须放行。
  // tray 为空（创建失败）时也不拦：宁可关窗退出，也不要留下一个看不见的后台进程。
  mainWindow.on('close', (event) => {
    if (isQuitting || !tray || !readPrefs().closeToTray) return;
    event.preventDefault();
    mainWindow.hide();
    showTrayHint();
    log('main window hidden to tray');
  });

  mainWindow.on('closed', () => { mainWindow = null; });

  mainWindow.loadURL(baseUrl);
  log(`window loaded ${baseUrl}`);
}

/**
 * 建托盘图标。只在应用就绪后调用一次。
 *
 * 图标路径走 appIconPath()：开发期在仓库根 assets/，安装版在 resources/assets/
 * （由 electron-builder 的 extraResources 放进去）。取不到时仍建一个空图标托盘，
 * 至少菜单还能用，不会因为一张图把整个常驻能力搞没。
 */
function createTray() {
  if (tray) return;

  const iconPath = appIconPath();
  let image = nativeImage.createFromPath(iconPath);
  if (image.isEmpty()) {
    log(`tray icon missing or unreadable at ${iconPath}`);
    image = nativeImage.createEmpty();
  }

  tray = new Tray(image);
  tray.setToolTip(APP_DISPLAY_NAME);
  // 左键单击与双击都打开主界面：Windows 上两种习惯都有，重复调用是幂等的。
  tray.on('click', () => showMainWindow());
  tray.on('double-click', () => showMainWindow());
  refreshTrayMenu();
  log('tray created');
}

/** 重建托盘右键菜单（静默状态变化后要刷新，否则菜单文案会停在旧状态）。 */
function refreshTrayMenu() {
  if (!tray) return;

  const muted = isRemindersMuted();
  tray.setContextMenu(Menu.buildFromTemplate([
    { label: '打开主界面', click: () => showMainWindow() },
    { label: '待办清单', click: () => showMainWindow('todos') },
    { type: 'separator' },
    muted
      ? { label: '取消静默提醒', click: () => setRemindersMuted(0) }
      : { label: '静默 1 小时', click: () => setRemindersMuted(60) },
    { type: 'separator' },
    {
      label: '退出',
      // 只调 app.quit()：清理逻辑在 before-quit 里，提前置 isQuitting 会把它跳过。
      click: () => app.quit()
    }
  ]));
}

/** 首次隐藏到托盘时提示一次，之后不再打扰。 */
function showTrayHint() {
  if (!tray) return;
  if (trayHintShownInSession || readPrefs().trayHintShown) return;

  trayHintShownInSession = true;
  writePrefs({ trayHintShown: true });

  try {
    tray.displayBalloon({
      title: APP_DISPLAY_NAME,
      content: '已最小化到托盘，到点仍会弹出提醒。双击右下角图标可重新打开。',
      iconType: 'info'
    });
  } catch (error) {
    // displayBalloon 只有 Windows 支持，其它平台忽略即可。
    log(`tray balloon unavailable: ${error.message}`);
  }
}

/**
 * 显示（或重建）主窗口。
 *
 * @param {string} [view] 需要切换到的视图名，例如 `todos`。
 */
function showMainWindow(view) {
  if (isQuitting) return;

  if (!mainWindow || mainWindow.isDestroyed()) {
    if (!apiBaseUrl) {
      log('open request ignored: backend not ready yet');
      return;
    }
    log('recreating main window on demand');
    createWindow(apiBaseUrl);
  }

  if (mainWindow.isMinimized()) mainWindow.restore();
  mainWindow.show();
  mainWindow.focus();
  if (view) navigateRenderer(view);
}

/** 让渲染进程切换到指定视图。页面还没加载完就等加载完再发，否则消息会丢。 */
function navigateRenderer(view) {
  if (!mainWindow || mainWindow.isDestroyed()) return;

  const send = () => {
    try {
      mainWindow.webContents.send('desktop:navigate', view);
    } catch (error) {
      log(`navigate renderer failed: ${error.message}`);
    }
  };

  if (mainWindow.webContents.isLoading()) mainWindow.webContents.once('did-finish-load', send);
  else send();
}

/** 当前是否处于全局静默。 */
function isRemindersMuted() {
  return remindersMutedUntil > Date.now();
}

/**
 * 设置全局静默。
 *
 * @param {number} minutes 静默分钟数；0 表示立即取消。
 */
function setRemindersMuted(minutes) {
  const value = Number.isFinite(minutes) ? Math.max(0, Math.trunc(minutes)) : 0;
  remindersMutedUntil = value === 0 ? 0 : Date.now() + value * 60_000;

  if (value > 0) {
    const until = new Date(remindersMutedUntil);
    log(`reminders muted until ${until.toISOString()}`);
  } else {
    log('reminders unmuted');
  }

  refreshTrayMenu();
  return { muted: isRemindersMuted(), mutedUntil: value === 0 ? null : new Date(remindersMutedUntil).toISOString() };
}

/**
 * 弹一条右下角通知。
 *
 * <p>
 * 刻意不复用窗口内的提示：用户可能已经把窗口关到托盘，此时渲染进程不存在，
 * 只有主进程的 Notification 还能弹出来。
 * </p>
 *
 * <p>
 * toast 不可用（`Notification.isSupported()` 为 false，常见于受限会话 / 精简系统）时
 * 退回托盘气泡。两者都不可用才丢弃——丢弃必须留下日志，否则用户只会觉得"提醒坏了"。
 * </p>
 *
 * @param {{ title?: string, notes?: string|null, eventTime?: string, endTime?: string|null, occurrence?: string }} notice
 */
function showTodoNotification(notice) {
  if (!notice || typeof notice.title !== 'string' || notice.title.length === 0) return;

  if (isRemindersMuted()) {
    log(`reminder suppressed (muted): ${notice.title}`);
    return;
  }

  const time = notice.endTime ? `${notice.eventTime}–${notice.endTime}` : notice.eventTime;
  const body = notice.notes ? `${time} · ${notice.notes}` : String(time ?? '');

  if (canShowToast()) {
    try {
      const iconPath = appIconPath();
      const notification = new Notification({
        title: notice.title,
        body,
        ...(fs.existsSync(iconPath) ? { icon: iconPath } : {}),
        // 到点提醒需要声音：静音走单条 muted 或托盘「静默 1 小时」。
        silent: false
      });

      notification.on('click', () => showMainWindow('todos'));
      notification.on('failed', (_event, error) => log(`notification failed: ${error}`));
      notification.show();
      log(`reminder shown: ${notice.title} @ ${notice.occurrence ?? 'now'}`);
      // 响完一条，堆顶已经变了：把计划任务重新武装到下一条。
      void syncTodoTask();
      return;
    } catch (error) {
      log(`notification threw: ${error.message}`);
    }
  }

  // 兜底：托盘气泡是老 API，在 toast 不可用的会话里往往还能用。
  try {
    if (tray) {
      tray.displayBalloon({
        title: notice.title,
        content: body || APP_DISPLAY_NAME,
        iconType: 'info'
      });
      log(`reminder shown via tray balloon: ${notice.title}`);
      void syncTodoTask();
      return;
    }
  } catch (error) {
    log(`tray balloon threw: ${error.message}`);
  }

  log(`reminder dropped (no notification channel): ${notice.title}`);
}

/**
 * toast 是否可用。只探一次：`Notification.isSupported()` 在同一进程内不会变，
 * 每次提醒都探会让日志里全是同一句话。
 */
function canShowToast() {
  if (toastSupportChecked) return toastSupported;

  toastSupportChecked = true;
  try {
    toastSupported = Notification.isSupported();
  } catch {
    toastSupported = false;
  }

  if (!toastSupported) log('toast notifications unavailable; falling back to tray balloon');
  return toastSupported;
}

/**
 * 冷启动补发：把已经到点但没人弹过的提醒取回来立刻弹掉。
 *
 * 场景是笔记本合盖两天再打开、或计划任务刚把应用拉起来——那段时间调度器没在跑，
 * 数据库里攒着过期的 next_remind_at。
 */
async function runReminderCatchUp() {
  if (!apiBaseUrl || isQuitting) return;

  try {
    const response = await fetch(`${apiBaseUrl}/api/todos/due`, {
      headers: apiToken ? { [TOKEN_HEADER]: apiToken } : {}
    });
    if (!response.ok) {
      log(`reminder catch-up skipped: HTTP ${response.status}`);
      return;
    }

    const notices = await response.json();
    if (!Array.isArray(notices) || notices.length === 0) return;

    log(`reminder catch-up delivered ${notices.length} item(s)`);
    notices.forEach(showTodoNotification);
  } catch (error) {
    log(`reminder catch-up failed: ${error.message}`);
  }
}

/** 启动提醒订阅（先补发，再挂长连接）。重复调用是安全的。 */
function startReminderWatcher() {
  stopReminderWatcher();

  runReminderCatchUp()
    .catch((error) => log(`reminder catch-up error: ${error.message}`))
    // 补发会推进 next_remind_at，因此计划任务必须在这之后再对一次。
    .then(() => { void syncTodoTask(); })
    .finally(() => {
      connectReminderStream().catch((error) => log(`reminder stream start failed: ${error.message}`));
    });
}

/** 断开提醒订阅与重连定时器。 */
function stopReminderWatcher() {
  if (reminderRetryTimer) {
    clearTimeout(reminderRetryTimer);
    reminderRetryTimer = null;
  }
  if (reminderAbort) {
    reminderAbort.abort();
    reminderAbort = null;
  }
}

/**
 * 挂上 `/api/todos/events` 的 SSE 长连接，按帧解析 `data: {...}`。
 *
 * 用 fetch 而不是 EventSource：EventSource 在渲染进程里没有令牌头，
 * 而令牌绝不能下发给渲染进程（见文件顶部原则）。
 */
async function connectReminderStream() {
  if (isQuitting || !apiBaseUrl) return;

  const controller = new AbortController();
  reminderAbort = controller;

  try {
    const response = await fetch(`${apiBaseUrl}/api/todos/events`, {
      headers: apiToken ? { [TOKEN_HEADER]: apiToken } : {},
      signal: controller.signal
    });

    if (!response.ok || !response.body) throw new Error(`stream responded ${response.status}`);

    reminderRetryDelay = 2000;
    log('reminder stream connected');

    const decoder = new TextDecoder();
    let buffer = '';

    for await (const chunk of response.body) {
      buffer += decoder.decode(chunk, { stream: true });

      let boundary = buffer.indexOf('\n\n');
      while (boundary >= 0) {
        const frame = buffer.slice(0, boundary);
        buffer = buffer.slice(boundary + 2);

        const payload = frame
          .split('\n')
          .filter((line) => line.startsWith('data:'))
          .map((line) => line.slice(5).trim())
          .join('\n');

        if (payload) {
          try {
            showTodoNotification(JSON.parse(payload));
          } catch (error) {
            log(`bad reminder frame: ${error.message}`);
          }
        }

        boundary = buffer.indexOf('\n\n');
      }
    }
  } catch (error) {
    if (controller.signal.aborted || isQuitting) return;
    log(`reminder stream interrupted: ${error.message}`);
  } finally {
    if (reminderAbort === controller) reminderAbort = null;
  }

  scheduleReminderReconnect();
}

/**
 * 断线重连（指数退避，封顶 30 秒）。
 *
 * 后端自动恢复会换端口，而重连时读的是最新的 apiBaseUrl，所以这里不需要额外刷新地址。
 */
function scheduleReminderReconnect() {
  if (isQuitting || reminderRetryTimer) return;

  const delay = reminderRetryDelay;
  reminderRetryDelay = Math.min(reminderRetryDelay * 2, 30_000);

  log(`reminder stream reconnecting in ${delay}ms`);
  reminderRetryTimer = setTimeout(() => {
    reminderRetryTimer = null;
    // 重连前先补一次：断线期间的提醒由路径 /due 找回，不指望服务端重放。
    runReminderCatchUp()
      .catch((error) => log(`reminder catch-up error: ${error.message}`))
      .then(() => { void syncTodoTask(); })
      .finally(() => {
        connectReminderStream().catch((error) => log(`reminder stream restart failed: ${error.message}`));
      });
  }, delay);

  reminderRetryTimer.unref?.();
}

/**
 * 执行外部命令并收拢成 `{ code, stdout, stderr }`。
 *
 * 只为了让 `todoTasks.js` 的调用方不必关心 Node 回调风格，也便于测试注入。
 *
 * @param {string} file 可执行文件
 * @param {string[]} args 参数
 * @param {number} [timeoutMs] 超时；`schtasks` 正常在 100ms 内返回
 * @returns {Promise<{ code: number, stdout: string, stderr: string }>}
 */
function execFileAsync(file, args, timeoutMs = 15_000) {
  return new Promise((resolve) => {
    execFile(file, args, { windowsHide: true, timeout: timeoutMs }, (error, stdout, stderr) => {
      const code = error ? (typeof error.code === 'number' ? error.code : -1) : 0;
      resolve({ code, stdout: stdout ?? '', stderr: stderr ?? '' });
    });
  });
}

/**
 * 建计划任务注册器。
 *
 * 只在 Windows 且已打包时启用：开发态 `process.execPath` 是 electron.exe，
 * 注册出去的任务会以「electron 打开一个空目录」的形式运行，毫无意义还会污染任务库。
 * 需要手工验证时设 `MAF_FORCE_TODO_TASK=1` 强制打开。
 */
function createTodoTaskRegistrarIfPossible() {
  if (process.platform !== 'win32') {
    log('todo task registrar disabled: not Windows');
    return null;
  }

  if (typeof createTodoTaskRegistrar !== 'function') {
    // 打包漏文件时走到这里（见文件头 require 处的说明），只降级不崩。
    log(`todo task registrar unavailable: ${todoTasksModuleError ? todoTasksModuleError.message : 'module not loaded'}`);
    return null;
  }

  if (!app.isPackaged && process.env.MAF_FORCE_TODO_TASK !== '1') {
    log('todo task registrar disabled: not packaged (set MAF_FORCE_TODO_TASK=1 to force)');
    return null;
  }

  try {
    return createTodoTaskRegistrar({
      log,
      taskName: TODO_TASK_NAME,
      // 打包后 process.execPath 就是安装目录里的 Zhijian.exe。
      command: process.execPath,
      arguments: '--background',
      workingDirectory: runtimeDirectory(),
      execFile: execFileAsync,
      writeFile: (file, data, encoding) => {
        fs.mkdirSync(path.dirname(file), { recursive: true });
        fs.writeFileSync(file, data, encoding);
      }
    });
  } catch (error) {
    log(`todo task registrar unavailable: ${error.message}`);
    return null;
  }
}

/**
 * 让计划任务与「下一条提醒」保持一致（四处调用：启动、每条提醒处理完、重连、后台被拉起）。
 *
 * 任何失败都只记日志：企业策略禁建任务时必须降级为「仅在应用运行时提醒」，不能整体失效。
 */
async function syncTodoTask(options = {}) {
  if (!todoTasks || !apiBaseUrl) return;
  // 退出流程里也要允许最后一次同步（force）：那时 isQuitting 已置真，
  // 而这次同步决定的是「应用关掉后系统还会不会在正确时刻拉起它」。
  if (isQuitting && !options.force) return;

  // 必须带超时：退出流程会 await 它，后端若已半死，没有超时就会拖到硬退出兜底。
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 5_000);

  try {
    const response = await fetch(`${apiBaseUrl}/api/todos/next-wake`, {
      headers: apiToken ? { [TOKEN_HEADER]: apiToken } : {},
      signal: controller.signal
    });

    if (!response.ok) {
      log(`todo task sync skipped: HTTP ${response.status}`);
      return;
    }

    await todoTasks.sync(await response.json());
  } catch (error) {
    log(`todo task sync failed: ${error.message}`);
  } finally {
    clearTimeout(timer);
  }
}

function openExternal(url) {
  try {
    const parsed = new URL(url);
    if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
      shell.openExternal(url);
    }
  } catch {
    // 非法 URL 直接忽略。
  }
}

/**
 * 启动画面。
 *
 * 为什么需要：真正的首屏要等「.NET 主机起来 + 便携数据库就绪 + 建表检查完成 + Kestrel 监听」，
 * 冷启动是秒级。这段时间里如果什么都不画，用户会以为双击没生效、再点一次（于是变成
 * 「程序已经在运行」的困惑）。启动画面的价值不是装饰，而是**立刻证明点击被接收到**，
 * 并且用一句文案说明现在卡在哪一步。
 *
 * 实现取最小依赖：一个本地 HTML（不联网、不加载字体、无 JS 依赖），文案由主进程用
 * `executeJavaScript` 直接写进 DOM——这样 splash 页面不需要 preload，也不需要开
 * nodeIntegration。
 */
function createSplash() {
  if (splashWindow || splashClosed) return;

  splashWindow = new BrowserWindow({
    width: 380,
    height: 250,
    frame: false,
    resizable: false,
    movable: true,
    maximizable: false,
    minimizable: false,
    fullscreenable: false,
    center: true,
    show: false,
    backgroundColor: '#f4f8f4',
    skipTaskbar: false,
    title: APP_DISPLAY_NAME,
    webPreferences: {
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      spellcheck: false
    }
  });

  splashWindow.once('ready-to-show', () => {
    // 先按住不发：快路径（接管已在跑的后端）不该看到闪一下的画面。
    splashShowTimer = setTimeout(() => {
      splashShowTimer = null;
      if (splashWindow && !splashWindow.isDestroyed() && !mainWindow?.isVisible()) {
        splashWindow.show();
        log(`splash shown at ${Date.now() - startupBeganAt}ms`);
      }
    }, SPLASH_DELAY_MS);
  });

  splashWindow.on('closed', () => {
    splashWindow = null;
  });

  splashWindow.loadFile(path.join(__dirname, 'splash.html'));

  splashWindow.webContents.on('did-finish-load', () => {
    // 页面加载完成后补写版本号，并把「最后一次想显示的状态」重新贴上去：
    // 在 did-finish-load 之前调用的 setSplashPhase 会因为页面还没就绪而被丢弃。
    setSplashVersion(`版本 ${app.getVersion()}`);
    if (lastSplashPhase) setSplashPhase(lastSplashPhase);
    applySplashGif();
  });
}

/** 允许用一张 gif 顶掉内置图标动画：把 splash.gif 放到 desktop-electron\ 下即可。 */
function applySplashGif() {
  if (!splashWindow || splashWindow.isDestroyed()) return;

  const gifPath = path.join(__dirname, 'splash.gif');
  if (!fs.existsSync(gifPath)) return;

  const href = pathToFileURL(gifPath).href;
  splashWindow.webContents
    .executeJavaScript(
      `(() => {
        const image = document.getElementById('splash-gif');
        if (!image) return;
        image.src = ${JSON.stringify(href)};
        image.hidden = false;
        document.body.classList.add('with-gif');
      })()`
    )
    .catch((error) => log(`splash gif failed: ${error.message}`));
}

/** 更新启动画面上的状态文案；画面不在（已关/未建）时静默跳过。 */
function setSplashPhase(text) {
  lastSplashPhase = text;
  if (!splashWindow || splashWindow.isDestroyed()) return;

  splashWindow.webContents
    .executeJavaScript(
      `(() => {
        const phase = document.getElementById('phase');
        if (phase) phase.textContent = ${JSON.stringify(text)};
      })()`
    )
    .catch(() => {
      // 页面还没加载完时执行会失败，忽略即可：did-finish-load 会用 lastSplashPhase 补上。
    });
}

/** 右下角的版本号。与状态文案分开写，避免互相覆盖。 */
function setSplashVersion(text) {
  if (!splashWindow || splashWindow.isDestroyed()) return;

  splashWindow.webContents
    .executeJavaScript(
      `(() => {
        const version = document.getElementById('version');
        if (version) version.textContent = ${JSON.stringify(text)};
      })()`
    )
    .catch(() => { });
}

/** 关闭启动画面：先淡出再销毁，避免生硬地"啪"一下消失。 */
function closeSplash() {
  if (splashShowTimer) {
    clearTimeout(splashShowTimer);
    splashShowTimer = null;
  }
  if (!splashWindow || splashWindow.isDestroyed()) {
    splashClosed = true;
    return;
  }

  const window = splashWindow;
  splashWindow = null;
  splashClosed = true;

  window.webContents
    .executeJavaScript(`document.documentElement.classList.add('leaving')`)
    .catch(() => { })
    .finally(() => {
      setTimeout(() => {
        if (!window.isDestroyed()) window.destroy();
      }, 200);
    });
}

function installMenu() {
  // Windows 上不再把菜单整块去掉：「检查更新」需要一个入口，
  // 否则用户只能靠启动时的自动检查，发现问题也无从手动重试。
  const template = [];

  if (process.platform === 'darwin') {
    template.push({ role: 'appMenu' });
  }

  template.push(
    {
      label: '文件',
      submenu: [
        process.platform === 'darwin' ? { role: 'close', label: '关闭窗口' } : { role: 'quit', label: '退出' }
      ]
    },
    {
      label: '帮助',
      submenu: [
        {
          label: '检查更新',
          click: () => {
            if (!updater) return;
            updater.check({ manual: true }).then((state) => {
              // 手动检查必须给反馈，否则用户会以为按钮没生效。
              if (state.phase === 'up-to-date') {
                dialog.showMessageBox(mainWindow, {
                  type: 'info',
                  title: '检查更新',
                  message: '当前已是最新版本。',
                  detail: `版本 ${app.getVersion()}`
                });
              } else if (state.phase === 'error' || state.phase === 'disabled') {
                dialog.showMessageBox(mainWindow, {
                  type: 'warning',
                  title: '检查更新',
                  message: state.error || '暂时无法检查更新。',
                  detail: '可以设置环境变量 MAF_UPDATE_URL，或在用户数据目录写 update-feed.json。'
                });
              }
            });
          }
        },
        { type: 'separator' },
        {
          label: '关于',
          click: () => {
            dialog.showMessageBox(mainWindow, {
              type: 'info',
              title: `关于 ${APP_DISPLAY_NAME}`,
              message: `${APP_DISPLAY_NAME} ${app.getVersion()}`,
              detail: `Electron ${process.versions.electron} · Chromium ${process.versions.chrome}\n数据目录：${userDataRoot()}`
            });
          }
        }
      ]
    }
  );

  Menu.setApplicationMenu(Menu.buildFromTemplate(template));
}

async function stopApi() {
  if (!apiBaseUrl) return;

  // 标记这是「主动停止」：期间 child 的 exit 属预期，不能触发自动恢复，
  // 否则安装器要替换的文件会被新拉起的后端重新锁住。
  intentionalStop = true;
  stopWatchdog();

  // 先把子进程句柄抓到本地变量：startApi 的 exit 回调会把全局 apiProcess 置 null，
  // 下面「等它退出」的循环期间子进程完全可能刚好退出。继续读全局变量的话，
  // 下一轮就是 null.exitCode → TypeError；异常被 before-quit 的 async 监听器吞掉，
  // 后面的 app.exit(0) 永远不执行，进程会变成「没有窗口、没有后端、却占着单实例锁」
  // 的僵尸壳——用户之后再点图标，新进程在 requestSingleInstanceLock 处静默退出，
  // 表现就是「启动不了」（2026-10-31 实测到过一次）。
  const child = apiOwned ? apiProcess : null;

  try {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 5000);
    await fetch(`${apiBaseUrl}/api/desktop/shutdown`, {
      method: 'POST',
      headers: apiToken ? { [TOKEN_HEADER]: apiToken } : {},
      signal: controller.signal
    });
    clearTimeout(timer);
    log('shutdown requested');
  } catch (error) {
    log(`shutdown request failed: ${error.message}`);
  }

  // 后台可能不是本窗口拉起的：那种情况下后端自己会退，窗口不等它。
  if (!child || child.exitCode !== null) return;

  const deadline = Date.now() + SHUTDOWN_TIMEOUT_MS;
  while (Date.now() < deadline) {
    if (child.exitCode !== null) {
      log('API sidecar stopped gracefully');
      return;
    }
    await sleep(150);
  }

  log('API sidecar did not stop in time, killing');

  // 强杀之前必须先把便携数据库停干净。
  // 否则 pg_ctl stop 会被连同 API 一起腰断，留下「postgres 进程还在、端口还在、
  // 但不接受新连接」的中间态；下次启动时数据目录里的 postmaster.pid 仍然有效，
  // pg_ctl start 会直接拒绝启动，上层看到的就是一个没有堆栈的启动崩溃。
  // --stop-portable-postgres 是安装器用的同一个同步钩子，只停库、不启动 Web 主机。
  await stopPortablePostgresQuietly();

  try {
    child.kill();
  } catch (error) {
    log(`kill failed: ${error.message}`);
  }
}

/**
 * 同步地把便携 PostgreSQL 停干净（最长等 90 秒）。
 * 失败只记日志：这一步是「尽量干净」，不能因为停不掉就不杀进程。
 */
async function stopPortablePostgresQuietly() {
  const exePath = resolveApiExecutable();
  if (!exePath) return;

  await new Promise((resolve) => {
    let done = false;
    const finish = (message) => {
      if (done) return;
      done = true;
      log(message);
      resolve();
    };

    try {
      const child = spawn(exePath, ['--stop-portable-postgres'], {
        cwd: path.dirname(exePath),
        windowsHide: true,
        stdio: 'ignore'
      });
      child.once('exit', (code) => finish(`portable PostgreSQL stop hook exited (code=${code})`));
      child.once('error', (error) => finish(`portable PostgreSQL stop hook failed: ${error.message}`));
      // 兜底：钩子本身也可能卡住，但不要拖住退出流程。
      setTimeout(() => {
        try {
          child.kill();
        } catch {
          // 忽略。
        }
        finish('portable PostgreSQL stop hook timed out');
      }, 90_000).unref?.();
    } catch (error) {
      finish(`portable PostgreSQL stop hook could not start: ${error.message}`);
    }
  });
}

/**
 * 探测某个地址上是否有活着的后端。
 * /api/desktop/info 只在回环来源上应答，所以这里能通基本就能确定是本机后端。
 */
async function probeBackend(url, token) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 3000);

  try {
    const response = await fetch(`${url}/api/desktop/info`, {
      headers: token ? { [TOKEN_HEADER]: token } : {},
      signal: controller.signal
    });
    if (!response.ok) return null;
    return await response.json();
  } catch {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

/**
 * 探测后端「能不能干活」：只有数据库可用、且业务连接池还能拿到连接时才 200。
 *
 * 单独一个函数的理由：它和 probeBackend 回答的是不同问题。
 * probeBackend 只看进程活不活；进程活着但连接池被耗尽时它照样 200，
 * 于是以前那种「挂一会儿就连不上」的故障永远不会被看门狗发现。
 */
async function probeHealth(url, token) {
  const controller = new AbortController();
  // 后端自身的建连超时是 5 秒，这里给 8 秒，避免把「慢」误判成「坏」。
  const timer = setTimeout(() => controller.abort(), 8000);

  try {
    const response = await fetch(`${url}/api/health`, {
      headers: token ? { [TOKEN_HEADER]: token } : {},
      signal: controller.signal
    });
    return response.ok;
  } catch {
    return false;
  } finally {
    clearTimeout(timer);
  }
}

/**
 * 后台服务可能早就以命令行 / 系统服务的方式跑着了。
 * 这时读发现文件、探活一次，通了就直接接管——绝不再拉起第二个后端
 * （两个实例会抢同一个便携 PostgreSQL、同一份数据目录，还会抢同一个端口）。
 */
async function attachExistingBackend() {
  const info = readJsonFile(runtimeInfoPath());
  if (!info || typeof info.url !== 'string' || !info.url.startsWith('http://127.0.0.1:')) return null;

  let token = null;
  try {
    token = (fs.readFileSync(runtimeTokenPath(), 'utf8') ?? '').trim() || null;
  } catch {
    // 命令行 / 服务方式启动时没有令牌文件（也就不需要令牌），属正常情况。
    token = null;
  }

  const probe = await probeBackend(info.url, token);
  if (!probe) {
    log(`runtime file points at ${info.url} but nothing answered; will start our own backend`);
    return null;
  }

  apiBaseUrl = info.url;
  apiToken = token;
  apiOwned = false;
  log(`attached to running API at ${info.url} (pid=${probe.processId})`);
  return info.url;
}

/**
 * 进程是否还活着。
 * 用于在“探活失败”时区分「后端真的没了」与「后端还活着但一时没应答」：
 * 后者绝不能拉起第二个实例。信号 0 不做任何事，只做存在性检查；
 * EPERM 表示进程存在但无权限，同样算活着。
 */
function isProcessAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    return error.code === 'EPERM';
  }
}

/**
 * 确保有一个可用的后端，返回它的地址；失败抛错。
 *
 * 顺序：先接管已经跑着的实例（可能刚被自动恢复拉起，端口与上次不同），
 * 再自己拉起。绝不并存两个后端——它们会抢同一个便携 PostgreSQL、同一份数据目录与端口。
 */
async function ensureBackend() {
  if (await attachExistingBackend()) return apiBaseUrl;

  // 运行时文件指向的进程还活着，却探活失败：可能是数据库 checkpoint / GC 卡了一下。
  // 这时**绝对不能**再拉一个后端——两个实例会抢同一个便携 PostgreSQL 与数据目录。
  // 给它一个宽限期，实在不行就报错交给上层去重试，而不是盲目 spawn。
  const recorded = readJsonFile(runtimeInfoPath());
  if (recorded && isProcessAlive(recorded.processId)) {
    log(`runtime file points at live pid=${recorded.processId} but no response; waiting for it`);
    for (let attempt = 0; attempt < 5; attempt += 1) {
      await sleep(2000);
      if (await attachExistingBackend()) return apiBaseUrl;
    }
    throw new Error(
      `已有后端进程（pid=${recorded.processId}）但不响应请求；为避免两个实例争抢数据库，不再启动第二个。`);
  }

  const exePath = resolveApiExecutable();
  if (!exePath) {
    throw new Error(`未找到 ${API_EXE_NAME}。请先执行 scripts\\Publish-Portable.ps1，或设置 MAF_API_EXE 指向已发布的可执行文件。`);
  }

  const readyFile = path.join(app.getPath('userData'), 'api-ready.json');
  try {
    fs.rmSync(readyFile, { force: true });
  } catch {
    // 忽略：下次写入会覆盖。
  }

  apiToken = crypto.randomBytes(32).toString('hex');
  apiOwned = true;
  // 先选地址再 spawn：专属端口被占用时在这里就回退到随机端口，
  // 而不是让后端 bind 失败、再走一轮恢复流程。
  const listenUrl = await chooseListenUrl(exePath);
  apiProcess = startApi(exePath, readyFile, listenUrl);
  apiBaseUrl = await waitForReadyFile(readyFile);
  await waitForHealth(apiBaseUrl);
  return apiBaseUrl;
}

/**
 * 后端丢失后把窗口接回一个新实例。
 *
 * 存在的理由：桌面版默认监听随机回环端口，后端重启就换端口，而窗口的地址是启动时
 * 固化的。没有这一步，用户只能手动重启整个应用——这正是“挂着不动就用不了”的成因。
 *
 * @param {string} reason 日志里的原因
 * @param {{ allowSpawn?: boolean }} [options] 是否允许拉起新进程（看护发现的故障允许；exit 回调里也已允许）
 */
function recoverBackend(reason, options = {}) {
  // 同一时刻只跑一个恢复流程：看护定时器与 exit 回调可能同时报障。
  if (recoveryInFlight) return recoveryInFlight;
  if (isQuitting || intentionalStop) return Promise.resolve(false);

  recoveryInFlight = (async () => {
    const sinceLast = Date.now() - lastRecoveryAt;
    if (sinceLast < RECOVERY_COOLDOWN_MS) {
      await sleep(RECOVERY_COOLDOWN_MS - sinceLast);
    }
    lastRecoveryAt = Date.now();

    if (recoveryAttempts >= RECOVERY_MAX_ATTEMPTS) {
      log(`recovery: giving up after ${recoveryAttempts} attempts`);
      stopWatchdog();
      dialog.showErrorBox('知识库服务无法恢复',
        `${reason}。已自动重试 ${recoveryAttempts} 次仍未成功。\n\n` +
        `日志：${path.join(userDataRoot(), 'logs')}\n\n` +
        '请确认没有安全软件拦截后端进程，然后重新启动应用。');
      return false;
    }

    recoveryAttempts += 1;
    log(`recovery attempt ${recoveryAttempts}: ${reason}`);

    try {
      // 先看有没有别的实例顶上来了（例如服务方式启动的那个），有就直接接管。
      const attached = await attachExistingBackend();
      if (!attached) {
        if (!options.allowSpawn) return false;
        await ensureBackend();
      }

      // 地址可能变了：令牌头过滤器按 apiBaseUrl 动态匹配，只要更新变量即可。
      // 恢复过程可能新建了带新令牌的后端，所以这里再调一次（幂等，同过滤器会替换旧监听器）。
      probeFailures = 0;
      recoveryAttempts = 0;
      installTokenHeader();

      if (mainWindow && !mainWindow.isDestroyed()) {
        log(`recovery: reloading window onto ${apiBaseUrl}`);
        await mainWindow.loadURL(apiBaseUrl);
        mainWindow.show();
      }

      log(`recovery succeeded, backend at ${apiBaseUrl}`);
      return true;
    } catch (error) {
      log(`recovery failed: ${error.message}`);
      return false;
    } finally {
      recoveryInFlight = null;
    }
  })();

  return recoveryInFlight;
}

/** 开始看护：连续 WATCHDOG_FAILURE_THRESHOLD 次探活失败才判定后端丢失。 */
function startWatchdog() {
  stopWatchdog();

  watchdogTimer = setInterval(async () => {
    if (isQuitting || intentionalStop || recoveryInFlight) return;
    if (!apiBaseUrl) return;

    // 用 /api/desktop/info 而不是 /api/health：前者还能证明「这个端口上是我们自己的后端」，
    // 避免端口被别的程序占用时误判为健康。
    const probe = await probeBackend(apiBaseUrl, apiToken);
    if (probe) {
      probeFailures = 0;

      // 后端进程还在，但它可能已经不能查库了——这种情况 /api/desktop/info 依然 200，
      // 光看它永远发现不了。实测故障：连接池被耗尽后所有查库请求 5 秒后失败，
      // 而 /api/desktop/info 一直正常，用户只能手动关掉再打开。
      // 所以再问一次 /api/health：它只有在「数据库可用、且业务连接池还能拿到连接」时才 200。
      const healthy = await probeHealth(apiBaseUrl, apiToken);
      if (healthy) {
        healthFailures = 0;
        return;
      }

      healthFailures += 1;
      log(`watchdog: health failed (${healthFailures}/${HEALTH_FAILURE_THRESHOLD})`);
      if (healthFailures >= HEALTH_FAILURE_THRESHOLD) {
        healthFailures = 0;
        await recoverBackend('数据库连接不可用', { allowSpawn: true });
      }
      return;
    }

    healthFailures = 0;
    probeFailures += 1;
    log(`watchdog: probe failed (${probeFailures}/${WATCHDOG_FAILURE_THRESHOLD})`);
    if (probeFailures >= WATCHDOG_FAILURE_THRESHOLD) {
      probeFailures = 0;
      await recoverBackend('长时间没有响应', { allowSpawn: true });
    }
  }, WATCHDOG_INTERVAL_MS);

  // 定时器不应阻止进程退出。
  watchdogTimer.unref?.();
}

function stopWatchdog() {
  if (watchdogTimer) {
    clearInterval(watchdogTimer);
    watchdogTimer = null;
  }
}

async function bootstrap() {
  // AUMID 必须在建窗口之前设置：Windows toast 靠它找开始菜单快捷方式来确定归属，
  // 不设置会出现「通知不显示」或显示成 electron.app。值必须与 electron-builder.yml 的 appId 一致。
  app.setAppUserModelId(APP_USER_MODEL_ID);

  // --background 是计划任务拉起时的参数：只进托盘、只弹通知，不建主窗口。
  const backgroundLaunch = isBackgroundLaunch(process.argv);

  if (!app.requestSingleInstanceLock()) {
    app.quit();
    return;
  }

  app.on('second-instance', (_event, argv) => {
    // 计划任务到点拉起的是 --background：它只能弹右下角通知，
    // 绝不能把主界面顶出来（用户可能正关着窗口、只用后台提醒）。
    // 已经有实例在跑时，这个事件是新进程让位前的最后信号，顺手补发一次：
    // 计划任务的触发时刻可能比本进程的定时器更准（例如刚从睡眠唤醒）。
    if (isBackgroundLaunch(argv)) {
      log('second instance requested in background mode; keeping the main window hidden');
      if (apiBaseUrl) {
        // 计划任务的触发时刻可能比本进程的定时器更准（例如刚从睡眠唤醒）：
        // 先补发错过的，再把任务重新武装到新的堆顶。
        runReminderCatchUp()
          .catch((error) => log(`background catch-up failed: ${error.message}`))
          .finally(() => { void syncTodoTask(); });
      }
      return;
    }

    // 窗口已经不在、但进程还活着（例如上一次退出被中断，只剩一个壳）：
    // 把主窗口重新建出来。否则用户再点一次图标，只会在 requestSingleInstanceLock
    // 那里拿到「已有一个实例」，而这个实例什么都不画——表现就是「启动不了」。
    if (!mainWindow || mainWindow.isDestroyed()) {
      if (!isQuitting && apiBaseUrl) {
        log('second instance requested while no window; recreating main window');
        createWindow(apiBaseUrl);
      }
      return;
    }
    if (mainWindow.isMinimized()) mainWindow.restore();
    mainWindow.focus();
  });

  await app.whenReady();

  installMenu();

  ipcMain.handle('desktop:open-external', (_event, url) => {
    if (typeof url === 'string') openExternal(url);
  });

  ipcMain.handle('desktop:app-info', () => ({
    version: app.getVersion(),
    electron: process.versions.electron,
    platform: process.platform,
    packaged: app.isPackaged
  }));

  ipcMain.handle('desktop:update-state', () => (updater ? updater.getState() : null));
  ipcMain.handle('desktop:update-check', () => (updater ? updater.check({ manual: true }) : null));
  ipcMain.handle('desktop:update-download', () => (updater ? updater.download() : null));

  // 后台服务与退出行为（设置页「后台服务」区块用）。
  ipcMain.handle('desktop:backend-state', () => ({
    mode: apiOwned ? 'spawned' : 'attached',
    processId: apiProcess?.pid ?? null,
    stopBackendOnExit: readPrefs().stopBackendOnExit
  }));

  ipcMain.handle('desktop:prefs-get', () => readPrefs());
  ipcMain.handle('desktop:prefs-set', (_event, patch) => writePrefs(patch));

  // 窗口与提醒（设置页 / 页面内「打开待办」入口用）。
  ipcMain.handle('desktop:window-show', (_event, view) => {
    showMainWindow(typeof view === 'string' && view ? view : undefined);
  });
  ipcMain.handle('desktop:reminders-state', () => ({
    muted: isRemindersMuted(),
    mutedUntil: isRemindersMuted() ? new Date(remindersMutedUntil).toISOString() : null
  }));
  ipcMain.handle('desktop:reminders-mute', (_event, minutes) => setRemindersMuted(minutes));

  // 页面改完待办就通知一次：计划任务的武装时刻要跟着新堆顶走。
  ipcMain.handle('desktop:todos-changed', () => { void syncTodoTask(); });

  // 安装前会把 API / 便携数据库停掉再退出，这里只负责把结果回传给界面。
  ipcMain.handle('desktop:update-install', async () => {
    if (!updater) return { ok: false, error: '更新组件未加载。' };
    return await updater.installNow();
  });

  // readyFile 的重建与清理已移进 ensureBackend（自动恢复会再次用到它），
  // 这里不再预先删除，避免两处各删一次、行为分叉。

  try {
    // 启动画面先建：它是文件页，不依赖后端，~100ms 就能画出来。
    // 顺序很重要——先给用户反馈，再去等后端，而不是反过来。
    // --background 启动不建画面：那是计划任务在后台拉起，弹一个窗口就是在打扰用户。
    if (!backgroundLaunch) {
      createSplash();
      setSplashPhase('正在准备运行环境…');
    }

    // 先看有没有已经在跑的后台服务；有就接管，没有才自己拉起。
    // 逻辑收在 ensureBackend 里，自动恢复时复用同一份，避免两处行为分叉。
    if (await attachExistingBackend()) {
      setSplashPhase('已连接到正在运行的知识库服务…');
    } else {
      setSplashPhase('正在启动知识库服务…');
      await ensureBackend();
    }

    setSplashPhase('正在校验服务状态…');
    await waitForHealth(apiBaseUrl);
    setSplashPhase('正在载入界面…');
    // 令牌头只注册一次，之后按当前 apiBaseUrl 动态匹配（见 installTokenHeader）。
    installTokenHeader();

    // 托盘与提醒是常驻能力，跟「有没有主窗口」无关：
    // 后台启动只用它们，正常启动则多一个窗口。
    // 托盘建不起来只降级（关窗即退出），不能让整个启动失败。
    try {
      createTray();
    } catch (error) {
      log(`tray unavailable: ${error.message}`);
    }
    todoTasks = createTodoTaskRegistrarIfPossible();
    startReminderWatcher();

    if (!backgroundLaunch) {
      createWindow(apiBaseUrl);
    } else {
      log('background launch: tray only, no main window');
    }

    startWatchdog();
    log(`API ready at ${apiBaseUrl} (${apiOwned ? 'spawned' : 'attached'}) after ${Date.now() - startupBeganAt}ms`);

    // 自动更新：窗口就绪后再启用，避免和首屏抢资源。
    // --background 启动不启用：那是计划任务拉起来只弹通知的实例，
    // 既没有界面展示更新状态，也不该在用户不知情时替他去连更新源。
    if (!backgroundLaunch) {
      updater = createUpdater({
        log,
        getWindow: () => mainWindow,
        beforeInstall: stopApi,
        markQuitting: () => { isQuitting = true; }
      });
      updater.startPeriodicChecks();
    }
  } catch (error) {
    log(`startup failed: ${error.message}`);
    closeSplash();
    // --background 启动只写日志：它由计划任务在后台拉起，弹一个错误框
    // 就是在用户面前凭空出现一个窗口，正是需求禁止的行为。
    if (!backgroundLaunch) dialog.showErrorBox('启动失败', error.message);
    isQuitting = true;
    if (apiOwned) await stopApi();
    app.exit(1);
    return;
  }

  app.on('before-quit', async (event) => {
    if (isQuitting) return;
    event.preventDefault();
    isQuitting = true;

    // 硬退出兜底：退出清理里任何一步抛异常或卡住，都不能让进程留下来。
    // 留下来的代价不是「没关干净」，而是进程继续占着单实例锁——用户下次双击
    // 只会看到一个瞬间退出、什么都不画的进程，只能去任务管理器杀它。
    //
    // 超时不能短于最坏合法路径：等 sidecar 退出 90s（SHUTDOWN_TIMEOUT_MS）+ 停便携库 90s，
    // 再留 20s 余量。设短了会在一次「慢但正确」的关库里把 pg_ctl 拦腰打断，
    // 留下不干净的 PostgreSQL——下次启动反而更慢。
    const hardExit = setTimeout(() => {
      log('quit cleanup timed out; forcing exit');
      app.exit(1);
    }, SHUTDOWN_TIMEOUT_MS * 2 + 20_000);
    hardExit.unref?.();

    try {
      stopWatchdog();
      stopReminderWatcher();
      // 退出前最后对一次计划任务：此后内存调度器不再工作，系统那一路就是唯一保险。
      await syncTodoTask({ force: true });
      updater?.dispose();

      // 默认关窗口不关后台：用户可能把它当常驻服务用。
      // 只有设置页勾了「关闭所有服务」才让后端自己退出（含它启动的便携数据库）。
      if (readPrefs().stopBackendOnExit) {
        await stopApi();
      } else {
        log('leaving backend running (stopBackendOnExit=false)');
      }
    } catch (error) {
      log(`quit cleanup failed: ${error.stack || error.message}`);
    } finally {
      if (tray) {
        tray.destroy();
        tray = null;
      }
      clearTimeout(hardExit);
      app.exit(0);
    }
  });

  app.on('window-all-closed', () => {
    // 关窗不退出：托盘还要常驻发提醒。
    // 托盘没建起来或用户显式关掉「最小化到托盘」时回退到默认语义（关窗即退出），
    // 否则会留下一个用户既看不见、也没法关掉的进程。
    if (!tray || !readPrefs().closeToTray) {
      app.quit();
      return;
    }
    log('all windows closed; staying resident in the tray');
  });
}

bootstrap().catch((error) => {
  log(`fatal: ${error.stack || error.message}`);
  // 后台启动不弹框（同上面的理由）：计划任务拉起时用户可能正在做别的事。
  if (!isBackgroundLaunch(process.argv)) dialog.showErrorBox('启动失败', error.message);
  app.exit(1);
});
