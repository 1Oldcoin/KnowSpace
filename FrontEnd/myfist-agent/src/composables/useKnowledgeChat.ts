import { ref } from 'vue'
import {
  createKnowledgeChatSession,
  createNote,
  deleteKnowledgeChatSession as deleteKnowledgeChatSessionApi,
  deleteKnowledgeChatSessions,
  exportKnowledgeChatSession,
  listKnowledgeChatMessages,
  listKnowledgeChatSessions,
  renameKnowledgeChatSession as renameKnowledgeChatSessionApi,
  streamKnowledgeChatMessage,
} from '../services/api'
import type { ChatToolOptions, KnowledgeChatSession, NoteSourceRecord } from '../services/api'
import type { AssistantMessage } from '../types'
import { confirmAction, promptText } from '../services/dialog'
import { downloadBlob, sanitizeFileName } from '../utils/download'
import { showToast } from './useToast'
import type { useKnowledgeBases } from './useKnowledgeBases'
import type { useNotes } from './useNotes'
import type { Ref } from 'vue'

/** 后端消息 → 界面消息。历史加载与流式收尾共用同一套映射，避免两处字段不一致。 */
type PersistedChatMessage = Awaited<ReturnType<typeof listKnowledgeChatMessages>>[number]

/** 时间只显示到分钟：问答里精确到秒没有意义。 */
function chatTime(value?: string) {
  return new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit' }).format(value ? new Date(value) : new Date())
}

function toChatMessage(message: PersistedChatMessage): AssistantMessage {
  return {
    id: String(message.id),
    role: message.role,
    text: message.content,
    time: chatTime(message.createdAt),
    // 历史会话也要能还原引用与工具痕迹，否则重开对话就丢了“答案依据”。
    citations: message.citations ?? [],
    toolCalls: message.answerMeta?.toolCalls ?? [],
    retrieval: message.answerMeta?.retrieval ?? undefined,
  }
}

/**
 * AI 知识问答：会话列表、历史加载、流式提问与中止。
 *
 * 所有异步回调都带请求版本号：用户快速切会话或切知识库时，晚到的响应直接丢弃，
 * 不会把 A 会话的答案写进 B 会话。
 */
