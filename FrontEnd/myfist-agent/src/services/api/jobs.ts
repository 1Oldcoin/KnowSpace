import { apiBaseUrl, request } from './http'

// ---- 任务中心（长任务队列） ----
//
// 契约见 docs/JOBS.md：任务状态只存在库里，前端只是「观察与控制」，
// 真正的执行永远在后台槽位。因此这里没有"启动任务"之类的概念，
// 只有列表 / 详情 / 取消 / 重跑 / 实时流。

export type JobStatus = 'Queued' | 'Running' | 'Succeeded' | 'Failed' | 'Cancelled'

export interface JobRecord {
  id: string
  type: string
  status: JobStatus
  priority: number
  attempts: number
  maxAttempts: number
  payload?: string | null
  result?: string | null
  progress: number
  progressMessage?: string | null
  lastError?: string | null
  workerId?: string | null
  idempotencyKey?: string | null
  knowledgeBaseId?: string | null
  subjectId?: string | null
  cancelRequested: boolean
  createdAt: string
  updatedAt: string
  nextRunAt: string
  startedAt?: string | null
  completedAt?: string | null
  leaseUntil?: string | null
}

export interface JobCounts {
  queued: number
  running: number
  succeeded: number
  failed: number
  cancelled: number
  oldestQueuedAt?: string | null
  pending: number
}

/** SSE 推送的一条任务变化（`kind` 目前有 job/progress/completed/failed）。 */
export interface JobStreamEvent {
  kind: string
  jobId: string
  type: string
  status: JobStatus
  progress: number
  message?: string | null
  error?: string | null
  occurredAt: string
}

export interface JobQueryOptions {
  status?: string
  type?: string
  subjectId?: string
  limit?: number
}

export async function listJobs(options: JobQueryOptions = {}): Promise<JobRecord[]> {
  const params = new URLSearchParams()
  if (options.status) params.set('status', options.status)
  if (options.type) params.set('type', options.type)
  if (options.subjectId) params.set('subjectId', options.subjectId)
  params.set('limit', String(options.limit ?? 50))

  const body = await request<{ jobs: JobRecord[] }>(`/api/jobs?${params.toString()}`)
  return body.jobs
}

export async function getJobCounts(): Promise<JobCounts> {
  return await request<JobCounts>('/api/jobs/counts')
}

/** 已注册的任务类型。界面用它填下拉框，不要硬编码类型名。 */
export async function listJobTypes(): Promise<string[]> {
  const body = await request<{ types: string[] }>('/api/jobs/types')
  return body.types
}

/**
 * 按类型的并发配额与当前占用。
 *
 * `limit === null` 表示该类任务没有单独限流（只受 `maxConcurrentJobs` 约束）。
 * 计数是「本进程」的，多进程部署时每个进程各自限流。
 */
export interface JobTypeQuota {
  type: string
  limit: number | null
  running: number
}

export interface JobQuotaSnapshot {
  maxConcurrentJobs: number
  quotas: JobTypeQuota[]
}

export async function getJobQuotas(): Promise<JobQuotaSnapshot> {
  return await request<JobQuotaSnapshot>('/api/jobs/quotas')
}

export async function getJob(jobId: string): Promise<JobRecord> {
  return await request<JobRecord>(`/api/jobs/${encodeURIComponent(jobId)}`)
}

export async function cancelJob(jobId: string): Promise<JobRecord> {
  return await request<JobRecord>(`/api/jobs/${encodeURIComponent(jobId)}/cancel`, { method: 'POST' })
}

export async function retryJob(jobId: string): Promise<JobRecord> {
  return await request<JobRecord>(`/api/jobs/${encodeURIComponent(jobId)}/retry`, { method: 'POST' })
}

export type JobStreamState = 'connecting' | 'live' | 'offline'

export interface JobStreamHandlers {
  /** 首帧快照（每次重连都会再给一份）。 */
  onSnapshot?: (snapshot: { counts: JobCounts; jobs: JobRecord[] }) => void
  onJobEvent?: (event: JobStreamEvent) => void
  onStateChange?: (state: JobStreamState) => void
}

/**
 * 订阅任务变化（SSE）。
 *
 * 返回取消函数：组件卸载时必须调用，否则 EventSource 会一直重连。
 * `EventSource` 自带重连，这里不需要写退避；`onStateChange('offline')`
 * 只是让界面把"实时"角标改成"重连中/轮询"。
 */
export function openJobStream(handlers: JobStreamHandlers): () => void {
  let source: EventSource
  try {
    source = new EventSource(`${apiBaseUrl}/api/jobs/stream`)
  } catch {
    handlers.onStateChange?.('offline')
    return () => {}
  }

  handlers.onStateChange?.('connecting')

  source.addEventListener('open', () => handlers.onStateChange?.('live'))

  source.addEventListener('snapshot', (event) => {
    try {
      const payload = JSON.parse((event as MessageEvent<string>).data) as { counts: JobCounts; jobs: JobRecord[] }
      handlers.onStateChange?.('live')
      handlers.onSnapshot?.(payload)
    } catch {
      // 半帧/坏帧直接忽略，下一帧会自愈。
    }
  })

  // 命名事件必须逐个订阅：onmessage 只收「没有 event: 名」的帧。
  for (const name of ['job', 'progress', 'completed', 'failed']) {
    source.addEventListener(name, (event) => {
      try {
        handlers.onJobEvent?.(JSON.parse((event as MessageEvent<string>).data) as JobStreamEvent)
      } catch {
        // 同上。
      }
    })
  }

  source.addEventListener('error', () => {
    // readyState=2（CLOSED）表示浏览器放弃了重连；1（CONNECTING）表示仍在自动重连。
    handlers.onStateChange?.(source.readyState === 2 ? 'offline' : 'connecting')
  })

  return () => source.close()
}
