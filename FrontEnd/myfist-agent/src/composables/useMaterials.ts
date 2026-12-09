import { ref } from 'vue'
import {
  assignDocumentTopic,
  deleteDocument as deleteDocumentApi,
  downloadDocument,
  listDocuments,
  retryDocument as retryDocumentApi,
  uploadDocument,
} from '../services/api'
import type { MaterialItem } from '../types'
import {
  fileExtension,
  isAudioExtension,
  isHtmlExtension,
  isImageExtension,
  isVideoExtension,
  maxSizeForExtension,
  SUPPORTED_EXTENSIONS,
} from '../fileTypes'
import { downloadBlob } from '../utils/download'
import { formatSize } from '../utils/format'
import { confirmAction } from '../services/dialog'
import { markApiOffline } from './useApiStatus'
import { showToast } from './useToast'
import type { useKnowledgeBases } from './useKnowledgeBases'

/** 上传轮询间隔：解析在后台跑，文件多时靠它把进度刷出来。 */
const MATERIAL_POLL_INTERVAL_MS = 2500

/** 按扩展名判定资料类型，列表图标与筛选都以它为准。 */
function kindOf(extension: string): MaterialItem['kind'] {
  return extension === '.pdf' ? 'pdf'
    : isVideoExtension(extension) ? 'video'
      : isAudioExtension(extension) ? 'audio'
        : isImageExtension(extension) ? 'image'
          : isHtmlExtension(extension) ? 'html' : 'document'
}

