import { apiBaseUrl, getErrorMessage, request, requestBlob, requestVoid, sendRequest } from './http'

// 知识库是产品的主体：资料、专题、笔记、包导入导出、检索与问答都在这里。
// 问答与知识库共用一套引用/元数据类型（Citation / ChatReply），因此同属一个模块。

export interface UploadResult {
  id: string
  fileName: string
  extension: string
  sizeBytes: number
  status: string
  error?: string
}

export interface KnowledgeBase {
  id: string
  name: string
  createdAt: string
  /** 默认知识库不可删除：未指定知识库的上传与检索都以它为兜底。 */
  isDefault?: boolean
}

export interface KnowledgeChatSession {
  id: string
  knowledgeBaseId: string
  title: string
  createdAt: string
  updatedAt: string
}

export interface KnowledgeChatMessage {
  id: number | string
  role: 'user' | 'assistant'
  content: string
  createdAt: string
  citations?: Citation[] | null
  answerMeta?: KnowledgeChatAnswerMeta | null
}

export interface DocumentResult {
  id: string
  fileName: string
  extension: string
  contentType: string
  sizeBytes: number
  status: string
  error?: string
  createdAt: string
  chunkCount: number
  summary?: string
  progress: number
  processingStage?: string
  topicId?: string | null
}

export interface Topic {
  id: string
  knowledgeBaseId: string
  name: string
  color: string
  createdAt: string
  documentCount: number
}

export interface SemanticSearchResult {
  documentId: string
  fileName: string
  content: string
  similarity: number
}

export interface NoteSourceRecord {
  documentId: string
  fileName: string
  chunkIndex: number
  similarity: number
  snippet?: string | null
}

export interface NoteRecord {
  id: string
  knowledgeBaseId: string
  title: string
  excerpt: string
  content: string
  category: string
  color: string
  tags: string[]
  isPinned: boolean
  sourceDocumentId?: string | null
  createdAt: string
  updatedAt: string
  topicId?: string | null
  sources?: NoteSourceRecord[] | null
  sourceSessionId?: string | null
}

export interface NoteInput {
  title: string
  content: string
  category?: string
  color?: string
  tags?: string[]
  sourceDocumentId?: string | null
  topicId?: string | null
  sources?: NoteSourceRecord[] | null
  sourceSessionId?: string | null
}

export interface DocumentContentPage {
  documentId: string
  fileName: string
  extension: string
  content: string
  totalLength: number
  offset: number
  hasMore: boolean
  chunkCount: number
}

interface UploadSessionResult {
  id: string
  fileName: string
  sizeBytes: number
  uploadedBytes: number
  chunkSizeBytes: number
  status: string
  documentId?: string | null
}

interface UploadChunkResult {
  uploadedBytes: number
}

export async function listKnowledgeBases(): Promise<KnowledgeBase[]> {
  return await request<KnowledgeBase[]>('/api/knowledge-bases')
}

/** 活跃度统计的三类计数。 */
export interface ActivityCounts {
  documents: number
  notes: number
  questions: number
}

/**
 * 趋势：`up` / `down` / `flat`，以及 `new`（上一个等长窗口完全没有活动）。
 * 后端在样本太小时会主动给 `flat`，不要在前端再自行推断。
 */
export type ActivityTrend = 'up' | 'down' | 'flat' | 'new'

/** 单个专题在窗口内的活跃度。 */
export interface TopicActivity {
  topicId: string
  name: string
  /** 占全部活动（含未归类）的比例，0~1。 */
  score: number
  counts: ActivityCounts
  previousCounts: ActivityCounts
  trend: ActivityTrend
  lastActiveAt: string
}

/** 按本地日期聚合的一天。 */
export interface ActivityDay {
  date: string
  counts: ActivityCounts
}

/** 知识库活跃度报告：回答「最近在存什么、在问什么」。 */
export interface KnowledgeActivity {
  knowledgeBaseId: string
  windowDays: number
  generatedAt: string
  totals: ActivityCounts
  previousTotals: ActivityCounts
  topics: TopicActivity[]
  /** 没有归入任何专题的活动；不等于 0 时说明专题没维护好。 */
  untopiced: ActivityCounts
  series: ActivityDay[]
  /** 打卡分钟数（全库口径，无法按专题拆分）。 */
  checkinMinutes: number
  activeDays: number
  /** 后端给出的口径说明，直接展示给用户，不要自己另编解释。 */
  hints: string[]
}

