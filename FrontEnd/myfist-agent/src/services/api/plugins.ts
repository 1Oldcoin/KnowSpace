import { getErrorMessage, request, requestVoid } from './http'
import type { ApiRequestOptions } from './http'
import type { JobRecord } from './jobs'

// ---- 插件（安装 / 授权 / 配置 / 同步 / 版本） ----
//
// 契约见 docs/PLUGIN-LIFECYCLE.md。三条约束直接影响界面设计：
//  1. 声明了 network/file-read/file-write/clipboard/process 的插件**不会自动启动**，
//     状态停在 PermissionRequired，必须由用户在这里授权。
//  2. 升级/回滚/卸载会先排空再换文件，因此这几个按钮可能要等十几秒。
//  3. 同步是长任务，正确的入口是 sync-async（进任务队列），而不是阻塞的 /sync。

export type PluginState =
  | 'Discovered' | 'Starting' | 'Running' | 'Degraded' | 'Failed'
  | 'Stopped' | 'NeedsConfiguration' | 'Disabled' | 'PermissionRequired' | 'Draining'

export const pluginPermissionLabels: Record<string, string> = {
  network: '联网',
  'file-read': '读取本地文件',
  'file-write': '写入本地文件',
  clipboard: '剪贴板',
  process: '启动子进程',
}

export const pluginStateLabels: Record<PluginState, string> = {
  Discovered: '已发现',
  Starting: '启动中',
  Running: '运行中',
  Degraded: '降级',
  Failed: '失败',
  Stopped: '已停止',
  NeedsConfiguration: '待配置',
  Disabled: '已停用',
  PermissionRequired: '待授权',
  Draining: '排空中',
}

export interface PluginStatus {
  id: string
  name: string
  version: string
  publisher: string
  state: PluginState
  directory: string
  capabilities: string[]
  health: string | null
  lastError: string | null
  enabled: boolean
  activeVersion: string | null
  installedVersions: string[]
  grantedPermissions: string[]
  missingPermissions: string[]
  integrity: string | null
  configured: boolean
  inFlightInvocations: number
  draining: boolean
}

export interface PluginCapabilityDeclaration {
  id: string
  kind: string
  name: string
  description?: string | null
  parameters?: string | null
  permissions?: string[]
  sideEffect?: string
}

export interface PluginTrustedKeyView {
  keyId: string
  pluginId: string
  algorithm: string
  fingerprint: string
  note?: string | null
  createdAt?: string
  updatedAt?: string
}

export interface PluginListResult {
  enabled: boolean
  rootPath: string
  plugins: PluginStatus[]
}

export interface PluginDetail {
  status: PluginStatus
  // 方言：plugin（自有协议）或 mcp（标准 MCP，能力来自 tools/list）。
  dialect: string
  capabilities: string[]
  declaredCapabilities: PluginCapabilityDeclaration[]
  // MCP 插件清单里通常不写能力，真正生效的是运行期发现的那批。
  discoveredCapabilities: PluginCapabilityDeclaration[]
  health: string | null
  lastError: string | null
  inFlightInvocations: number
  draining: boolean
  trustedKey: PluginTrustedKeyView | null
  config: string | null
  configSchema: string | null
  configRequired: string[]
  declaredPermissions: string[]
  allowedKnowledgeBaseIds: string[]
  maxDocuments: number
  limits: Record<string, number> | null
  // P1-4：并发 + 排队占用。未启动插件时为 null。
  concurrency: PluginConcurrency | null
  // D-1：沙箱实况。applied=false 表示插件没跑进沙箱（被拒或平台不支持）。
  isolation: PluginIsolation | null
}

/** 一个插件的沙箱实况（Windows AppContainer）。 */
export interface PluginIsolation {
  mode: string
  applied: boolean
  kind: string
  network: boolean
  capabilitySids: string[]
  writablePaths: string[]
  readablePaths: string[]
  detail: string | null
  short: string
}

/** 一个能力的并发占用（只有配了能力级上限才会出现在列表里）。 */
export interface PluginCapabilityConcurrency {
  capabilityId: string
  concurrencyLimit: number
  running: number
  queued: number
}

/** 一个插件的并发占用：运行数 / 上限、排队数与排队上限。 */
export interface PluginConcurrency {
  pluginId: string
  concurrencyLimit: number
  running: number
  queued: number
  queueLimit: number
  capabilities: PluginCapabilityConcurrency[]
}

export interface PluginAuditEntry {
  id: number
  occurredAt: string
  pluginId: string
  action: string
  capabilityId?: string | null
  actor: string
  outcome: string
  durationMs: number
  detail?: string | null
}

export interface PluginSyncStateView {
  scopeKey: string
  pluginId: string
  capabilityId: string
  knowledgeBaseId: string
  cursor?: string | null
  nextSyncAfterSeconds?: number | null
  lastSyncedAt?: string | null
  lastStatus?: string | null
  lastError?: string | null
  updatedAt: string
}

export async function listPlugins(): Promise<PluginListResult> {
  return await request<PluginListResult>('/api/plugins')
}

export async function getPlugin(pluginId: string): Promise<PluginDetail> {
  return await request<PluginDetail>(`/api/plugins/${encodeURIComponent(pluginId)}`)
}

/** 所有已登记插件的并发/排队占用（含未启动的，便于排查“谁占满了”）。 */
export async function getPluginConcurrency(): Promise<PluginConcurrency[]> {
  const body = await request<{ plugins: PluginConcurrency[] }>('/api/plugins/concurrency')
  return body.plugins
}

