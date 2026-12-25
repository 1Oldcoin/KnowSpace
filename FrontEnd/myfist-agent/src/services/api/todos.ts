import { getErrorMessage, request, requestVoid, sendRequest } from './http'

// 待办与到点提醒。全局作用域，与知识库无关。
//
// 时刻/日期一律用字符串（HH:mm / yyyy-MM-dd）：与后端、存储三处格式一致，
// 不引入 Date 对象——那会把「本地墙钟」和「UTC 瞬时」混在一起。

export type TodoRepeatMode = 'none' | 'daily' | 'weekly'
export type TodoSource = 'Manual' | 'Ai'

export interface TodoItem {
  id: string
  title: string
  notes?: string | null
  /** 事项本身的时刻，HH:mm（如 08:20 上课）。 */
  eventTime: string
  /** 结束时刻，HH:mm；仅展示。 */
  endTime?: string | null
  /** 提前量（分钟）。 */
  leadMinutes: number
  /** 由提前量推出的提醒时刻，HH:mm；后端算好的，界面直接显示。 */
  remindTime: string
  /** 一次性待办的日期，yyyy-MM-dd；循环待办为 null。 */
  startDate?: string | null
  repeatMode: TodoRepeatMode
  /** ISO 星期：周一=1 … 周日=7。 */
  weekdays: number[]
  nextRemindAt?: string | null
  lastFiredAt?: string | null
  /** 循环待办今天是否已完成。 */
  completedToday: boolean
  enabled: boolean
  muted: boolean
  priority: number
  source: TodoSource
  createdAt: string
  updatedAt: string
}

export interface TodoPayload {
  title: string
  notes?: string | null
  eventTime: string
  endTime?: string | null
  leadMinutes?: number
  startDate?: string | null
  repeatMode?: TodoRepeatMode
  weekdays?: number[]
  muted?: boolean
  priority?: number
}

export async function listTodos(includeDisabled = false): Promise<TodoItem[]> {
  return await request<TodoItem[]>(`/api/todos?includeDisabled=${includeDisabled ? 'true' : 'false'}`)
}

export async function createTodo(payload: TodoPayload): Promise<TodoItem> {
  return await request<TodoItem>('/api/todos', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })
}

export async function updateTodo(id: string, payload: TodoPayload): Promise<TodoItem> {
  return await request<TodoItem>(`/api/todos/${id}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })
}

export async function deleteTodo(id: string): Promise<void> {
  await requestVoid(`/api/todos/${id}/delete`, { method: 'POST' })
}

/** 切换提醒开关。单独一个接口而不是走 updateTodo，避免整条待办被旧值覆盖。 */
export async function setTodoEnabled(id: string, enabled: boolean): Promise<TodoItem> {
  return await request<TodoItem>(`/api/todos/${id}/enabled`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ enabled }),
  })
}

/** 标记完成。循环待办只算今天这一次，明天照常提醒。 */
export async function completeTodo(id: string): Promise<TodoItem> {
  return await request<TodoItem>(`/api/todos/${id}/complete`, { method: 'POST' })
}

export async function snoozeTodo(id: string, minutes: number): Promise<TodoItem> {
  return await request<TodoItem>(`/api/todos/${id}/snooze`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ minutes }),
  })
}

// ── AI 自然语言创建 ───────────────────────────────────────────────────────────
//
// 两步：先 /parse 拿草稿（不写库），用户确认/修改后再 /batch 落库。
// 拆开是因为模型会漏行、算错时间、把一门课拆成两行——直接落库用户只能一条条删。

export type TodoDraftStatus = 'ok' | 'duplicate' | 'invalid'

export interface TodoDraft {
  index: number
  title: string
  notes?: string | null
  eventTime: string
  endTime?: string | null
  leadMinutes: number
  startDate?: string | null
  repeatMode: TodoRepeatMode
  weekdays: number[]
  muted: boolean
  priority: number
  /** ok=可直接建；duplicate=与已有重复（默认不勾）；invalid=必须改才能建。 */
  status: TodoDraftStatus
  warnings: string[]
  errors: string[]
  duplicateOfId?: string | null
}

export interface TodoParseResult {
  drafts: TodoDraft[]
  /** 后端拼好的结论，如「识别出 6 条，其中 1 条重复」。 */
  notice: string
  creatableCount: number
}

export interface TodoBatchSkip {
  index: number
  title: string
  reason: string
}

export interface TodoBatchResult {
  /** false 表示命中了幂等键，返回的是上一次那一批。 */
  created: boolean
  todos: TodoItem[]
  skipped: TodoBatchSkip[]
}

export async function parseTodos(text: string): Promise<TodoParseResult> {
  return await request<TodoParseResult>('/api/todos/parse', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ text }),
  })
}

/**
 * 按学习画像生成学习计划草稿。
 *
 * 与 {@link parseTodos} 返回同样的草稿形状，因此可以复用同一个确认/编辑/批量创建链路。
 * 画像为空时后端会返回 409（它宁可不排，也不凭空编一份计划）。
 *
 * <param name="knowledgeBaseId">用哪个知识库的画像（画像按库统计）。</param>
 * <param name="hint">时间安排要求，可为空。</param>
 * <param name="windowDays">画像窗口天数，不传用后端默认值。</param>
 */
export async function planTodos(
  knowledgeBaseId: string,
  hint?: string,
  windowDays?: number,
): Promise<TodoParseResult> {
  return await request<TodoParseResult>('/api/todos/plan', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ knowledgeBaseId, hint: hint ?? null, windowDays: windowDays ?? null }),
  })
}

/**
 * 批量创建。
 *
 * <param name="clientBatchId">打开对话框时生成一次，重试/连点都复用它，后端据此去重。</param>
 */
export async function createTodosBatch(
  items: TodoPayload[],
  clientBatchId: string,
): Promise<TodoBatchResult> {
  return await request<TodoBatchResult>('/api/todos/batch', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ clientBatchId, items }),
  })
}

// ── 导出 ────────────────────────────────────────────────────────────────────

/**
 * 导出待办。接口直接回文件，前端只负责把 Blob 落成下载。
 * 文件名从 `Content-Disposition` 里取——后端生成的名字带导出时间，比前端拼的准。
 *
 * @param format `md` 给人看，`csv` 给表格软件看。
 * @param includeDisabled 是否包含已暂停提醒的待办。
 */
export async function exportTodos(
  format: 'md' | 'csv',
  includeDisabled = false,
): Promise<{ blob: Blob; fileName: string }> {
  const response = await sendRequest('/api/todos/export', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ format, includeDisabled }),
    timeoutMs: 0,
  })
  if (!response.ok) throw new Error(await getErrorMessage(response))

  const disposition = response.headers.get('Content-Disposition') ?? ''
  const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)
  const rawName = match?.[1]?.trim()
  // 浏览器对非 ASCII 文件名会做百分号编码，解一次；失败就用兜底名而不是抛错。
  let fileName = `待办.${format}`
  if (rawName) {
    try {
      fileName = decodeURIComponent(rawName)
    } catch {
      fileName = rawName
    }
  }

  return { blob: await response.blob(), fileName }
}