/**
 * 读取知识库活跃度。
 *
 * @param knowledgeBaseId 知识库 ID
 * @param days 统计窗口（含今天），1~365，默认 30
 */
export async function getKnowledgeActivity(knowledgeBaseId: string, days = 30): Promise<KnowledgeActivity> {
  return await request<KnowledgeActivity>(`/api/knowledge-bases/${knowledgeBaseId}/activity?days=${days}`)
}

/** 图谱节点类型。 */
export type GraphNodeKind = 'document' | 'note' | 'topic' | 'entity'

/**
 * 图谱边类型。
 *
 * `topic` 与 `citation` 是用户明确表达的关系；`similar` 是**算出来的**（资料内容向量相近）；
 * `mention` 表示「这个概念出现在这份资料里」；`cooccur` 表示两个概念常出现在同一批资料里，
 * **不代表因果关系**。四者在界面上必须画得不一样，否则用户会把「算法猜的」当成「我建的」。
 */
export type GraphEdgeKind = 'topic' | 'citation' | 'similar' | 'mention' | 'cooccur'

/** 图谱节点。 */
export interface KnowledgeGraphNode {
  id: string
  kind: GraphNodeKind
  label: string
  subtitle: string | null
  topicId: string | null
  /** 0~1，用于节点大小。 */
  weight: number
  updatedAt: string
}

/** 图谱边。 */
export interface KnowledgeGraphEdge {
  source: string
  target: string
  kind: GraphEdgeKind
  weight: number
}

/** 图谱的截断与阈值说明：「图上少画了什么」必须能被说出来。 */
export interface KnowledgeGraphLimits {
  maxNodes: number
  totalDocuments: number
  includedDocuments: number
  totalNotes: number
  includedNotes: number
  similarityThreshold: number
  usedIndexId: string | null
  similarityEdgeCount: number
  /** 本库可显示的概念实体总数。 */
  totalEntities?: number
  /** 实际画出来的实体数。 */
  includedEntities?: number
  /** 共现连线数。 */
  cooccurrenceEdgeCount?: number
}

/** 知识图谱（L1：资料 / 笔记 / 专题 / 概念实体）。不参与检索。 */
export interface KnowledgeGraph {
  knowledgeBaseId: string
  generatedAt: string
  nodes: KnowledgeGraphNode[]
  edges: KnowledgeGraphEdge[]
  limits: KnowledgeGraphLimits
  hints: string[]
}

/**
 * 读取知识图谱。
 *
 * @param knowledgeBaseId 知识库 ID
 * @param options 节点上限（10~1000）、相似边阈值（0~1）、每个节点最多相似的邻居数（1~10）
 */
export async function getKnowledgeGraph(
  knowledgeBaseId: string,
  options: { maxNodes?: number; threshold?: number; maxNeighbors?: number } = {},
): Promise<KnowledgeGraph> {
  const params = new URLSearchParams()
  if (options.maxNodes !== undefined) params.set('maxNodes', String(options.maxNodes))
  if (options.threshold !== undefined) params.set('threshold', String(options.threshold))
  if (options.maxNeighbors !== undefined) params.set('maxNeighbors', String(options.maxNeighbors))
  const query = params.toString()
  return await request<KnowledgeGraph>(
    `/api/knowledge-bases/${knowledgeBaseId}/graph${query ? `?${query}` : ''}`,
  )
}

export async function createKnowledgeBase(name: string): Promise<KnowledgeBase> {
  return await request<KnowledgeBase>('/api/knowledge-bases', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ name }),
  })
}

/** 删除知识库时连带删掉的数量，用来在提示里告诉用户「删了什么」。 */
export interface KnowledgeBaseDeletionResult {
  knowledgeBaseId: string
  name: string
  deletedDocuments: number
  deletedChunks: number
  deletedNotes: number
  deletedTopics: number
  deletedChatSessions: number
}

/**
 * 删除知识库：资料、切片、向量、笔记、专题、问答历史会一起消失，不可恢复。
 * 默认知识库由后端拒绝（409），界面应当先隐藏入口。
 */
