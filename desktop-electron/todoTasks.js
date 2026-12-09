'use strict';

/**
 * Windows 计划任务注册器：把「下一条待办提醒」交给系统，保证应用没在跑时也能到点拉起。
 *
 * <h2>为什么只有一条任务、且用固定名</h2>
 * 名称固定为 `Zhijian-TodoNext`：发现即覆盖（`/F`），天然自愈，不产生孤儿任务。
 * 库里几条待办都只对应这 1 条任务（无待办时删掉）。若每条待办一个任务，
 * 任务计划库里会堆满噪音，增删改还要各 spawn 一次 `schtasks`。
 *
 * <h2>为什么用 XML 而不是 /ST + /SD 参数</h2>
 * `/ST` 配 `/SD` 的日期格式**随系统区域变化**：中文、英文、日文系统的解析各不相同，
 * 写死格式在部分机器上直接解析失败。XML 里 `StartBoundary` 用 ISO 8601 无时区时间，
 * 由系统按本地时区解释——正好匹配「墙钟时刻」这个语义。
 *
 * <h2>为什么不弹 UAC</h2>
 * `LogonType=InteractiveToken` + `RunLevel=LeastPrivilege`：以当前用户、最低权限、
 * 仅登录时运行。代价是未登录时不跑，对本产品可接受；换来的是安装与日常使用全程无提权。
 *
 * <p>
 * 工厂式依赖注入（`execFile` / `writeFile` 都可从参数传入）是为了能在没有 Electron、
 * 也没有 Windows 的 Node 环境里断言生成的 XML 与调用参数——与 `updater.js` 同一套做法。
 * </p>
 *
 * @param {object} options
 * @param {(message: string) => void} [options.log] 日志出口
 * @param {string} options.taskName 任务名（由调用方传入固定的 `Zhijian-TodoNext`）
 * @param {string} options.command 要拉起的可执行文件绝对路径
 * @param {string} [options.arguments] 命令行参数，默认 `--background`
 * @param {string} options.workingDirectory 临时 XML 的存放目录
 * @param {(file: string, args: string[]) => Promise<{ code: number, stdout: string, stderr: string }>} options.execFile 执行外部命令
 * @param {(file: string, data: string, encoding: string) => void} options.writeFile 写文件
 * @param {() => Date} [options.now] 时钟（测试用）
 * @returns {{ sync: (summary: { nextAt: string | null, count: number }) => Promise<object>, remove: () => Promise<object>, buildXml: (startBoundary: string) => string, taskName: string }}
 */
