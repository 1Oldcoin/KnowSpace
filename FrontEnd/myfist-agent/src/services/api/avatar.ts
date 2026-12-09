import { request, requestVoid } from './http'

// ---------- 分身（Avatar） ----------
// 分身与知识库完全隔离：素材、洞察、对话都只写入 avatar_* 表。

export interface AvatarProfile {
  id: string
  displayName: string
  headline: string
  personality: string
  values: string
  strengths: string
  weaknesses: string
  skills: string
  resources: string
  constraints: string
  longTermGoals: string
  riskPreference: 'conservative' | 'balanced' | 'aggressive'
  riskPreferenceLabel: string
  isConfigured: boolean
  updatedAt: string
}

/** 碎片素材：日记、聊天记录、性格描述、形象描述… */
export interface AvatarFragment {
  id: string
  kind: string
  kindLabel: string
  title: string
  content: string
  occurredAt: string
  source: string
  tags: string[]
  isDigested: boolean
}

/** 人格洞察：由素材分析出的一条结论。 */
export interface AvatarInsight {
  id: string
  dimension: string
  dimensionLabel: string
  title: string
  content: string
  confidence: number
  evidenceCount: number
  evidence: string[]
  updatedAt: string
}

/** AI 整理后的一条记忆卡，是分身问答的检索单位。 */
export interface AvatarMemory {
  id: string
  fragmentId: string | null
  kind: string
  kindLabel: string
  memoryType: string
  memoryTypeLabel: string
  stability: string
  title: string
  summary: string
  content: string
  occurredAt: string
  people: string[]
  tags: string[]
  emotion: string
  importance: number
  confidence: number
  lifecycleStatus: 'active' | 'candidate' | 'pending_confirmation' | 'historical' | 'superseded' | 'corrected' | 'archived' | string
  lifecycleLabel: string
  privacyLevel: string
  validFrom: string | null
  validTo: string | null
  supersedesId: string | null
  evidenceCount: number
  lastUsedAt: string | null
  source: string
  vectorState: 'pending' | 'ready' | 'failed' | string
  createdAt: string
}

/** 聊天式投喂的一条对话记录。 */
export interface AvatarFeedEntry {
  id: number
  role: 'user' | 'assistant' | string
  content: string
  createdAt: string
}

export interface AvatarFeedResult {
  reply: string
  memories: AvatarMemory[]
  insights: AvatarInsight[]
  usedFallback: boolean
  warning: string | null
  indexedCount: number
  pendingVectorCount: number
  ingestionId: string | null
  ingestionStatus: string | null
}

/** 异步投喂任务状态。 */
export interface AvatarIngestion {
  id: string
  sourceType: string
  sourceRef: string | null
  status: 'queued' | 'running' | 'completed' | 'partial' | 'failed' | string
  stage: string
  error: string | null
  memoryCount: number
  insightCount: number
  statsJson: string
  createdAt: string
  startedAt: string | null
  completedAt: string | null
}

export type AvatarFeedbackType = 'like' | 'unlike' | 'correction' | 'supplement'

export interface AvatarFeedbackPayload {
  chatMessageId?: number | null
  memoryIds?: string[]
  feedbackType: AvatarFeedbackType
  reasonCode?: string
  comment?: string
  correctedText?: string
}

export interface AvatarFeedbackResult {
  id: string
  chatMessageId: number | null
  memoryIds: string[]
  feedbackType: string
  reasonCode: string
  comment: string
  correctedText: string
  ingestionId: string | null
  createdAt: string
}

export interface AvatarReindexResult {
  indexed: number
  pending: number
  total: number
  warning: string | null
}

export interface AvatarChatCitation {
  memoryId: string
  kind: string
  title: string
  score: number
}

export interface AvatarChatMessage {
  id: number
  role: 'user' | 'assistant' | string
  content: string
  citations: AvatarChatCitation[]
  createdAt: string
}

export interface AvatarChatSession {
  id: string
  title: string
  createdAt: string
  updatedAt: string
}

export interface AvatarChatReply {
  sessionId: string
  answer: string
  citations: AvatarChatCitation[]
  chatMessageId: number
}