export async function deleteKnowledgeBase(knowledgeBaseId: string): Promise<KnowledgeBaseDeletionResult> {
  return await request<KnowledgeBaseDeletionResult>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}`,
    { method: 'POST' },
  )
}

export async function createKnowledgeChatSession(knowledgeBaseId: string, title = '新的对话'): Promise<KnowledgeChatSession> {
  return await request<KnowledgeChatSession>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ title }),
    },
  )
}

export async function listKnowledgeChatSessions(knowledgeBaseId: string): Promise<KnowledgeChatSession[]> {
  return await request<KnowledgeChatSession[]>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions`,
  )
}

export async function renameKnowledgeChatSession(knowledgeBaseId: string, sessionId: string, title: string): Promise<void> {
  await requestVoid(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions/${encodeURIComponent(sessionId)}`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ title }),
    },
  )
}

export async function deleteKnowledgeChatSession(knowledgeBaseId: string, sessionId: string): Promise<void> {
  await requestVoid(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions/${encodeURIComponent(sessionId)}/delete`,
    { method: 'POST' },
  )
}

export async function deleteKnowledgeChatSessions(knowledgeBaseId: string, sessionIds: string[]): Promise<number> {
  const result = await request<{ deletedCount?: number }>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions/batch-delete`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ sessionIds }),
    },
  )
  return result.deletedCount ?? 0
}

export async function exportKnowledgeChatSession(knowledgeBaseId: string, sessionId: string): Promise<Blob> {
  return await requestBlob(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions/${encodeURIComponent(sessionId)}/export`,
  )
}

export async function listKnowledgeChatMessages(knowledgeBaseId: string, sessionId: string): Promise<KnowledgeChatMessage[]> {
  return await request<KnowledgeChatMessage[]>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions/${encodeURIComponent(sessionId)}/messages`,
  )
}

export async function sendKnowledgeChatMessage(knowledgeBaseId: string, sessionId: string, message: string, toolOptions?: ChatToolOptions): Promise<ChatReply> {
  const result = await request<{ answer?: string; citations?: Citation[]; toolCalls?: ToolCallTrace[]; toolCallingEnabled?: boolean; webSearchEnabled?: boolean; fileAccessEnabled?: boolean; retrieval?: KnowledgeChatRetrieval }>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions/${encodeURIComponent(sessionId)}/chat`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ message, ...toolOptions }),
    },
  )
  return {
    answer: result.answer || '模型暂时没有返回文本内容。',
    citations: result.citations || [],
    toolCalls: result.toolCalls || [],
    toolCallingEnabled: result.toolCallingEnabled,
    webSearchEnabled: result.webSearchEnabled,
    fileAccessEnabled: result.fileAccessEnabled,
    retrieval: result.retrieval,
  }
}

/**
 * 流式问答：逐块回调增量文本，`done` 后返回完整答案。
 *
 * <p>
 * 用 `fetch` + `ReadableStream` 而不是 `EventSource`：问答是 POST，`EventSource` 只能发 GET。
 * 调用方传入 `signal` 即可实现「停止生成」；中止后服务端不会落库，历史里不会留半句话。
 * 引用与检索诊断不在流里，`done` 之后重新拉一次会话消息即可（与非流式同一份落库数据）。
 * </p>
 */
