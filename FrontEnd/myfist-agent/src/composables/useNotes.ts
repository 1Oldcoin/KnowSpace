import { ref } from 'vue'
import {
  createNote as createNoteApi,
  deleteNote as deleteNoteApi,
  exportNotes as exportNotesApi,
  listNotes,
  setNotePinned as setNotePinnedApi,
  updateNote as updateNoteApi,
} from '../services/api'
import type { NoteInput, NoteRecord, NoteSourceRecord } from '../services/api'
import type { NoteDraft, NoteItem } from '../types'
import { downloadBlob } from '../utils/download'
import { confirmAction } from '../services/dialog'
import { showToast } from './useToast'
import type { useKnowledgeBases } from './useKnowledgeBases'

/** 置顶优先，其次按更新时间倒序；新建/更新后都用它重排。 */
function sortNotes(list: NoteItem[]) {
  return [...list].sort((a, b) => Number(b.isPinned) - Number(a.isPinned) || b.updatedAt.localeCompare(a.updatedAt))
}

/** 笔记的日期标签：当天显示到分钟，更早只显示月日。 */
function noteDate(value: string) {
  const date = new Date(value)
  const now = new Date()
  if (date.toDateString() === now.toDateString())
    return `今天 ${date.toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' })}`
  return date.toLocaleDateString('zh-CN', { month: 'numeric', day: 'numeric' })
}

/** 后端记录 → 界面条目。 */
function toNoteItem(note: NoteRecord): NoteItem {
  return {
    id: note.id,
    knowledgeBaseId: note.knowledgeBaseId,
    title: note.title,
    excerpt: note.excerpt,
    content: note.content,
    category: note.category,
    color: note.color,
    tags: note.tags ?? [],
    isPinned: note.isPinned,
    sourceDocumentId: note.sourceDocumentId,
    createdAt: note.createdAt,
    updatedAt: note.updatedAt,
    date: noteDate(note.updatedAt),
    topicId: note.topicId ?? null,
    sources: note.sources ?? [],
    sourceSessionId: note.sourceSessionId ?? null,
  }
}

/** 表单草稿 → 接口入参。 */
function toNoteInput(draft: NoteDraft, sourceDocumentId?: string | null, extra?: Partial<NoteInput>): NoteInput {
  return {
    title: draft.title,
    content: draft.content,
    category: draft.category,
    color: draft.color,
    tags: draft.tags,
    sourceDocumentId,
    topicId: draft.topicId ?? null,
    ...extra,
  }
}

/** 学习笔记：列表、增删改、置顶、导出与「原文摘录」。 */
export function useNotes(knowledgeBases: ReturnType<typeof useKnowledgeBases>) {
  const { activeKnowledgeBaseId } = knowledgeBases

  const notes = ref<NoteItem[]>([])
  const notesLoading = ref(false)
  const notesSaving = ref(false)

  /** 把一条新笔记插到列表最前面（问答存笔记、阅读器摘录共用）。 */
  function prependNote(note: NoteRecord) {
    notes.value = [toNoteItem(note), ...notes.value]
  }

  async function loadNotes(knowledgeBaseId = activeKnowledgeBaseId.value) {
    if (!knowledgeBaseId) {
      notes.value = []
      return
    }
    notesLoading.value = true
    try {
      const list = await listNotes(knowledgeBaseId)
      if (knowledgeBaseId === activeKnowledgeBaseId.value) notes.value = list.map(toNoteItem)
    } catch (error) {
      if (knowledgeBaseId === activeKnowledgeBaseId.value) {
        notes.value = []
        showToast(error instanceof Error ? error.message : '无法读取笔记。')
      }
    } finally {
      if (knowledgeBaseId === activeKnowledgeBaseId.value) notesLoading.value = false
    }
  }

  async function createNoteHandler(draft: NoteDraft) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) {
      showToast('请先选择一个知识库。')
      return
    }
    notesSaving.value = true
    try {
      const note = await createNoteApi(knowledgeBaseId, toNoteInput(draft))
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      prependNote(note)
      showToast('笔记已保存。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '保存笔记失败。')
    } finally {
      notesSaving.value = false
    }
  }

  async function updateNoteHandler(noteId: string, draft: NoteDraft) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    notesSaving.value = true
    try {
      const updated = await updateNoteApi(knowledgeBaseId, noteId, toNoteInput(draft))
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      notes.value = sortNotes(notes.value.map(note => note.id === noteId ? toNoteItem(updated) : note))
      showToast('笔记已更新。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '更新笔记失败。')
    } finally {
      notesSaving.value = false
    }
  }

  async function deleteNoteHandler(note: NoteItem) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    if (!(await confirmAction({
      title: '删除笔记',
      message: `确定删除笔记“${note.title}”吗？此操作不可恢复。`,
      confirmText: '删除',
      tone: 'danger'
    }))) return
    notesSaving.value = true
    try {
      await deleteNoteApi(knowledgeBaseId, note.id)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      notes.value = notes.value.filter(item => item.id !== note.id)
      showToast('笔记已删除。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '删除笔记失败。')
    } finally {
      notesSaving.value = false
    }
  }

  async function pinNoteHandler(note: NoteItem) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    try {
      const updated = await setNotePinnedApi(knowledgeBaseId, note.id, !note.isPinned)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      notes.value = sortNotes(notes.value.map(item => item.id === note.id ? toNoteItem(updated) : item))
      showToast(updated.isPinned ? '笔记已置顶。' : '已取消置顶。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '更新置顶状态失败。')
    }
  }

  async function exportNotesHandler(noteIds: string[]) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    try {
      const { blob, fileName } = await exportNotesApi(knowledgeBaseId, noteIds)
      downloadBlob(blob, fileName)
      showToast(`已导出 ${noteIds.length} 篇笔记。`)
    } catch (error) {
      showToast(error instanceof Error ? error.message : '导出笔记失败。')
    }
  }

  /**
   * 阅读器里的摘录存成笔记。
   *
   * 摘录没有切片序号，ChunkIndex 留 -1；snippet 直接存摘录内容，方便日后回看依据。
   */
  async function saveExcerptNote(
    payload: { title: string; content: string },
    source?: { documentId?: string; fileName?: string },
  ) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId || !payload.content.trim()) return
    const documentId = source?.documentId
    const fileName = source?.fileName ?? '原文'
    const sources: NoteSourceRecord[] | null = documentId
      ? [{ documentId, fileName, chunkIndex: -1, similarity: 0, snippet: payload.content.trim().slice(0, 240) }]
      : null
    try {
      const note = await createNoteApi(knowledgeBaseId, {
        title: payload.title,
        content: payload.content,
        category: '资料摘录',
        color: 'mint',
        tags: ['原文摘录'],
        sourceDocumentId: documentId ?? null,
        sources,
      })
      if (knowledgeBaseId === activeKnowledgeBaseId.value) prependNote(note)
      showToast('已保存为笔记。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '保存笔记失败。')
    }
  }

  // 切库：笔记按库隔离，旧库的条目不能留在新库界面上。
  knowledgeBases.onKnowledgeBaseChange(async () => {
    notes.value = []
    await loadNotes()
  })

  return {
    notes,
    notesLoading,
    notesSaving,
    loadNotes,
    prependNote,
    createNoteHandler,
    updateNoteHandler,
    deleteNoteHandler,
    pinNoteHandler,
    exportNotesHandler,
    saveExcerptNote,
  }
}