/** 人格洞察候选：证据还不够、等待确认的版本。 */
export interface AvatarInsightCandidate {
  id: string
  insightId: string | null
  dimension: string
  dimensionLabel: string
  title: string
  content: string
  confidence: number
  status: string
  scope: string
  evidenceIds: string[]
  supersedesId: string | null
  createdAt: string
}

export interface AvatarDigestResult {
  insightCount: number
  fragmentCount: number
  pendingFragmentCount: number
  insights: AvatarInsight[]
}

export interface AvatarUploadResult {
  imported: number
  fragments: AvatarFragment[]
}

export interface AvatarBehaviorStat {
  category: string
  minutes: number
  count: number
}

export interface AvatarOverview {
  profile: AvatarProfile
  fragmentCount: number
  undigestedCount: number
  insightCount: number
  chatSessionCount: number
  readinessScore: number
  missingInputs: string[]
  recentFragments: AvatarFragment[]
  insights: AvatarInsight[]
  chatSessions: AvatarChatSession[]
  behaviorStats: AvatarBehaviorStat[]
  memoryCount: number
  pendingVectorCount: number
  recentMemories: AvatarMemory[]
  feedEntries: AvatarFeedEntry[]
}

export interface SaveAvatarProfilePayload {
  displayName: string
  headline: string
  personality: string
  values: string
  strengths: string
  weaknesses: string
  skills: string
  resources: string
  constraints: string
  longTermGoals: string
  riskPreference: string
}

export interface CreateAvatarFragmentPayload {
  kind?: string
  title?: string
  content: string
  occurredAt?: string
  tags?: string[]
}

export const avatarFragmentKinds: { value: string; label: string }[] = [
  { value: 'journal', label: '日记' },
  { value: 'chat', label: '聊天记录' },
  { value: 'personality', label: '性格' },
  { value: 'appearance', label: '形象' },
  { value: 'opinion', label: '观点' },
  { value: 'habit', label: '习惯' },
  { value: 'knowledge', label: '见闻' },
  { value: 'relationship', label: '人际' },
  { value: 'other', label: '其它' },
]

export async function getAvatarOverview(): Promise<AvatarOverview> {
  return await request<AvatarOverview>('/api/avatar')
}

export async function saveAvatarProfile(payload: SaveAvatarProfilePayload): Promise<AvatarProfile> {
  return await request<AvatarProfile>('/api/avatar/profile', {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })
}

// ---- 投喂：碎片素材 ----

export async function listAvatarFragments(limit = 100): Promise<AvatarFragment[]> {
  return await request<AvatarFragment[]>(`/api/avatar/fragments?limit=${limit}`)
}

export async function createAvatarFragment(payload: CreateAvatarFragmentPayload): Promise<AvatarFragment> {
  return await request<AvatarFragment>('/api/avatar/fragments', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })
}

export async function uploadAvatarFragmentFile(
  file: File,
  kind: string,
  occurrenceDate?: string,
): Promise<AvatarUploadResult> {
  const form = new FormData()
  form.append('file', file)
  form.append('kind', kind)
  if (occurrenceDate) form.append('occurrenceDate', occurrenceDate)

  return await request<AvatarUploadResult>('/api/avatar/fragments/upload', {
    method: 'POST',
    body: form,
    timeoutMs: 0,
  })
}

export async function deleteAvatarFragment(fragmentId: string): Promise<void> {
  await requestVoid(`/api/avatar/fragments/${encodeURIComponent(fragmentId)}`, { method: 'DELETE' })
}

// ---- 投喂：自由文本 / 文件（AI 自动整理 + 向量化） ----

export async function feedAvatar(text: string, occurredAt?: string): Promise<AvatarFeedResult> {
  return await request<AvatarFeedResult>('/api/avatar/feed', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ text, occurredAt: occurredAt ?? null }),
    // 投喂会同步跑一次模型整理，比默认 60 秒慢。
    timeoutMs: 0,
  })
}

export async function uploadAvatarFeedFile(file: File, occurrenceDate?: string): Promise<AvatarFeedResult> {
  const form = new FormData()
  form.append('file', file)
  if (occurrenceDate) form.append('occurrenceDate', occurrenceDate)

  return await request<AvatarFeedResult>('/api/avatar/feed/upload', {
    method: 'POST',
    body: form,
    timeoutMs: 0,
  })
}

