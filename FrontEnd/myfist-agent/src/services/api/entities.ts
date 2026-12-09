import { request } from './http'

// 概念实体（N5）：模型从资料切片里抽出来的名词，以及用户对它的纠错。
//
// 实体是「某个知识库里的概念」：同一份资料放进两个库会得到两套实体，
// 合并/改名也随之按库隔离。这里只放操作单个实体的接口；
// 列表与「排抽取任务」挂在知识库下，见 `knowledge.ts` 的图谱部分。

/** 实体状态。删除等于 `blocked`：保留名字占位，避免下次抽取又把它抽回来。 */
export type EntityStatus = 'active' | 'merged' | 'blocked'

/** 实体类型。只用于图例与提示词，不参与匹配。 */
export type EntityKind = 'concept' | 'technology' | 'person' | 'organization' | 'other'

export interface KnowledgeEntity {
  id: string
  knowledgeBaseId: string
  name: string
  normalizedName: string
  kind: EntityKind | string
  status: EntityStatus | string
  mergedIntoId: string | null
  mentionCount: number
  documentCount: number
  aliases: string[]
  createdAt: string
  updatedAt: string
}

/** 排抽取任务的结果：`queued` 是「排了几个任务」，不是「抽了几个实体」。 */
export interface EntityExtractionQueueResult {
  queued: number
  skipped: number
  total: number
}

/** 列出某知识库的实体。默认只返回正常状态。 */
export async function listEntities(
  knowledgeBaseId: string,
  includeInactive = false,
): Promise<KnowledgeEntity[]> {
  return await request<KnowledgeEntity[]>(
    `/api/knowledge-bases/${knowledgeBaseId}/entities?includeInactive=${includeInactive ? 'true' : 'false'}`,
  )
}

/**
 * 排抽取任务。抽取本身在任务中心里慢慢跑，这里只负责入队。
 *
 * @param force true 表示连「已经抽过且内容版本没变」的资料也重新抽。
 */
export async function queueEntityExtraction(
  knowledgeBaseId: string,
  force = false,
): Promise<EntityExtractionQueueResult> {
  return await request<EntityExtractionQueueResult>(
    `/api/knowledge-bases/${knowledgeBaseId}/entities/extract?force=${force ? 'true' : 'false'}`,
    { method: 'POST' },
  )
}

/** 改名。旧名字会自动降级成别名，否则下次抽取会把旧名字当新实体重新建出来。 */
export async function renameEntity(entityId: string, name: string): Promise<KnowledgeEntity> {
  return await request<KnowledgeEntity>(`/api/entities/${entityId}/rename`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ name }),
  })
}

/** 追加别名。别名与别的实体重名时后端会返回 409。 */
export async function addEntityAliases(entityId: string, aliases: string[]): Promise<KnowledgeEntity> {
  return await request<KnowledgeEntity>(`/api/entities/${entityId}/aliases`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ aliases }),
  })
}

/** 把 `sourceId` 合并进 `targetId`。合并后 source 变成「路标」，不再显示，但名字仍占位。 */
export async function mergeEntity(targetId: string, sourceId: string): Promise<KnowledgeEntity> {
  return await request<KnowledgeEntity>(`/api/entities/${targetId}/merge`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ sourceId }),
  })
}

/** 屏蔽 / 取消屏蔽。这是「删除」的真实语义。 */
export async function setEntityBlocked(entityId: string, blocked: boolean): Promise<KnowledgeEntity> {
  return await request<KnowledgeEntity>(`/api/entities/${entityId}/blocked`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ blocked }),
  })
}