export async function streamKnowledgeChatMessage(
  knowledgeBaseId: string,
  sessionId: string,
  message: string,
  options: {
    /** 收到一段增量文本。 */
    onDelta: (text: string) => void
    /** 用于「停止生成」。 */
    signal?: AbortSignal
    toolOptions?: ChatToolOptions
  },
): Promise<{ answer: string }> {
  const response = await sendRequest(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/sessions/${encodeURIComponent(sessionId)}/chat/stream`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ message, ...options.toolOptions }),
      timeoutMs: 0,
      signal: options.signal,
    },
  )
  if (!response.ok) throw new Error(await getErrorMessage(response))
  if (!response.body) throw new Error('当前运行环境不支持流式响应。')

  const reader = response.body.getReader()
  const decoder = new TextDecoder()
  let buffer = ''
  let answer = ''

  try {
    while (true) {
      const { done, value } = await reader.read()
      if (done) break

      buffer += decoder.decode(value, { stream: true })
      let boundary = buffer.indexOf('\n\n')
      while (boundary >= 0) {
        const frame = buffer.slice(0, boundary).trim()
        buffer = buffer.slice(boundary + 2)
        boundary = buffer.indexOf('\n\n')
        if (!frame.startsWith('data:')) continue

        const payload = JSON.parse(frame.slice(5).trim()) as {
          type: string
          text?: string
          answer?: string
          message?: string
        }
        if (payload.type === 'delta' && payload.text) {
          answer += payload.text
          options.onDelta(payload.text)
        } else if (payload.type === 'done') {
          answer = payload.answer ?? answer
        } else if (payload.type === 'error') {
          throw new Error(payload.message || '生成失败，请重试。')
        }
      }
    }
  } finally {
    reader.releaseLock()
  }

  return { answer }
}

/**
 * 一条问答引用：rank/chunkIndex/chunkId 可回溯到“哪份资料的哪一段”，
 * snippet 用于悬浮预览，similarity 是余弦相似度（0~1）。
 * 旧数据可能只有前三个字段。
 */
export interface Citation {
  documentId: string
  fileName: string
  similarity: number
  rank?: number
  chunkId?: number
  chunkIndex?: number
  snippet?: string | null
  // 音视频切片在媒体中的起始秒数；普通文档为 null。前端据此提供“跳到这里播放”。
  mediaStartSeconds?: number | null
}

/** 本轮检索的索引上下文，用于解释“为什么是这几条资料”。 */
export interface KnowledgeChatRetrieval {
  indexId?: string | null
  embeddingSpecName?: string | null
  warning?: string | null
  legacyIndex: boolean
}

/** 助手消息落库的答案元数据：检索上下文 + 工具调用审计 + 网页来源。 */
export interface KnowledgeChatAnswerMeta {
  retrieval?: KnowledgeChatRetrieval | null
  toolCalls?: ToolCallTrace[] | null
  sources?: string[] | null
}

export interface ToolCallTrace {
  name: string
  arguments: string
  resultPreview: string
  succeeded: boolean
  elapsedMilliseconds: number
}

export interface ChatReply {
  answer: string
  citations: Citation[]
  toolCalls?: ToolCallTrace[]
  toolCallingEnabled?: boolean
  webSearchEnabled?: boolean
  fileAccessEnabled?: boolean
  retrieval?: KnowledgeChatRetrieval
}

/**
 * 单轮问答的工具开关。传 null/undefined 时沿用设置页保存的偏好；
 * 传布尔值只对本次提问生效。
 */
export interface ChatToolOptions {
  enableToolCalling?: boolean
  enableWebSearch?: boolean
  enableFileAccess?: boolean
}

/** 设置页默认值：不调用工具、不联网，但允许查看本地文件。 */
export const defaultChatToolOptions: Required<ChatToolOptions> = {
  enableToolCalling: false,
  enableWebSearch: false,
  enableFileAccess: true,
}

export async function uploadDocument(
  file: File,
  knowledgeBaseId: string,
  onProgress?: (uploadedBytes: number, totalBytes: number) => void,
): Promise<UploadResult> {
  const uploadKey = `myfirstmafagent.upload.${knowledgeBaseId}.${encodeURIComponent(file.name)}.${file.size}.${file.lastModified}`
  let session: UploadSessionResult | undefined
  const savedSessionId = window.localStorage.getItem(uploadKey)
  if (savedSessionId) {
    try {
      session = await getUploadSession(savedSessionId)
      if (session.fileName !== file.name || session.sizeBytes !== file.size || !['uploading', 'completed'].includes(session.status.toLowerCase()))
        session = undefined
    } catch {
      session = undefined
    }
    if (!session) window.localStorage.removeItem(uploadKey)
  }

  if (!session) {
    session = await request<UploadSessionResult>('/api/uploads', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ knowledgeBaseId, fileName: file.name, sizeBytes: file.size, contentType: file.type || 'application/octet-stream' }),
    })
    window.localStorage.setItem(uploadKey, session.id)
  }

  if (session.status.toLowerCase() === 'completed') {
    const result = await completeUpload(session.id)
    window.localStorage.removeItem(uploadKey)
    onProgress?.(file.size, file.size)
    return result
  }

  let uploadedBytes = session.uploadedBytes
  const chunkSizeBytes = session.chunkSizeBytes
  if (chunkSizeBytes <= 0) throw new Error('服务器返回了无效的分片大小。')
  onProgress?.(uploadedBytes, file.size)

  while (uploadedBytes < file.size) {
    const offset = uploadedBytes
    const end = Math.min(file.size, offset + chunkSizeBytes)
    let chunkAccepted = false

    for (let attempt = 0; attempt < 3 && !chunkAccepted; attempt++) {
      try {
        const response = await sendRequest(`/api/uploads/${encodeURIComponent(session.id)}/chunks?offset=${offset}`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/octet-stream' },
          body: file.slice(offset, end),
          // 单个分片可能很大；分片上传不应被默认 60 秒超时打断。
          timeoutMs: 0,
        })
        if (response.status === 409) {
          session = await getUploadSession(session.id)
          if (session.status.toLowerCase() === 'completed') {
            uploadedBytes = file.size
            chunkAccepted = true
            break
          }
          if (session.uploadedBytes === offset)
            throw new UploadRequestError(await getErrorMessage(response), response.status)
          uploadedBytes = session.uploadedBytes
          onProgress?.(uploadedBytes, file.size)
          chunkAccepted = true
          break
        }
        if (!response.ok) throw new UploadRequestError(await getErrorMessage(response), response.status)
        const result = await response.json() as UploadChunkResult
        if (result.uploadedBytes <= offset || result.uploadedBytes > end)
          throw new Error('服务器返回的分片偏移无效。')
        uploadedBytes = result.uploadedBytes
        onProgress?.(uploadedBytes, file.size)
        chunkAccepted = true
      } catch (error) {
        if (error instanceof UploadRequestError
          && error.status < 500
          && error.status !== 408
          && error.status !== 429)
          throw error
        if (attempt === 2) throw error
        await new Promise(resolve => window.setTimeout(resolve, 500 * (attempt + 1)))
        session = await getUploadSession(session.id)
        uploadedBytes = session.status.toLowerCase() === 'completed' ? file.size : session.uploadedBytes
        onProgress?.(uploadedBytes, file.size)
        if (uploadedBytes > offset) chunkAccepted = true
      }
    }

    if (!chunkAccepted) throw new Error('分片上传未能完成，请重新选择同一文件继续续传。')
  }

  const result = await completeUpload(session.id)
  window.localStorage.removeItem(uploadKey)
  onProgress?.(file.size, file.size)
  return result
}

async function getUploadSession(id: string): Promise<UploadSessionResult> {
  return await request<UploadSessionResult>(`/api/uploads/${encodeURIComponent(id)}`)
}

async function completeUpload(id: string): Promise<UploadResult> {
  return await request<UploadResult>(`/api/uploads/${encodeURIComponent(id)}/complete`, { method: 'POST', timeoutMs: 0 })
}

class UploadRequestError extends Error {
  constructor(message: string, readonly status: number) {
    super(message)
  }
}

export async function retryDocument(documentId: string): Promise<DocumentResult> {
  return await request<DocumentResult>(`/api/documents/${encodeURIComponent(documentId)}/retry`, { method: 'POST' })
}

export async function deleteDocument(documentId: string): Promise<void> {
  await requestVoid(`/api/documents/${encodeURIComponent(documentId)}`, { method: 'POST' })
}

export async function downloadDocument(documentId: string): Promise<Blob> {
  return await requestBlob(`/api/documents/${encodeURIComponent(documentId)}/download`)
}

/**
 * 原始文件的可直链地址，用于把图片当缩略图、把音频塞进 `<audio>`。
 *
 * <p>
 * 之所以不复用 `downloadDocument`（它返回 Blob）：`<img src>` / `<audio src>` 不能走 fetch + await，
 * 而在桌面壳里主进程会通过 `webRequest` 注入 `X-Api-Token`，直链同样能拿到令牌。
 * 后端该路由开了 `enableRangeProcessing`，所以音频可以拖动进度条。
 * </p>
 */
export function documentAssetUrl(documentId: string): string {
  return `${apiBaseUrl}/api/documents/${encodeURIComponent(documentId)}/download`
}

export async function listDocuments(knowledgeBaseId?: string): Promise<DocumentResult[]> {
  const query = knowledgeBaseId ? `?knowledgeBaseId=${encodeURIComponent(knowledgeBaseId)}` : ''
  return await request<DocumentResult[]>(`/api/documents${query}`)
}

export async function askAssistant(message: string, knowledgeBaseId?: string, toolOptions?: ChatToolOptions): Promise<ChatReply> {
  const result = await request<{ answer?: string; citations?: Citation[]; toolCalls?: ToolCallTrace[] }>('/api/chat', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ message, knowledgeBaseId, ...toolOptions }),
    timeoutMs: 0,
  })
  return {
    answer: result.answer || '模型暂时没有返回文本内容。',
    citations: result.citations || [],
    toolCalls: result.toolCalls || [],
  }
}

export async function searchKnowledgeBase(query: string, knowledgeBaseId: string, limit = 5): Promise<SemanticSearchResult[]> {
  const result = await request<{ results?: SemanticSearchResult[] }>('/api/search', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ query, knowledgeBaseId, limit }),
    timeoutMs: 0,
  })
  return result.results ?? []
}

export async function listTopics(knowledgeBaseId: string): Promise<Topic[]> {
  return await request<Topic[]>(`/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/topics`)
}

export async function createTopic(knowledgeBaseId: string, name: string, color?: string): Promise<Topic> {
  return await request<Topic>(`/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/topics`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ name, color }),
  })
}

export async function updateTopic(knowledgeBaseId: string, topicId: string, name: string, color?: string): Promise<Topic> {
  return await request<Topic>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/topics/${encodeURIComponent(topicId)}`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ name, color }),
    },
  )
}