export async function listAvatarFeed(limit = 60): Promise<AvatarFeedEntry[]> {
  return await request<AvatarFeedEntry[]>(`/api/avatar/feed?limit=${limit}`)
}

export async function listAvatarMemories(query = '', limit = 100): Promise<AvatarMemory[]> {
  const params = new URLSearchParams({ limit: String(limit) })
  if (query.trim()) params.set('query', query.trim())
  return await request<AvatarMemory[]>(`/api/avatar/memories?${params.toString()}`)
}

/** 查询一次异步投喂任务的进度。 */
export async function getAvatarIngestion(ingestionId: string): Promise<AvatarIngestion> {
  return await request<AvatarIngestion>(`/api/avatar/ingestions/${encodeURIComponent(ingestionId)}`)
}

/** 人格候选洞察：证据不足时不会直接写进稳定人格。 */
export async function listAvatarInsightCandidates(limit = 50): Promise<AvatarInsightCandidate[]> {
  return await request<AvatarInsightCandidate[]>(`/api/avatar/insights/candidates?limit=${limit}`)
}

export async function confirmAvatarInsight(versionId: string): Promise<AvatarInsightCandidate> {
  return await request<AvatarInsightCandidate>(
    `/api/avatar/insights/candidates/${encodeURIComponent(versionId)}/confirm`,
    { method: 'POST' },
  )
}

/** 回答反馈：像我 / 不像我 / 纠正 / 补充。 */
export async function submitAvatarFeedback(payload: AvatarFeedbackPayload): Promise<AvatarFeedbackResult> {
  return await request<AvatarFeedbackResult>('/api/avatar/feedback', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
    timeoutMs: 0,
  })
}

export async function deleteAvatarMemory(memoryId: string): Promise<void> {
  await requestVoid(`/api/avatar/memories/${encodeURIComponent(memoryId)}`, { method: 'DELETE' })
}

export async function reindexAvatarMemories(all = false, limit = 200): Promise<AvatarReindexResult> {
  return await request<AvatarReindexResult>('/api/avatar/memories/reindex', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ all, limit }),
    timeoutMs: 0,
  })
}

/** 把旧版碎片素材补整理成记忆（迁移用）。 */
export async function migrateAvatarFragments(limit = 12): Promise<AvatarFeedResult> {
  return await request<AvatarFeedResult>(`/api/avatar/memories/migrate?limit=${limit}`, {
    method: 'POST',
    timeoutMs: 0,
  })
}

// ---- 分析：人格洞察 ----

export async function listAvatarInsights(): Promise<AvatarInsight[]> {
  return await request<AvatarInsight[]>('/api/avatar/insights')
}

export async function runAvatarDigest(includeDigested = false): Promise<AvatarDigestResult> {
  return await request<AvatarDigestResult>('/api/avatar/digest', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ includeDigested }),
    timeoutMs: 0,
  })
}

export async function clearAvatarInsights(): Promise<void> {
  await requestVoid('/api/avatar/insights', { method: 'DELETE' })
}

// ---- 问答：第一人称分身 ----

export async function listAvatarChatSessions(): Promise<AvatarChatSession[]> {
  return await request<AvatarChatSession[]>('/api/avatar/chat/sessions')
}

export async function createAvatarChatSession(title?: string): Promise<AvatarChatSession> {
  return await request<AvatarChatSession>('/api/avatar/chat/sessions', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ title: title ?? null }),
  })
}

export async function listAvatarChatMessages(sessionId: string): Promise<AvatarChatMessage[]> {
  return await request<AvatarChatMessage[]>(
    `/api/avatar/chat/sessions/${encodeURIComponent(sessionId)}/messages`,
  )
}

export async function deleteAvatarChatSession(sessionId: string): Promise<void> {
  await requestVoid(`/api/avatar/chat/sessions/${encodeURIComponent(sessionId)}`, { method: 'DELETE' })
}

export async function sendAvatarChat(sessionId: string | null, message: string): Promise<AvatarChatReply> {
  return await request<AvatarChatReply>('/api/avatar/chat', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ sessionId, message }),
    timeoutMs: 0,
  })
}
