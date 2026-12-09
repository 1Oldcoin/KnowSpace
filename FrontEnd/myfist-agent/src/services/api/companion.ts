import { request, requestVoid } from './http'

// 伴侣（导入聊天记录 + 人格生成 + 会话问答）。与知识库相互独立。

export interface CompanionProfile {
  id: string
  name: string
  targetSender: string
  platform: string
  personaPrompt: string
  messageCount: number
  createdAt: string
}

export interface CompanionSession {
  id: string
  profileId: string
  title: string
  createdAt: string
}

export interface CompanionMessage {
  id: number | string
  role: 'user' | 'assistant'
  content: string
  createdAt: string
}

export async function listCompanions(): Promise<CompanionProfile[]> {
  return await request<CompanionProfile[]>('/api/companions')
}

export async function importChatHistory(file: File, name: string, targetSender: string, platform: string): Promise<CompanionProfile> {
  const body = new FormData()
  body.append('file', file)
  body.append('name', name)
  body.append('targetSender', targetSender)
  body.append('platform', platform)
  return await request<CompanionProfile>('/api/companions/import', { method: 'POST', body, timeoutMs: 0 })
}

export async function generateCompanionPersona(profileId: string): Promise<CompanionProfile> {
  return await request<CompanionProfile>(`/api/companions/${profileId}/persona`, { method: 'POST' })
}

export async function deleteCompanion(profileId: string): Promise<void> {
  await requestVoid(`/api/companions/${profileId}`, { method: 'DELETE' })
}

export async function createCompanionSession(profileId: string, title: string): Promise<CompanionSession> {
  return await request<CompanionSession>(`/api/companions/${profileId}/sessions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ title }),
  })
}

export async function listCompanionSessions(profileId: string): Promise<CompanionSession[]> {
  return await request<CompanionSession[]>(`/api/companions/${profileId}/sessions`)
}

export async function listCompanionMessages(sessionId: string): Promise<CompanionMessage[]> {
  return await request<CompanionMessage[]>(`/api/companions/sessions/${sessionId}/messages`)
}

export async function sendCompanionMessage(profileId: string, sessionId: string, message: string): Promise<{ answer: string; recalledMessageCount: number }> {
  return await request<{ answer: string; recalledMessageCount: number }>(
    `/api/companions/${profileId}/sessions/${sessionId}/chat`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ message }),
    },
  )
}

/** 伴侣历史的向量索引状态：indexed 是当前向量模型下已建索引的消息数。 */
export interface CompanionIndexStatus {
  profileId: string
  indexed: number
}

export async function getCompanionIndex(profileId: string): Promise<CompanionIndexStatus> {
  return await request<CompanionIndexStatus>(`/api/companions/${profileId}/index`)
}

/** 手动补齐/重建向量索引（导入时已自动后台建一次，这里用于换模型或失败后重试）。 */
export async function reindexCompanion(profileId: string, limit?: number): Promise<{ profileId: string; indexed: number; failed: number; total: number; warning: string | null }> {
  const query = typeof limit === 'number' ? `?limit=${limit}` : ''
  return await request<{ profileId: string; indexed: number; failed: number; total: number; warning: string | null }>(
    `/api/companions/${profileId}/reindex${query}`,
    { method: 'POST', timeoutMs: 0 },
  )
}