export async function deleteTopic(knowledgeBaseId: string, topicId: string): Promise<void> {
  await requestVoid(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/topics/${encodeURIComponent(topicId)}/delete`,
    { method: 'POST' },
  )
}

export async function assignDocumentTopic(documentId: string, topicId: string | null): Promise<void> {
  await requestVoid(`/api/documents/${encodeURIComponent(documentId)}/topic`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ topicId }),
  })
}

export interface NoteListFilter {
  query?: string
  category?: string
  documentId?: string | null
  topicId?: string | null
}

export async function listNotes(knowledgeBaseId: string, filter: NoteListFilter = {}): Promise<NoteRecord[]> {
  const params = new URLSearchParams()
  if (filter.query?.trim()) params.set('query', filter.query.trim())
  if (filter.category?.trim()) params.set('category', filter.category.trim())
  if (filter.documentId) params.set('documentId', filter.documentId)
  if (filter.topicId) params.set('topicId', filter.topicId)
  const suffix = params.size ? `?${params.toString()}` : ''
  return await request<NoteRecord[]>(`/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/notes${suffix}`)
}

/** 批量导出笔记：接口直接回 Markdown 文件，前端只负责把 Blob 落成下载。 */
export async function exportNotes(knowledgeBaseId: string, noteIds?: string[]): Promise<{ blob: Blob; fileName: string }> {
  const response = await sendRequest(`/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/notes/export`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ noteIds: noteIds ?? null }),
    timeoutMs: 0,
  })
  if (!response.ok) throw new Error(await getErrorMessage(response))

  const disposition = response.headers.get('Content-Disposition') ?? ''
  const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)
  const rawName = match?.[1]?.trim()
  const fileName = rawName ? decodeURIComponent(rawName) : 'notes.md'
  return { blob: await response.blob(), fileName }
}

export interface KnowledgePackageExportSummary {
  fileName: string
  documents: number
  notes: number
  topics: number
  warnings: number
  /** 用户在“另存为”对话框里点了取消——不是错误，前端不必提示失败。 */
  cancelled?: boolean
  /** 用户选定的文件名；走浏览器兜底下载时为 null。 */
  savedTo?: string | null
}

/** File System Access API：浏览器/Electron 都支持，用来让用户自己挑目录。 */
interface SaveFilePickerOptions {
  suggestedName?: string
  types?: Array<{ description?: string; accept: Record<string, string[]> }>
}

interface SaveFileHandle {
  name: string
  createWritable: () => Promise<WritableStream<Uint8Array>>
}

type SaveFilePicker = (options?: SaveFilePickerOptions) => Promise<SaveFileHandle>

function saveFilePicker(): SaveFilePicker | undefined {
  return (window as unknown as { showSaveFilePicker?: SaveFilePicker }).showSaveFilePicker
}

export interface KnowledgePackageImportResult {
  knowledgeBaseId: string
  knowledgeBaseName: string
  documents: number
  notes: number
  topics: number
  warnings: string[]
}

/**
 * 导出整个知识库为可移植包（zip：manifest.json + 原始文件）。
 *
 * 流程刻意做成「服务端边读边发 → 客户端边收边写」：
 * 1. 先弹“另存为”让用户自己选目录（File System Access API，Electron/Chromium 可用）；
 * 2. 选好之后把响应体直接管道写进那个文件，全程不进内存、服务端也不落临时文件。
 * 浏览器不支持该 API 时，退回普通下载（桌面端由 Electron 的 will-download 弹保存框）。
 */
export async function exportKnowledgeBasePackage(knowledgeBaseId: string): Promise<KnowledgePackageExportSummary> {
  // 必须拿到原始响应体做流式管道，因此不能用 request/requestBlob。
  const response = await sendRequest(`/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/package`, {
    timeoutMs: 0,
  })
  if (!response.ok) throw new Error(await getErrorMessage(response))

  const disposition = response.headers.get('Content-Disposition') ?? ''
  const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)
  const rawName = match?.[1]?.trim()
  const fileName = rawName ? decodeURIComponent(rawName) : `${knowledgeBaseId}.zjpack.zip`
  const numberHeader = (name: string) => {
    const raw = response.headers.get(name)
    return raw ? Number.parseInt(raw, 10) || 0 : 0
  }

  const summary: KnowledgePackageExportSummary = {
    fileName,
    documents: numberHeader('X-Package-Documents'),
    notes: numberHeader('X-Package-Notes'),
    topics: numberHeader('X-Package-Topics'),
    warnings: numberHeader('X-Package-Warnings'),
  }

  const picker = saveFilePicker()
  if (picker && response.body) {
    let handle: SaveFileHandle | null = null
    try {
      handle = await picker({
        suggestedName: fileName,
        types: [{ description: '知识库包', accept: { 'application/zip': ['.zip'] } }],
      })
    } catch (error) {
      if ((error as DOMException | undefined)?.name === 'AbortError') {
        return { ...summary, cancelled: true }
      }
      // 其它异常（例如浏览器策略禁用）：退回下面的普通下载。
      handle = null
    }

    if (handle) {
      const writable = await handle.createWritable()
      await response.body.pipeTo(writable)
      return { ...summary, savedTo: handle.name }
    }
  }

  const blob = await response.blob()
  const url = URL.createObjectURL(blob)
  const link = document.createElement('a')
  link.href = url
  link.download = fileName
  document.body.appendChild(link)
  link.click()
  link.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  return { ...summary, savedTo: null }
}

/** 导入知识库包，服务端会新建一个知识库并把资料重新排队解析。 */
export async function importKnowledgeBasePackage(file: File): Promise<KnowledgePackageImportResult> {
  const form = new FormData()
  form.append('file', file, file.name)
  return await request<KnowledgePackageImportResult>('/api/knowledge-bases/import', {
    method: 'POST',
    body: form,
    timeoutMs: 0,
  })
}

export async function createNote(knowledgeBaseId: string, input: NoteInput): Promise<NoteRecord> {
  return await request<NoteRecord>(`/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/notes`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(input),
  })
}

export async function updateNote(knowledgeBaseId: string, noteId: string, input: NoteInput): Promise<NoteRecord> {
  return await request<NoteRecord>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/notes/${encodeURIComponent(noteId)}`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(input),
    },
  )
}

export async function setNotePinned(knowledgeBaseId: string, noteId: string, pinned: boolean): Promise<NoteRecord> {
  return await request<NoteRecord>(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/notes/${encodeURIComponent(noteId)}/pin`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ pinned }),
    },
  )
}

export async function deleteNote(knowledgeBaseId: string, noteId: string): Promise<void> {
  await requestVoid(
    `/api/knowledge-bases/${encodeURIComponent(knowledgeBaseId)}/notes/${encodeURIComponent(noteId)}/delete`,
    { method: 'POST' },
  )
}

export async function getDocumentContent(documentId: string, offset = 0, length = 8000): Promise<DocumentContentPage> {
  return await request<DocumentContentPage>(
    `/api/documents/${encodeURIComponent(documentId)}/content?offset=${offset}&length=${length}`,
  )
}
