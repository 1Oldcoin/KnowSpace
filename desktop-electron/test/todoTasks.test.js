'use strict';

/**
 * todoTasks.js 的行为测试（不需要 Electron、不需要 Windows、不真的动任务计划）。
 *
 * 运行：node test/todoTasks.test.js
 *
 * 为什么要有它：这套逻辑唯一容易错、又最难在真机上复现的地方是**时间格式**——
 * XML 的 StartBoundary 必须是「本地时间、无时区」。写错成 UTC 会让东八区的提醒晚 8 小时，
 * 而且症状是「提醒不响」，很难联想到是注册任务时差了一个时区。
 * 其次是「该删的时候删、该跳过的时候跳过」，否则会留下空跑任务或立刻误触发。
 */

const assert = require('node:assert');

const { createTodoTaskRegistrar } = require('../todoTasks.js');

const tests = [];
const test = (name, fn) => tests.push({ name, fn });

/**
 * 构造一套替身。
 *
 * @param {object} [options]
 * @param {number} [options.exitCode] schtasks 的退出码
 * @param {Date} [options.now] 固定时钟
 */
function makeRegistrar({ exitCode = 0, now = new Date('2026-11-22T02:00:00Z') } = {}) {
  const calls = { exec: [], files: [] };

  const registrar = createTodoTaskRegistrar({
    log: () => { },
    taskName: 'Zhijian-TodoNext',
    command: 'C:\\Program Files\\Zhijian\\Zhijian.exe',
    arguments: '--background',
    workingDirectory: 'C:\\Temp\\maf-test',
    now: () => now,
    execFile: async (file, args) => {
      calls.exec.push({ file, args });
      return { code: exitCode, stdout: '', stderr: exitCode === 0 ? '' : 'Access is denied.' };
    },
    writeFile: (file, data, encoding) => {
      calls.files.push({ file, data, encoding });
    }
  });

  return { registrar, calls };
}

test('XML declares InteractiveToken + LeastPrivilege so no UAC prompt appears', () => {
  const { registrar } = makeRegistrar();
  const xml = registrar.buildXml('2026-11-23T08:10:00');

  assert.match(xml, /<LogonType>InteractiveToken<\/LogonType>/);
  assert.match(xml, /<RunLevel>LeastPrivilege<\/RunLevel>/);
  assert.match(xml, /<StartBoundary>2026-11-23T08:10:00<\/StartBoundary>/);
  assert.match(xml, /<Arguments>--background<\/Arguments>/);
});

test('XML never wakes the machine and survives sleep/battery', () => {
  const { registrar } = makeRegistrar();
  const xml = registrar.buildXml('2026-11-23T08:10:00');

  // 半夜唤醒用户会被投诉：这项必须是 false。
  assert.match(xml, /<WakeToRun>false<\/WakeToRun>/);
  // 睡眠/关机错过后补跑；电池上也照跑，否则拔电源的笔记本会静默丢提醒。
  assert.match(xml, /<StartWhenAvailable>true<\/StartWhenAvailable>/);
  assert.match(xml, /<DisallowStartIfOnBatteries>false<\/DisallowStartIfOnBatteries>/);
  // 用户已开着应用时不要重复拉起。
  assert.match(xml, /<MultipleInstancesPolicy>IgnoreNew<\/MultipleInstancesPolicy>/);
});

test('StartBoundary is local time without offset (no Z, no +08:00)', () => {
  const { registrar } = makeRegistrar();
  // 用本地时刻构造，断言输出里既没有 Z 也没有偏移量：
  // 带时区会被系统当成 UTC 解释，东八区会晚 8 小时才响。
  const boundary = registrar.formatStartBoundary(new Date(2026, 10, 23, 8, 10, 0));

  assert.strictEqual(boundary, '2026-11-23T08:10:00');
  assert.doesNotMatch(boundary, /Z|[+-]\d{2}:\d{2}/);
});

test('a future nextAt writes UTF-16 XML and calls schtasks /Create /F', async () => {
  const { registrar, calls } = makeRegistrar();
  // 2026-11-22T02:00:00Z 起算，未来一小时。
  const target = new Date(Date.now() + 0).getTime();
  const future = new Date(2026, 10, 23, 8, 10, 0).toISOString();

  const result = await registrar.sync({ nextAt: future, count: 3 });

  assert.deepStrictEqual(result, { action: 'created', ok: true });
  assert.strictEqual(calls.files.length, 1, '应写一个 XML 文件');
  // schtasks 要求 UTF-16 LE 且带 BOM，否则中文描述会乱码甚至解析失败。
  assert.strictEqual(calls.files[0].encoding, 'utf16le');
  assert.ok(calls.files[0].data.startsWith('\ufeff'), '缺少 BOM');
  assert.deepStrictEqual(calls.exec, [{
    file: 'schtasks.exe',
    args: ['/Create', '/TN', 'Zhijian-TodoNext', '/XML', 'C:\\Temp\\maf-test\\todo-task.xml', '/F']
  }]);
  assert.ok(target >= 0);
});

test('count 0 removes the task instead of arming an empty one', async () => {
  const { registrar, calls } = makeRegistrar();

  const result = await registrar.sync({ nextAt: null, count: 0 });

  assert.deepStrictEqual(result, { action: 'deleted', ok: true });
  assert.strictEqual(calls.files.length, 0, '没有待办时不该写 XML');
  assert.deepStrictEqual(calls.exec[0].args, ['/Delete', '/TN', 'Zhijian-TodoNext', '/F']);
});

test('a nextAt in the past is skipped so the task cannot fire immediately', async () => {
  const { registrar, calls } = makeRegistrar({ now: new Date('2026-11-22T12:00:00Z') });

  const result = await registrar.sync({ nextAt: '2026-11-22T11:00:00Z', count: 1 });

  assert.strictEqual(result.ok, false);
  assert.match(result.error, /已过去/);
  assert.deepStrictEqual(calls.exec, [], '过去的时间点绝不注册');
});

test('an unparsable nextAt is rejected rather than written to the registry', async () => {
  const { registrar, calls } = makeRegistrar();

  const result = await registrar.sync({ nextAt: 'not-a-date', count: 1 });

  assert.strictEqual(result.ok, false);
  assert.deepStrictEqual(calls.exec, []);
});

test('a denied schtasks degrades to a failed result instead of throwing', async () => {
  const { registrar } = makeRegistrar({ exitCode: 1 });

  const result = await registrar.sync({ nextAt: '2026-11-23T08:10:00+08:00', count: 1 });

  assert.strictEqual(result.ok, false);
  assert.strictEqual(result.action, 'failed');
  assert.match(result.error, /denied/);
});

test('removing a task that does not exist is not treated as success', async () => {
  const { registrar } = makeRegistrar({ exitCode: 1 });

  const result = await registrar.remove();

  assert.deepStrictEqual(result.action, 'failed');
});

(async () => {
  let failed = 0;
  for (const { name, fn } of tests) {
    try {
      await fn();
      console.log(`  PASS  ${name}`);
    } catch (error) {
      failed += 1;
      console.error(`  FAIL  ${name}\n        ${error.message}`);
    }
  }

  console.log(`\n${tests.length - failed}/${tests.length} passed`);
  process.exit(failed === 0 ? 0 : 1);
})();
