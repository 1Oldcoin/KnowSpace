import { request, requestBlob, requestVoid } from './http'

// 桌面版一键备份与恢复。恢复是「暂存 → 重启生效」，所以接口分两步。

export interface BackupStatus {
  available: boolean
  reason: string | null
  pendingRestore: boolean
  uploadsRoot: string
}

/** 备份包清单（与后端 `BackupManifest` 对齐，只取前端要展示的字段）。 */
export interface BackupManifestView {
  format: string
  appVersion: string
  postgreSqlMajorVersion: number
  createdAt: string
  databaseDumpBytes: number
  uploadFileCount: number
  uploadBytes: number
  hasDatabaseDump: boolean
}

/** 查询是否支持在应用内备份、是否有待应用的恢复包。 */
export async function getBackupStatus(): Promise<BackupStatus> {
  return await request<BackupStatus>('/api/backup/status')
}

/**
 * 下载完整备份包（数据库转储 + 上传文件）。
 *
 * <p>转储可能很大，因此不设超时；调用方应给用户明确的进度提示。</p>
 */
export async function exportBackup(): Promise<Blob> {
  return await requestBlob('/api/backup/export', { timeoutMs: 0 })
}

/** 只检查备份包内容，不落盘。 */
export async function inspectBackup(file: File): Promise<BackupManifestView> {
  const body = new FormData()
  body.append('file', file)
  return await request<BackupManifestView>('/api/backup/inspect', { method: 'POST', body, timeoutMs: 0 })
}

/**
 * 上传备份包并暂存，**重启应用后生效**。
 *
 * <p>
 * 运行中直接恢复会让索引 Worker 与任务调度读到半恢复的数据，所以后端只做暂存与校验。
 * </p>
 */
export async function stageBackupRestore(file: File): Promise<{ staged: boolean; restartRequired: boolean }> {
  const body = new FormData()
  body.append('file', file)
  return await request<{ staged: boolean; restartRequired: boolean }>('/api/backup/restore', {
    method: 'POST',
    body,
    timeoutMs: 0,
  })
}

/** 取消待应用的恢复包。 */
export async function cancelPendingRestore(): Promise<void> {
  await requestVoid('/api/backup/restore/cancel', { method: 'POST' })
}