/** 资料列表、上传、原文阅读与音视频播放。 */
export function useMaterials(knowledgeBases: ReturnType<typeof useKnowledgeBases>) {
  const { activeKnowledgeBaseId, activeTopicId, topics, loadTopics } = knowledgeBases

  const materials = ref<MaterialItem[]>([])
  const readerDocument = ref<{ id: string; title: string; fileName?: string; extension?: string } | null>(null)
  // 引用点了“第几分几秒”时打开的播放器（只对音视频资料有值）。
  const playingMedia = ref<{ documentId: string; title: string; fileName?: string; seconds: number } | null>(null)
  let materialsPollTimer: ReturnType<typeof setTimeout> | undefined

  function stopPolling() {
    if (materialsPollTimer) clearTimeout(materialsPollTimer)
    materialsPollTimer = undefined
  }

  async function loadMaterials() {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return

    try {
      const documents = await listDocuments(knowledgeBaseId)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      const colors = ['lilac', 'mint', 'peach', 'blue', 'rose', 'sage']
      materials.value = documents.map((document, index) => {
        const extension = document.extension.toLowerCase()
        const status = document.status.toLowerCase()
        return {
          id: document.id,
          title: document.fileName.replace(/\.[^.]+$/, ''),
          fileName: document.fileName,
          kind: kindOf(extension),
          category: document.topicId
            ? topics.value.find(topic => topic.id === document.topicId)?.name ?? '本地知识库'
            : '本地知识库',
          detail: `${extension.replace('.', '').toUpperCase()} · ${formatSize(document.sizeBytes)}`,
          updated: new Date(document.createdAt).toLocaleString('zh-CN', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' }),
          status: status === 'ready' ? 'ready' : status === 'failed' ? 'failed' : 'processing',
          color: colors[index % colors.length] ?? 'lilac',
          iconColor: 'purple',
          summary: document.summary,
          progress: document.progress,
          processingStage: document.processingStage,
          error: document.error,
          topicId: document.topicId ?? undefined,
        }
      })
      // 还有资料在解析就继续轮询；全部结束后停掉，避免空转请求。
      const hasProcessingDocuments = documents.some(document => ['queued', 'processing'].includes(document.status.toLowerCase()))
      if (hasProcessingDocuments && !materialsPollTimer) {
        materialsPollTimer = window.setTimeout(() => {
          materialsPollTimer = undefined
          void loadMaterials()
        }, MATERIAL_POLL_INTERVAL_MS)
      } else if (!hasProcessingDocuments && materialsPollTimer) {
        stopPolling()
      }
    } catch {
      if (knowledgeBaseId === activeKnowledgeBaseId.value) markApiOffline()
    }
  }

  function receiveFiles(files: FileList | null) {
    if (!files?.length) return
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) {
      showToast('请先选择一个知识库。')
      return
    }
    const uploadTopicId = activeTopicId.value && activeTopicId.value !== 'none' ? activeTopicId.value : null
    const accepted = Array.from(files).filter((file) => {
      const extension = fileExtension(file.name)
      return SUPPORTED_EXTENSIONS.includes(extension) && file.size > 0 && file.size <= maxSizeForExtension(extension)
    })
    const rejected = files.length - accepted.length
    if (rejected) showToast(`${rejected} 个文件格式不支持、为空或超过上限（视频 5 GiB，音频 300 MiB，其他文件 50 MiB）。`)
    if (!accepted.length) return

    const uploadQueue = accepted.map((file) => {
      const extension = fileExtension(file.name)
      const kind = kindOf(extension)
      const item: MaterialItem = {
        id: `upload-${crypto.randomUUID()}`,
        title: file.name.replace(/\.[^.]+$/, ''),
        fileName: file.name,
        kind,
        category: '本次上传',
        detail: `${extension.replace('.', '').toUpperCase()} · ${formatSize(file.size)}`,
        updated: '刚刚',
        status: 'processing',
        color: kind === 'video' ? 'peach' : kind === 'audio' ? 'rose' : kind === 'image' ? 'blue' : kind === 'pdf' ? 'lilac' : kind === 'html' ? 'sage' : 'mint',
        iconColor: kind === 'video' ? 'orange' : kind === 'html' ? 'green' : 'purple',
        progress: 0,
        processingStage: '准备上传',
      }
      materials.value.unshift(item)
      return { file, item }
    })

    showToast(`正在上传 ${accepted.length} 个文件…`)
    // 串行上传：并发会同时抢占解析队列，进度也更难读。
    void (async () => {
      for (const { file, item } of uploadQueue) {
        try {
          const result = await uploadDocument(file, knowledgeBaseId, (uploadedBytes, totalBytes) => {
            item.progress = totalBytes === 0 ? 0 : Math.floor(uploadedBytes / totalBytes * 100)
            item.processingStage = `上传中 ${formatSize(uploadedBytes)} / ${formatSize(totalBytes)}`
          })
          item.id = result.id
          item.status = result.status.toLowerCase() === 'failed' ? 'failed' : result.status.toLowerCase() === 'ready' ? 'ready' : 'processing'
          item.progress = result.status.toLowerCase() === 'ready' ? 100 : 0
          item.processingStage = result.status.toLowerCase() === 'ready' ? '已完成' : '排队中'
          item.category = '本机文件'
          item.detail = `${result.extension.replace('.', '').toUpperCase()} · ${formatSize(result.sizeBytes)}`
          if (item.status === 'failed') showToast(`${file.name} 处理失败：${result.error || '请检查模型/媒体配置'}`)
          if (uploadTopicId) {
            try {
              await assignDocumentTopic(result.id, uploadTopicId)
              item.topicId = uploadTopicId
              item.category = topics.value.find(topic => topic.id === uploadTopicId)?.name ?? item.category
            } catch {
              // 专题归档失败不影响上传本身，可在资料菜单中重新指定。
            }
          }
          void loadMaterials()
          void loadTopics()
        } catch (error) {
          item.status = 'failed'
          item.error = error instanceof Error ? error.message : '请检查 API 服务'
          item.processingStage = '上传失败；重新选择同一文件可续传'
          showToast(`${file.name} 上传失败：${item.error}`)
        }
      }
    })()
  }

  async function retryProcessing(documentId: string) {
    try {
      await retryDocumentApi(documentId)
      showToast('已重新排队解析。')
      void loadMaterials()
    } catch (error) {
      showToast(error instanceof Error ? error.message : '重新解析失败。')
    }
  }

  /** 删除资料：先走 danger 确认框，再发请求。 */
  async function deleteMaterial(item: MaterialItem) {
    if (!(await confirmAction({
      title: '删除资料',
      message: `确定删除“${item.title}”吗？该资料及其解析内容将被移除，此操作不可恢复。`,
      confirmText: '删除',
      tone: 'danger'
    }))) return
    try {
      await deleteDocumentApi(item.id)
      materials.value = materials.value.filter(material => material.id !== item.id)
      void loadTopics()
      showToast('资料已删除。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '删除资料失败。')
    }
  }

  async function downloadMaterial(item: MaterialItem) {
    try {
      const blob = await downloadDocument(item.id)
      downloadBlob(blob, item.fileName || item.title)
    } catch (error) {
      showToast(error instanceof Error ? error.message : '下载资料失败。')
    }
  }

  async function changeDocumentTopic(documentId: string, topicId: string | null) {
    try {
      await assignDocumentTopic(documentId, topicId)
      const topicName = topicId ? topics.value.find(topic => topic.id === topicId)?.name ?? '本地知识库' : '本地知识库'
      materials.value = materials.value.map(item => item.id === documentId
        ? { ...item, topicId: topicId ?? undefined, category: topicName }
        : item)
      void loadTopics()
      showToast(topicId ? '资料已移动到专题。' : '资料已移回未分类。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '移动资料失败。')
    }
  }

  function openReaderById(documentId: string, fileName?: string) {
    readerDocument.value = {
      id: documentId,
      title: fileName?.replace(/\.[^.]+$/, '') ?? '原文阅读',
      fileName,
    }
  }

  function openReaderFromMaterial(item: MaterialItem) {
    if (item.id.startsWith('upload-')) {
      showToast('资料上传完成后才能阅读原文。')
      return
    }
    readerDocument.value = { id: item.id, title: item.title, fileName: item.fileName }
  }

  function openCitationMedia(payload: { documentId: string; fileName: string; seconds: number }) {
    playingMedia.value = {
      documentId: payload.documentId,
      title: payload.fileName || '视频',
      fileName: payload.fileName,
      seconds: payload.seconds,
    }
  }

  // 切库：作废在途轮询与已打开的阅读器，否则新库界面会挂着旧库的原文。
  knowledgeBases.onKnowledgeBaseChange(async () => {
    stopPolling()
    materials.value = []
    readerDocument.value = null
    playingMedia.value = null
    await loadMaterials()
  })

  // 专题被删：归到它的资料要当场移回未分类，否则列表里还显示一个不存在的专题名。
  knowledgeBases.onTopicRemoved((topicId) => {
    materials.value = materials.value.map(item =>
      item.topicId === topicId ? { ...item, topicId: undefined, category: '本地知识库' } : item)
  })

  return {
    materials,
    readerDocument,
    playingMedia,
    stopPolling,
    loadMaterials,
    receiveFiles,
    retryProcessing,
    deleteMaterial,
    downloadMaterial,
    changeDocumentTopic,
    openReaderById,
    openReaderFromMaterial,
    openCitationMedia,
  }
}
