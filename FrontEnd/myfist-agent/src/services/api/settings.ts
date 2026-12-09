import { request } from './http'

// 设置页相关：模型端点、Embedding 规格与索引、Whisper 模型、Agent 偏好默认值。

export interface ModelEndpointSettings {
  endpoint: string
  model: string
  hasApiKey: boolean
  apiKeyHint: string
}

export interface EmbeddingSpec {
  id: string
  name: string
  provider: string
  model: string
  dimensions: number
  maxSequenceLength: number
  revision: string
  fingerprint: string
  endpoint: string | null
  hasApiKey: boolean
  createdAt: string
}

export interface EmbeddingIndexStatus {
  knowledgeBaseId: string
  indexId: string
  specName: string | null
  status: string
  progress: number
  stage: string | null
}

export interface EmbeddingSettings {
  defaultSpecId: string | null
  defaultSpecName: string | null
  specs: EmbeddingSpec[]
  indexes: EmbeddingIndexStatus[]
}

export interface AgentSettings {
  enableToolCalling: boolean
  enableWebSearch: boolean
  enableFileAccess: boolean
}

export const defaultAgentSettings: AgentSettings = {
  enableToolCalling: false,
  enableWebSearch: false,
  enableFileAccess: true,
}

export function normalizeAgentSettings(source?: Partial<AgentSettings> | null): AgentSettings {
  return {
    enableToolCalling: source?.enableToolCalling ?? defaultAgentSettings.enableToolCalling,
    enableWebSearch: source?.enableWebSearch ?? defaultAgentSettings.enableWebSearch,
    enableFileAccess: source?.enableFileAccess ?? defaultAgentSettings.enableFileAccess,
  }
}

export interface AppSettings {
  useCloudApi: boolean
  local: ModelEndpointSettings
  online: ModelEndpointSettings
  preferences: {
    displayName: string
    dailyGoalMinutes: number
  }
  runtime: {
    embeddingModelDirectory: string
    embeddingDimensions: number
    storageRootPath: string
    maxFileSizeBytes: number
    maxVideoFileSizeBytes: number
  }
  embedding: EmbeddingSettings
  /** 旧版本后端不返回该字段，读取时需用 normalizeAgentSettings 兜底。 */
  agent?: AgentSettings
}

export interface SaveSettingsPayload {
  useCloudApi: boolean
  local: { endpoint: string; model: string; apiKey?: string | null }
  online: { endpoint: string; model: string; apiKey?: string | null }
  preferences: { displayName: string; dailyGoalMinutes: number }
  embeddingSpecId?: string | null
  agent?: AgentSettings
}

export async function getAppSettings(): Promise<AppSettings> {
  const settings = await request<AppSettings>('/api/settings')
  settings.agent = normalizeAgentSettings(settings.agent)
  return settings
}

export async function saveAppSettings(payload: SaveSettingsPayload): Promise<AppSettings> {
  const settings = await request<AppSettings>('/api/settings', {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })
  settings.agent = normalizeAgentSettings(settings.agent)
  return settings
}

export interface ImportLocalEmbeddingSpecInput {
  name: string
  model?: string
  dimensions?: number | null
  maxSequenceLength: number
  revision: string
  modelFile: File
  tokenizerFile: File
}

export async function importLocalEmbeddingSpec(input: ImportLocalEmbeddingSpecInput): Promise<EmbeddingSpec> {
  const body = new FormData()
  body.append('name', input.name)
  if (input.model?.trim()) body.append('model', input.model.trim())
  if (input.dimensions) body.append('dimensions', String(input.dimensions))
  body.append('maxSequenceLength', String(input.maxSequenceLength))
  body.append('revision', input.revision)
  body.append('modelFile', input.modelFile)
  body.append('tokenizerFile', input.tokenizerFile)

  // 模型文件可达几十 MB，不设默认超时。
  return await request<EmbeddingSpec>('/api/embedding-specs/import-local', {
    method: 'POST',
    body,
    timeoutMs: 0,
  })
}

export interface RegisterCloudEmbeddingSpecInput {
  name: string
  endpoint: string
  model: string
  apiKey?: string
  dimensions: number
  maxSequenceLength: number
  revision: string
}

export async function registerCloudEmbeddingSpec(input: RegisterCloudEmbeddingSpecInput): Promise<EmbeddingSpec> {
  return await request<EmbeddingSpec>('/api/embedding-specs/register-cloud', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(input),
  })
}

export async function probeEmbeddingSpec(specId: string): Promise<{ dimensions: number; elapsedMilliseconds: number }> {
  // 探针要真的请求一次远端模型，可能比默认 60 秒更慢。
  return await request<{ dimensions: number; elapsedMilliseconds: number }>(
    `/api/embedding-specs/${encodeURIComponent(specId)}/probe`,
    { method: 'POST', timeoutMs: 0 },
  )
}

export interface WhisperModelStatus {
  model: string
  path: string
  exists: boolean
  sizeBytes: number
  modifiedAt: string | null
  autoDownload: boolean
  downloading: boolean
  downloadedBytes: number
  lastError: string | null
  ready: boolean
}

export async function getWhisperModelStatus(): Promise<WhisperModelStatus> {
  return await request<WhisperModelStatus>('/api/media/whisper')
}

/** 导入本地 ggml 模型文件（离线环境的正路）。走原始字节流，避免大文件被 multipart 缓冲。 */
export async function importWhisperModel(file: File): Promise<WhisperModelStatus> {
  return await request<WhisperModelStatus>(
    `/api/media/whisper/import-raw?fileName=${encodeURIComponent(file.name)}`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/octet-stream' },
      body: file,
      timeoutMs: 0,
    },
  )
}

/** 触发后台下载；返回时通常还在下载中，需要轮询 getWhisperModelStatus。 */
export async function downloadWhisperModel(): Promise<WhisperModelStatus> {
  return await request<WhisperModelStatus>('/api/media/whisper/download', { method: 'POST' })
}

export async function deleteWhisperModel(): Promise<WhisperModelStatus> {
  return await request<WhisperModelStatus>('/api/media/whisper', { method: 'DELETE' })
}