function createTodoTaskRegistrar(options) {
  const {
    log = () => { },
    taskName,
    command,
    arguments: taskArguments = '--background',
    workingDirectory,
    execFile,
    writeFile,
    now = () => new Date()
  } = options;

  if (!taskName) throw new Error('taskName is required');
  if (!command) throw new Error('command is required');
  if (typeof execFile !== 'function') throw new Error('execFile is required');
  if (typeof writeFile !== 'function') throw new Error('writeFile is required');

  /** XML 路径固定：同名覆盖，不留一堆临时文件。 */
  const xmlPath = `${workingDirectory.replace(/[\\/]+$/, '')}\\todo-task.xml`;

  /**
   * 把瞬时格式化成 `StartBoundary` 需要的「本地时间、无时区」形式。
   *
   * XML 里不带时区就是本地时间语义；带 `Z` 或偏移量会被当成 UTC 处理，
   * 于是任务会在错误的钟点触发（东八区会晚 8 小时）。
   *
   * @param {Date} date 目标时刻
   * @returns {string} `yyyy-MM-ddTHH:mm:ss`
   */
  function formatStartBoundary(date) {
    const pad = (value) => String(value).padStart(2, '0');
    return [
      date.getFullYear(),
      '-', pad(date.getMonth() + 1),
      '-', pad(date.getDate()),
      'T', pad(date.getHours()),
      ':', pad(date.getMinutes()),
      ':', pad(date.getSeconds())
    ].join('');
  }

  /**
   * 生成任务 XML。
   *
   * @param {string} startBoundary `yyyy-MM-ddTHH:mm:ss` 的本地时间
   * @returns {string} 任务定义 XML
   */
  function buildXml(startBoundary) {
    const escape = (value) => String(value)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');

    return [
      '<?xml version="1.0" encoding="UTF-16"?>',
      '<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">',
      '  <RegistrationInfo>',
      '    <Description>知间：下一条待办提醒</Description>',
      '  </RegistrationInfo>',
      '  <Triggers>',
      '    <TimeTrigger>',
      `      <StartBoundary>${escape(startBoundary)}</StartBoundary>`,
      '      <Enabled>true</Enabled>',
      '    </TimeTrigger>',
      '  </Triggers>',
      '  <Settings>',
      // 关机/睡眠错过时，下次开机补跑——这正是「笔记本合盖」场景。
      '    <StartWhenAvailable>true</StartWhenAvailable>',
      // 绝不唤醒计算机：半夜叫醒用户会被投诉，且提醒晚几分钟远好于吵醒人。
      '    <WakeToRun>false</WakeToRun>',
      // 电池上也要跑：否则拔掉电源的笔记本会静默丢掉所有提醒。
      '    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>',
      '    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>',
      // 用户其实已经开着应用时，新进程会因单实例锁立刻退出；这里再兜一层不重复拉。
      '    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>',
      '    <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>',
      '  </Settings>',
      '  <Actions Context="Author">',
      '    <Exec>',
      `      <Command>${escape(command)}</Command>`,
      `      <Arguments>${escape(taskArguments)}</Arguments>`,
      '    </Exec>',
      '  </Actions>',
      '  <Principals>',
      '    <Principal id="Author">',
      // 这两行是不弹 UAC 的关键，改成 HighestAvailable 就会每次提权。
      '      <LogonType>InteractiveToken</LogonType>',
      '      <RunLevel>LeastPrivilege</RunLevel>',
      '    </Principal>',
      '  </Principals>',
      '</Task>',
      ''
    ].join('\r\n');
  }

  /**
   * 注册或删除任务。
   *
   * @param {{ nextAt: string | null, count: number }} summary 服务端的 `/api/todos/next-wake` 结果
   * @returns {Promise<{ action: 'created' | 'deleted' | 'failed', ok: boolean, error?: string }>}
   */
  async function sync(summary) {
    const nextAt = summary && typeof summary.nextAt === 'string' ? summary.nextAt : null;
    const count = summary && Number.isFinite(summary.count) ? summary.count : 0;

    // 没有待提醒 → 任务应当消失，否则会出现「任务还在、但库里没东西可提醒」的空跑。
    if (!nextAt || count === 0) return await remove();

    const target = new Date(nextAt);
    if (Number.isNaN(target.getTime())) {
      log(`todo task skipped: unparsable nextAt "${nextAt}"`);
      return { action: 'failed', ok: false, error: 'nextAt 无法解析' };
    }

    // 已经过去的时间点不注册：任务管理器会立刻触发一次，造成一次多余拉起。
    // 交给调度器的 catch-up 去补发，随后那次调用会算出未来的时间点。
    if (target.getTime() <= now().getTime()) {
      log(`todo task skipped: nextAt ${nextAt} is not in the future`);
      return { action: 'failed', ok: false, error: 'nextAt 已过去' };
    }

    try {
      // schtasks 要求 XML 为 UTF-16 LE 带 BOM，否则中文 Description 会乱码甚至解析失败。
      writeFile(xmlPath, '\ufeff' + buildXml(formatStartBoundary(target)), 'utf16le');
    } catch (error) {
      log(`todo task xml write failed: ${error.message}`);
      return { action: 'failed', ok: false, error: error.message };
    }

    const result = await run(['/Create', '/TN', taskName, '/XML', xmlPath, '/F']);
    if (result.code === 0) {
      log(`todo task armed for ${formatStartBoundary(target)} (${count} pending)`);
      return { action: 'created', ok: true };
    }

    // 企业/学校策略可能禁建任务：降级为「仅在应用运行时提醒」，不阻断任何其它功能。
    log(`todo task create failed (code=${result.code}): ${result.stderr || result.stdout}`);
    return { action: 'failed', ok: false, error: result.stderr || result.stdout };
  }

  /**
   * 删除任务。任务不存在时 `schtasks` 返回非 0，这不算失败（幂等）。
   *
   * @returns {Promise<{ action: 'deleted' | 'failed', ok: boolean, error?: string }>}
   */
  async function remove() {
    const result = await run(['/Delete', '/TN', taskName, '/F']);
    if (result.code === 0) {
      log('todo task removed');
      return { action: 'deleted', ok: true };
    }

    // 找不到任务 / 策略禁止：都不该刷错误日志，用户可能根本没有待办。
    log(`todo task delete exit code=${result.code}`);
    return { action: 'failed', ok: false, error: result.stderr || result.stdout };
  }

  /**
   * 执行 schtasks。任何异常都折叠成非 0 退出码，调用方只需判断 code。
   *
   * @param {string[]} args schtasks 参数
   * @returns {Promise<{ code: number, stdout: string, stderr: string }>}
   */
  async function run(args) {
    try {
      return await execFile('schtasks.exe', args);
    } catch (error) {
      return { code: -1, stdout: '', stderr: error.message };
    }
  }

  return { sync, remove, buildXml, formatStartBoundary, taskName };
}

module.exports = { createTodoTaskRegistrar };