export function useKnowledgeChat(options: {
  knowledgeBases: ReturnType<typeof useKnowledgeBases>
  chatToolOptions: Ref<Required<ChatToolOptions>>
  notes: ReturnType<typeof useNotes>
}) {
  const { activeKnowledgeBaseId } = options.knowledgeBases
  const { chatToolOptions, notes } = options

  const chatMessages = ref<AssistantMessage[]>([])
  const knowledgeChatSessions = ref<KnowledgeChatSession[]>([])
  const activeKnowledgeChatSessionId = ref('')
  // 侧栏「问答历史」列表的一次性加载：只用于侧栏骨架与按钮禁用。
  const isChatSessionListLoading = ref(false)
  // 打开某段历史对话时的消息加载：只影响聊天区，不再清空既有内容。
  const isChatHistoryLoading = ref(false)
  // chatMessages 里当前装的是哪个会话的消息，用来判断「已加载」避免重复请求。
  const chatHistorySessionId = ref('')
  const isChatHistoryMutating = ref(false)
  const isChatBusy = ref(false)
  /** 当前流式问答的中止句柄；切会话/切库/卸载时释放，避免旧流把内容写回新会话。 */
  const chatAbortController = ref<AbortController | null>(null)
  let chatRequestVersion = 0
  let chatHistoryRequestVersion = 0

  /** 作废在途请求并清空消息区，但保留会话列表（删/切会话时用）。 */
  function clearActiveSession() {
    chatRequestVersion++
    chatHistoryRequestVersion++
    chatAbortController.value?.abort(new DOMException('会话已切换', 'AbortError'))
    chatAbortController.value = null
    chatMessages.value = []
    chatHistorySessionId.value = ''
    activeKnowledgeChatSessionId.value = ''
    isChatBusy.value = false
    isChatHistoryLoading.value = false
  }

  /** 作废所有在途请求并清空会话区状态（切知识库时用）。 */
  function resetChatState() {
    clearActiveSession()
    knowledgeChatSessions.value = []
  }

  async function loadKnowledgeChatSessions(knowledgeBaseId: string) {
    isChatSessionListLoading.value = true
    try {
      const sessions = await listKnowledgeChatSessions(knowledgeBaseId)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      knowledgeChatSessions.value = sessions
      const latest = sessions[0]
      if (latest) await openKnowledgeChatSession(latest.id)
      else {
        activeKnowledgeChatSessionId.value = ''
        chatHistorySessionId.value = ''
        chatMessages.value = []
      }
    } catch (error) {
      if (knowledgeBaseId === activeKnowledgeBaseId.value)
        showToast(error instanceof Error ? error.message : '无法读取问答历史。')
    } finally {
      if (knowledgeBaseId === activeKnowledgeBaseId.value) isChatSessionListLoading.value = false
    }
  }

  /**
   * 切换历史对话。
   *
   * 关键点：这里**不清空** chatMessages。以前先清空再请求，messages.length 会瞬间
   * 归零，模版切到欢迎页（居中的大标题 + 提示卡片），数据回来后又切回消息列表，
   * 视觉上就是一次全屏闪烁。现在旧内容留着、盖一层薄遮罩，新数据到了直接替换，
   * 布局不跳；旧内容属于哪个会话由 chatHistorySessionId 记录。
   */
  async function openKnowledgeChatSession(sessionId: string) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    // 已经是这个会话且消息已加载完：不重复请求。
    if (sessionId === activeKnowledgeChatSessionId.value && chatHistorySessionId.value === sessionId) return
    const requestVersion = ++chatHistoryRequestVersion
    activeKnowledgeChatSessionId.value = sessionId
    isChatHistoryLoading.value = true
    try {
      const history = await listKnowledgeChatMessages(knowledgeBaseId, sessionId)
      if (requestVersion !== chatHistoryRequestVersion || knowledgeBaseId !== activeKnowledgeBaseId.value) return
      chatMessages.value = history.map(toChatMessage)
      chatHistorySessionId.value = sessionId
    } catch (error) {
      if (requestVersion === chatHistoryRequestVersion && knowledgeBaseId === activeKnowledgeBaseId.value) {
        // 拉不到就退回空态，不能把上一段对话的内容冒充成这一段。
        chatMessages.value = []
        chatHistorySessionId.value = ''
        showToast(error instanceof Error ? error.message : '无法恢复这段对话。')
      }
    } finally {
      if (requestVersion === chatHistoryRequestVersion) isChatHistoryLoading.value = false
    }
  }

  async function sendMessage(message: string) {
    if (isChatBusy.value || isChatHistoryMutating.value) return
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) {
      showToast('请先选择一个知识库。')
      return
    }

    const requestVersion = ++chatRequestVersion
    isChatBusy.value = true
    let messageAdded = false
    let assistantId: string | null = null
    let sessionId = activeKnowledgeChatSessionId.value
    try {
      if (!sessionId) {
        const session = await createKnowledgeChatSession(knowledgeBaseId)
        if (requestVersion !== chatRequestVersion || knowledgeBaseId !== activeKnowledgeBaseId.value) return
        knowledgeChatSessions.value.unshift(session)
        activeKnowledgeChatSessionId.value = session.id
        sessionId = session.id
      }

      chatMessages.value.push({ id: crypto.randomUUID(), role: 'user', text: message, time: chatTime() })
      messageAdded = true

      // 流式：先放一条空的助手消息，收到增量就追加。首字随模型输出出现，
      // 不再等整段生成完；引用由 done 之后重新拉取会话消息补上（与非流式同一份落库数据）。
      const assistantIdNew = crypto.randomUUID()
      assistantId = assistantIdNew
      chatMessages.value.push({ id: assistantIdNew, role: 'assistant', text: '', time: chatTime() })
      const controller = new AbortController()
      chatAbortController.value = controller

      let result: { answer: string }
      try {
        result = await streamKnowledgeChatMessage(knowledgeBaseId, sessionId, message, {
          signal: controller.signal,
          toolOptions: chatToolOptions.value,
          onDelta: text => {
            const target = chatMessages.value.find(item => item.id === assistantIdNew)
            if (target) target.text += text
          },
        })
      } finally {
        if (chatAbortController.value === controller) chatAbortController.value = null
      }

      if (requestVersion !== chatRequestVersion || knowledgeBaseId !== activeKnowledgeBaseId.value || sessionId !== activeKnowledgeChatSessionId.value) return

      const placeholder = chatMessages.value.find(item => item.id === assistantIdNew)
      if (placeholder) placeholder.text = result.answer

      // 拉回落库版本：引用、工具痕迹与检索诊断不在流里。
      try {
        const history = await listKnowledgeChatMessages(knowledgeBaseId, sessionId)
        if (requestVersion === chatRequestVersion && knowledgeBaseId === activeKnowledgeBaseId.value && sessionId === activeKnowledgeChatSessionId.value) {
          chatMessages.value = history.map(toChatMessage)
          chatHistorySessionId.value = sessionId
        }
      } catch {
        // 拉取失败不影响已经显示的回答；下次打开会话会重新加载。
      }
      const currentSession = knowledgeChatSessions.value.find(session => session.id === sessionId)
      if (currentSession) {
        const updatedSession = {
          ...currentSession,
          title: currentSession.title === '新的对话' ? message.slice(0, 100) : currentSession.title,
          updatedAt: new Date().toISOString(),
        }
        knowledgeChatSessions.value = [updatedSession, ...knowledgeChatSessions.value.filter(session => session.id !== sessionId)]
      }
    } catch (error) {
      if (requestVersion !== chatRequestVersion || knowledgeBaseId !== activeKnowledgeBaseId.value || sessionId !== activeKnowledgeChatSessionId.value) return

      // 用户主动「停止生成」：保留已生成的片段，不弹错误、不补一条提示；
      // 一个字都没生成就停下时把空占位摘掉，避免留一个空白气泡。
      if (error instanceof DOMException && error.name === 'AbortError') {
        const aborted = chatMessages.value.find(item => item.id === assistantId)
        if (aborted && !aborted.text.trim()) {
          chatMessages.value = chatMessages.value.filter(item => item.id !== assistantId)
        }
        return
      }

      if (messageAdded) {
        const failureText = error instanceof Error
          ? `暂时无法连接模型服务：${error.message}`
          : '暂时无法连接模型服务，请检查 API 状态和模型配置。'
        // 流式失败时占位气泡通常是空的：直接用它显示错误，不要再叠一条。
        const placeholder = chatMessages.value.find(item => item.id === assistantId)
        if (placeholder && !placeholder.text.trim()) {
          placeholder.text = failureText
        } else {
          chatMessages.value.push({
            id: crypto.randomUUID(),
            role: 'assistant',
            text: failureText,
            time: chatTime(),
          })
        }
      } else {
        showToast(error instanceof Error ? error.message : '无法创建新对话。')
      }
    } finally {
      if (requestVersion === chatRequestVersion) isChatBusy.value = false
    }
  }

  /** 用户点了「停止生成」：中止流式请求。服务端不会把半句话落库。 */
  function stopChat() {
    chatAbortController.value?.abort(new DOMException('用户已停止生成', 'AbortError'))
    chatAbortController.value = null
  }

  async function startNewChat() {
    if (isChatBusy.value || isChatHistoryMutating.value) return
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) return
    const requestVersion = ++chatRequestVersion
    // 还有历史消息在路上就丢掉它，否则会把旧会话内容盖到新对话上。
    chatHistoryRequestVersion++
    isChatHistoryLoading.value = false
    isChatBusy.value = true
    try {
      const session = await createKnowledgeChatSession(knowledgeBaseId)
      if (requestVersion !== chatRequestVersion || knowledgeBaseId !== activeKnowledgeBaseId.value) return
      knowledgeChatSessions.value.unshift(session)
      activeKnowledgeChatSessionId.value = session.id
      chatMessages.value = []
      chatHistorySessionId.value = session.id
    } catch (error) {
      if (requestVersion === chatRequestVersion) showToast(error instanceof Error ? error.message : '无法创建新对话。')
    } finally {
      if (requestVersion === chatRequestVersion) isChatBusy.value = false
    }
  }

  // 切换历史对话不再被「正在加载」拦住：重复点击由 openKnowledgeChatSession 的
  // 请求版本号处理，最后一次点击胜出。
  function selectKnowledgeChatSession(sessionId: string) {
    if (isChatBusy.value || isChatHistoryMutating.value) return
    void openKnowledgeChatSession(sessionId)
  }

  async function renameHistorySession(sessionId: string) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    const session = knowledgeChatSessions.value.find(item => item.id === sessionId)
    if (!knowledgeBaseId || !session || isChatHistoryMutating.value) return

    const title = await promptText({
      title: '重命名对话',
      label: '对话名称',
      value: session.title,
      maxLength: 100,
      confirmText: '保存'
    })
    if (title === null) return
    const normalizedTitle = title.trim()
    if (!normalizedTitle || normalizedTitle.length > 100) {
      showToast('对话名称必填且不能超过 100 个字符。')
      return
    }

    isChatHistoryMutating.value = true
    try {
      await renameKnowledgeChatSessionApi(knowledgeBaseId, sessionId, normalizedTitle)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      const renamedSession = { ...session, title: normalizedTitle, updatedAt: new Date().toISOString() }
      knowledgeChatSessions.value = [renamedSession, ...knowledgeChatSessions.value.filter(item => item.id !== sessionId)]
      showToast('对话名称已更新。')
    } catch (error) {
      if (knowledgeBaseId === activeKnowledgeBaseId.value)
        showToast(error instanceof Error ? error.message : '重命名对话失败。')
    } finally {
      isChatHistoryMutating.value = false
    }
  }

  async function deleteHistorySession(sessionId: string) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    const session = knowledgeChatSessions.value.find(item => item.id === sessionId)
    if (!knowledgeBaseId || !session || isChatHistoryMutating.value) return
    if (!(await confirmAction({
      title: '删除对话',
      message: `确定删除“${session.title}”及其全部消息吗？此操作不可恢复。`,
      confirmText: '删除',
      tone: 'danger'
    }))) return

    isChatHistoryMutating.value = true
    try {
      await deleteKnowledgeChatSessionApi(knowledgeBaseId, sessionId)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      knowledgeChatSessions.value = knowledgeChatSessions.value.filter(item => item.id !== sessionId)
      await selectAvailableSessionAfterDelete([sessionId])
      showToast('对话已删除。')
    } catch (error) {
      if (knowledgeBaseId === activeKnowledgeBaseId.value)
        showToast(error instanceof Error ? error.message : '删除对话失败。')
    } finally {
      isChatHistoryMutating.value = false
    }
  }

  async function deleteSelectedHistorySessions(sessionIds: string[]) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    const selectedIds = [...new Set(sessionIds)].filter(id => knowledgeChatSessions.value.some(session => session.id === id))
    if (!knowledgeBaseId || selectedIds.length === 0 || isChatHistoryMutating.value) return
    if (!(await confirmAction({
      title: '批量删除对话',
      message: `确定删除选中的 ${selectedIds.length} 条对话及其全部消息吗？此操作不可恢复。`,
      confirmText: '删除',
      tone: 'danger'
    }))) return

    isChatHistoryMutating.value = true
    try {
      const deletedCount = await deleteKnowledgeChatSessions(knowledgeBaseId, selectedIds)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      knowledgeChatSessions.value = knowledgeChatSessions.value.filter(session => !selectedIds.includes(session.id))
      await selectAvailableSessionAfterDelete(selectedIds)
      showToast(`已删除 ${deletedCount} 条对话。`)
    } catch (error) {
      if (knowledgeBaseId === activeKnowledgeBaseId.value)
        showToast(error instanceof Error ? error.message : '批量删除对话失败。')
    } finally {
      isChatHistoryMutating.value = false
    }
  }

  async function selectAvailableSessionAfterDelete(deletedIds: string[]) {
    if (!deletedIds.includes(activeKnowledgeChatSessionId.value)) return
    // 只清空当前会话，列表里剩下的条目还要留着选下一个。
    clearActiveSession()
    const nextSession = knowledgeChatSessions.value[0]
    if (nextSession) await openKnowledgeChatSession(nextSession.id)
  }

  async function exportHistorySession(sessionId: string) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    const session = knowledgeChatSessions.value.find(item => item.id === sessionId)
    if (!knowledgeBaseId || !session || isChatHistoryMutating.value) return

    isChatHistoryMutating.value = true
    try {
      const blob = await exportKnowledgeChatSession(knowledgeBaseId, sessionId)
      if (knowledgeBaseId !== activeKnowledgeBaseId.value) return
      downloadBlob(blob, `${sanitizeFileName(session.title, '问答记录')}.md`)
      showToast('对话记录已导出为 Markdown。')
    } catch (error) {
      if (knowledgeBaseId === activeKnowledgeBaseId.value)
        showToast(error instanceof Error ? error.message : '导出对话失败。')
    } finally {
      isChatHistoryMutating.value = false
    }
  }

  /**
   * 把一轮问答存成笔记：正文写问题与回答，引用资料写进 sources 字段。
   * 这样笔记本身就能定位到“哪句话出自哪份资料的哪一段”，不是一份孤立摘要。
   */
  async function saveAssistantNoteHandler(message: AssistantMessage) {
    const knowledgeBaseId = activeKnowledgeBaseId.value
    if (!knowledgeBaseId) {
      showToast('请先选择一个知识库。')
      return
    }

    const index = chatMessages.value.findIndex(item => item.id === message.id)
    let question = ''
    for (let cursor = index - 1; cursor >= 0; cursor -= 1) {
      const candidate = chatMessages.value[cursor]
      if (candidate && candidate.role === 'user') {
        question = candidate.text
        break
      }
    }

    const citations = message.citations ?? []
    const sources: NoteSourceRecord[] = citations.map(citation => ({
      documentId: citation.documentId,
      fileName: citation.fileName,
      chunkIndex: citation.chunkIndex ?? -1,
      similarity: citation.similarity ?? 0,
      snippet: citation.snippet ?? null,
    }))

    const lines: string[] = []
    if (question) lines.push('## 问题', '', question, '')
    lines.push('## 回答', '', message.text.trim(), '')
    if (sources.length) {
      lines.push('## 引用资料', '')
      sources.forEach((source, sourceIndex) => {
        const location = source.chunkIndex >= 0 ? `（第 ${source.chunkIndex + 1} 段）` : ''
        const score = source.similarity > 0 ? ` · 相关度 ${Math.round(source.similarity * 100)}%` : ''
        lines.push(`${sourceIndex + 1}. ${source.fileName}${location}${score}`)
      })
      lines.push('')
    }

    const title = (question || message.text).replace(/\s+/g, ' ').trim().slice(0, 60) || '问答笔记'
    notes.notesSaving.value = true
    try {
      const note = await createNote(knowledgeBaseId, {
        title,
        content: lines.join('\n'),
        category: '问答笔记',
        color: 'lilac',
        tags: ['问答', ...(citations.length ? ['有引用'] : [])],
        sourceDocumentId: sources[0]?.documentId ?? null,
        sources,
        sourceSessionId: activeKnowledgeChatSessionId.value || null,
      })
      if (knowledgeBaseId === activeKnowledgeBaseId.value) notes.prependNote(note)
      showToast(citations.length ? `已存为笔记，附带 ${citations.length} 条引用。` : '已存为笔记。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '保存笔记失败。')
    } finally {
      notes.notesSaving.value = false
    }
  }

  // 切库：中断在途流并清空会话区，再按新库重新拉会话列表。
  options.knowledgeBases.onKnowledgeBaseChange(async (knowledgeBaseId) => {
    resetChatState()
    await loadKnowledgeChatSessions(knowledgeBaseId)
  })

  return {
    chatMessages,
    knowledgeChatSessions,
    activeKnowledgeChatSessionId,
    isChatSessionListLoading,
    isChatHistoryLoading,
    isChatHistoryMutating,
    isChatBusy,
    chatAbortController,
    loadKnowledgeChatSessions,
    openKnowledgeChatSession,
    sendMessage,
    stopChat,
    startNewChat,
    selectKnowledgeChatSession,
    renameHistorySession,
    deleteHistorySession,
    deleteSelectedHistorySessions,
    exportHistorySession,
    saveAssistantNoteHandler,
  }
}