/**
 * 重新扫描插件目录：新拷进来的文件夹会被发现并启动，已删除的会被清理。
 * 插件数量没有上限，这个接口就是「把文件夹拷进去 → 它就能用」的那一步。
 */
export async function rescanPlugins(): Promise<{ discovered: string[]; started: string[]; failed: string[]; removed: string[]; plugins: PluginStatus[] }> {
  return await request<{ discovered: string[]; started: string[]; failed: string[]; removed: string[]; plugins: PluginStatus[] }>(
    '/api/plugins/rescan',
    { method: 'POST' },
  )
}

/** 安装/升级插件包（ZIP）。后端按 manifest 版本号判断是首装还是升级。 */
export async function installPlugin(file: File): Promise<{ pluginId: string; version: string; state?: string; warnings?: string[] }> {
  const form = new FormData()
  form.append('file', file)

  // 安装失败会返回 errors 数组：getErrorMessage 会把它们用“；”拼接后逐条展示。
  return await request<{ pluginId: string; version: string; state?: string; warnings?: string[] }>(
    '/api/plugins/install',
    { method: 'POST', body: form, timeoutMs: 0 },
  )
}

async function pluginOperation(pluginId: string, path: string, init?: ApiRequestOptions): Promise<void> {
  await requestVoid(`/api/plugins/${encodeURIComponent(pluginId)}${path}`, init)
}

export function setPluginEnabled(pluginId: string, enabled: boolean): Promise<void> {
  return pluginOperation(pluginId, '/enabled', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ enabled }),
  })
}

/** 保存配置。传 null 表示清空（后端要求显式 config 字段，这里已经包好）。 */
export function savePluginConfig(pluginId: string, config: unknown): Promise<void> {
  return pluginOperation(pluginId, '/config', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ config }),
  })
}

export function savePluginPermissions(pluginId: string, permissions: string[]): Promise<void> {
  return pluginOperation(pluginId, '/permissions', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ permissions }),
  })
}

/** 作用域：空数组表示不限制知识库；maxDocuments=0 表示跟随全局默认。 */
export function savePluginScope(pluginId: string, allowedKnowledgeBaseIds: string[], maxDocuments: number): Promise<void> {
  return pluginOperation(pluginId, '/scope', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ allowedKnowledgeBaseIds, maxDocuments }),
  })
}

export function restartPlugin(pluginId: string): Promise<void> {
  return pluginOperation(pluginId, '/restart', { method: 'POST' })
}

export function checkPluginHealth(pluginId: string): Promise<{ status?: string; message?: string }> {
  return request<{ status?: string; message?: string }>(
    `/api/plugins/${encodeURIComponent(pluginId)}/health`,
    { method: 'POST' },
  )
}

/** 主动排空：不再接受新调用，等在途调用结束（最多 DrainTimeoutSeconds）。 */
export async function drainPlugin(pluginId: string): Promise<{ drained: boolean; inFlight: number }> {
  // 排空要等在途调用结束，可能超过默认超时。
  return await request<{ drained: boolean; inFlight: number }>(
    `/api/plugins/${encodeURIComponent(pluginId)}/drain`,
    { method: 'POST', timeoutMs: 0 },
  )
}

export function rollbackPlugin(pluginId: string): Promise<void> {
  return pluginOperation(pluginId, '/rollback', { method: 'POST' })
}

export async function uninstallPlugin(pluginId: string): Promise<void> {
  await requestVoid(`/api/plugins/${encodeURIComponent(pluginId)}/delete`, { method: 'POST' })
}

/** 把一次同步排进任务队列，返回可跟踪的任务（在任务中心看进度、可取消）。 */
export async function syncPluginAsync(pluginId: string, capabilityId: string, knowledgeBaseId: string): Promise<JobRecord> {
  return await request<JobRecord>(`/api/plugins/${encodeURIComponent(pluginId)}/sync-async`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ capabilityId, knowledgeBaseId }),
  })
}

export async function listPluginSyncStates(pluginId: string): Promise<PluginSyncStateView[]> {
  const body = await request<{ states: PluginSyncStateView[] }>(
    `/api/plugins/${encodeURIComponent(pluginId)}/sync-state`,
  )
  return body.states
}

export async function listPluginAudit(pluginId: string | null, limit = 50): Promise<PluginAuditEntry[]> {
  const params = new URLSearchParams({ limit: String(limit) })
  const path = pluginId ? `/api/plugins/${encodeURIComponent(pluginId)}/audit` : '/api/plugins/audit'
  const body = await request<{ entries: PluginAuditEntry[] }>(`${path}?${params.toString()}`)
  return body.entries
}

export async function listTrustedKeys(): Promise<PluginTrustedKeyView[]> {
  const body = await request<{ keys: PluginTrustedKeyView[] }>('/api/plugins/trusted-keys')
  return body.keys
}

export async function saveTrustedKey(keyId: string, pluginId: string, publicKeyPem: string, algorithm: string, note?: string): Promise<PluginTrustedKeyView> {
  return await request<PluginTrustedKeyView>(`/api/plugins/trusted-keys/${encodeURIComponent(keyId)}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ pluginId, publicKeyPem, algorithm, note: note ?? null }),
  })
}

export async function deleteTrustedKey(keyId: string): Promise<void> {
  await requestVoid(`/api/plugins/trusted-keys/${encodeURIComponent(keyId)}/delete`, { method: 'POST' })
}
