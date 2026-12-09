<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ArrowDown, BookOpen, Check, CornerDownLeft, Download, FileText, FolderOpen, Globe, MessageCircle, MoreHorizontal, NotebookPen, Pencil, Play, Plus, Send, Sparkles, Square, Trash2, UserRound, Wrench } from 'lucide-vue-next'
import type { ChatToolOptions, KnowledgeChatSession } from '../services/api'
import type { AssistantMessage } from '../types'

const props = defineProps<{
  messages: AssistantMessage[]
  busy: boolean
  apiOnline: boolean
  sessions: KnowledgeChatSession[]
  activeSessionId: string
  /** 侧栏「问答历史」列表的一次性加载，只影响侧栏。 */
  sessionsLoading: boolean
  /** 打开某段历史对话时的消息加载，只影响聊天区，侧栏保持可点。 */
  historyLoading: boolean
  /** 单轮工具开关，由 App 统一持久化。 */
  toolOptions: Required<ChatToolOptions>
  /** 全局总闸（Agent:EnableToolCalling）关闭时，工具开关不可用。 */
  toolsAvailable: boolean
  /** 正在流式生成，且服务端支持中止。 */
  canStop?: boolean
}>()
const emit = defineEmits<{
  send: [message: string]
  /** 用户点了「停止生成」；App 中止请求后不落库。 */
  stop: []
  newChat: []
  selectSession: [sessionId: string]
  renameSession: [sessionId: string]
  deleteSession: [sessionId: string]
  deleteSessions: [sessionIds: string[]]
  exportSession: [sessionId: string]
  saveAsNote: [message: AssistantMessage]
  playMedia: [payload: { documentId: string; fileName: string; seconds: number }]
  'update:toolOptions': [options: Required<ChatToolOptions>]
}>()
const draft = ref('')
const scrollAnchor = ref<HTMLElement | null>(null)
const isManagingSessions = ref(false)
const selectedSessionIds = ref<string[]>([])
const openSessionMenuId = ref('')
/** 菜单向下展开会被列表的 overflow 裁掉时改为向上展开（见 toggleSessionMenu）。 */
const openSessionMenuUp = ref(false)
const allSessionsSelected = computed(() => props.sessions.length > 0 && selectedSessionIds.value.length === props.sessions.length)

function submit() {
  const value = draft.value.trim()
  if (!value || props.busy || props.sessionsLoading) return
  emit('send', value)
  draft.value = ''
}

function usePrompt(prompt: string) {
  draft.value = prompt
}

// 切换会话时用瞬时定位：平滑滚动会把「旧内容 → 新内容」演成一段长距离滑动，
// 视觉上同样像闪烁。只有追加新消息时才平滑滚到底部。
watch(() => props.activeSessionId, async () => {
  await nextTick()
  scrollAnchor.value?.scrollIntoView({ block: 'end' })
})

watch(() => props.messages.length, async () => {
  await nextTick()
  scrollAnchor.value?.scrollIntoView({ behavior: 'smooth', block: 'end' })
})

watch(() => props.sessions.map(session => session.id), sessionIds => {
  selectedSessionIds.value = selectedSessionIds.value.filter(sessionId => sessionIds.includes(sessionId))
  if (!sessionIds.includes(openSessionMenuId.value)) openSessionMenuId.value = ''
})

function sessionTime(value: string) {
  return new Intl.DateTimeFormat('zh-CN', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' }).format(new Date(value))
}

function toggleSessionManagement() {
  isManagingSessions.value = !isManagingSessions.value
  selectedSessionIds.value = []
  openSessionMenuId.value = ''
}

function toggleSessionSelection(sessionId: string) {
  selectedSessionIds.value = selectedSessionIds.value.includes(sessionId)
    ? selectedSessionIds.value.filter(id => id !== sessionId)
    : [...selectedSessionIds.value, sessionId]
}

function toggleAllSessions() {
  selectedSessionIds.value = allSessionsSelected.value ? [] : props.sessions.map(session => session.id)
}

function selectSession(sessionId: string) {
  if (isManagingSessions.value) {
    toggleSessionSelection(sessionId)
    return
  }
  emit('selectSession', sessionId)
}

function toggleSessionMenu(sessionId: string, event: MouseEvent) {
  if (openSessionMenuId.value === sessionId) {
    openSessionMenuId.value = ''
    return
  }
  openSessionMenuId.value = sessionId
  openSessionMenuUp.value = false

  // 会话列表是 overflow:auto，菜单绝对定位在行内会被裁掉。
  // 下方剩余空间放不下一整个菜单时向上展开——按实际几何位置算，别猜行号。
  void nextTick(() => {
    const trigger = event.currentTarget as HTMLElement | null
    const list = trigger?.closest('.assistant-session-list')
    if (!trigger || !list) return
    openSessionMenuUp.value = list.getBoundingClientRect().bottom - trigger.getBoundingClientRect().bottom < 132
  })
}

/** 点菜单外部关掉菜单；点在菜单/触发按钮内部时不动（由它们自己处理）。 */
function closeSessionMenuOnOutsideClick(event: MouseEvent) {
  if (!openSessionMenuId.value) return
  const target = event.target as HTMLElement | null
  if (target?.closest('.assistant-session-actions')) return
  openSessionMenuId.value = ''
}

onMounted(() => document.addEventListener('click', closeSessionMenuOnOutsideClick))
onBeforeUnmount(() => document.removeEventListener('click', closeSessionMenuOnOutsideClick))

function requestSessionAction(action: 'rename' | 'delete' | 'export', sessionId: string) {
  openSessionMenuId.value = ''
  if (action === 'rename') emit('renameSession', sessionId)
  else if (action === 'delete') emit('deleteSession', sessionId)
  else emit('exportSession', sessionId)
}

function deleteSelectedSessions() {
  emit('deleteSessions', [...selectedSessionIds.value])
}

// 联网搜索工具名通常包含 web/search，用于在工具调用链上高亮。
function isWebSearchTool(name: string) {
  const normalized = name.toLowerCase()
  return normalized.includes('web') || normalized.includes('internet')
}

function hasWebSearchCall(calls: AssistantMessage['toolCalls']) {
  return (calls ?? []).some(call => isWebSearchTool(call.name))
}

// ---- 引用元数据 ----

type ChatCitation = NonNullable<AssistantMessage['citations']>[number]

/** 相似度按百分比展示；旧数据或异常值直接不显示，避免出现 NaN%。 */
function citationScore(similarity?: number) {
  if (typeof similarity !== 'number' || !Number.isFinite(similarity)) return ''
  return `${Math.round(Math.max(0, Math.min(1, similarity)) * 100)}%`
}

/** 排名优先用后端写入的 rank，旧数据缺失时退化为列表顺序。 */
function citationRank(citation: ChatCitation, index: number) {
  return citation.rank && citation.rank > 0 ? citation.rank : index + 1
}

/** 悬浮提示：文件名 + 切片序号 + 相关度 + 文本片段，用于快速核对答案依据。 */
function citationTooltip(citation: ChatCitation) {
  const parts = [citation.fileName]
  if (typeof citation.chunkIndex === 'number' && citation.chunkIndex >= 0) parts.push(`第 ${citation.chunkIndex + 1} 段`)
  if (hasMediaStart(citation)) parts.push(`从 ${mediaTimeLabel(citation.mediaStartSeconds)} 开始`)
  const score = citationScore(citation.similarity)
  if (score) parts.push(`相似度 ${score}`)
  return citation.snippet ? `${parts.join(' · ')}\n${citation.snippet}` : parts.join(' · ')
}

/**
 * 有没有可跳转的时间点。
 *
 * 必须判 null/undefined 而不是真假值：第一片切片从 `[00:00:00]` 开始，0 是合法时间点，
 * 用 `if (x)` 会把“从片头开始”当成“没有时间点”，整片引用就失去了跳转能力。
 */
function hasMediaStart(citation: ChatCitation): citation is ChatCitation & { mediaStartSeconds: number } {
  return typeof citation.mediaStartSeconds === 'number' && Number.isFinite(citation.mediaStartSeconds)
}

/** 秒数 → mm:ss / h:mm:ss。引用里的时间点是给人看的，不给小数。 */
function mediaTimeLabel(seconds?: number | null) {
  if (typeof seconds !== 'number' || !Number.isFinite(seconds) || seconds < 0) return ''
  const total = Math.floor(seconds)
  const pad = (value: number) => value.toString().padStart(2, '0')
  const hours = Math.floor(total / 3600)
  const minutes = Math.floor((total % 3600) / 60)
  return hours > 0 ? `${hours}:${pad(minutes)}:${pad(total % 60)}` : `${minutes}:${pad(total % 60)}`
}

/** 只有音视频切片才带时间点；普通文档的引用保持纯展示。 */
function openCitation(citation: ChatCitation) {
  if (!hasMediaStart(citation)) return
  emit('playMedia', {
    documentId: citation.documentId,
    fileName: citation.fileName,
    seconds: citation.mediaStartSeconds,
  })
}

// ---- 单轮工具开关 ----

const canUseTools = computed(() => props.toolsAvailable && props.apiOnline)

/** 父组件持有开关状态；这里只负责计算下一状态并通知更新。 */
function patchToolOptions(patch: Partial<ChatToolOptions>) {
  emit('update:toolOptions', { ...props.toolOptions, ...patch })
}

function toggleMaster() {
  if (!canUseTools.value) return
  const next = !props.toolOptions.enableToolCalling
  // 关闭工具时子开关一并置灰；重新开启时恢复为“只查知识库”的保守状态。
  patchToolOptions({ enableToolCalling: next, enableWebSearch: next ? props.toolOptions.enableWebSearch : false })
}

function toggleWebSearch() {
  if (!canUseTools.value || !props.toolOptions.enableToolCalling) return
  patchToolOptions({ enableWebSearch: !props.toolOptions.enableWebSearch })
}

function toggleFileAccess() {
  if (!canUseTools.value || !props.toolOptions.enableToolCalling) return
  patchToolOptions({ enableFileAccess: !props.toolOptions.enableFileAccess })
}

const toolHint = computed(() => {
  if (!props.toolsAvailable) return '服务端已关闭工具调用'
  if (!props.toolOptions.enableToolCalling) return '仅使用知识库资料回答'
  const enabled = [
    props.toolOptions.enableWebSearch ? '联网搜索' : '',
    props.toolOptions.enableFileAccess ? '本地文件' : '',
  ].filter(Boolean)
  return enabled.length ? `可调用：知识库 + ${enabled.join(' + ')}` : '可调用：知识库检索'
})

// ---- 存为笔记 ----

/** 只有已给出回答的消息才能存为笔记；空回答或还在流式输出时按钮不可用。 */
function canSaveAsNote(message: AssistantMessage) {
  return message.role === 'assistant' && !!message.text.trim() && !props.busy
}
</script>

<template>
  <section class="assistant-page">
    <header class="assistant-header"><div><div class="eyebrow"><span class="eyebrow-line"></span> YOUR LEARNING COPILOT</div><h1>AI 知识问答</h1><p class="welcome-copy">向你的学习搭子提问，探索资料里的新连接。</p></div><button class="button button-soft" :disabled="busy || sessionsLoading" @click="emit('newChat')"><Plus :size="16" /> 新对话</button></header>
    <div class="assistant-status"><span class="connection-dot" :class="{ online: apiOnline }"></span>{{ apiOnline ? '知识库与模型服务已连接' : '等待连接 API / PostgreSQL' }}<span class="status-divider"></span><BookOpen :size="14" /> 基于资料检索并附带引用</div>
    <div class="assistant-workspace">
      <aside class="assistant-session-list">
        <div class="assistant-session-heading">
          <strong>问答历史<span v-if="sessions.length" class="session-count"> · {{ sessions.length }}</span></strong>
          <div class="assistant-session-controls">
            <button v-if="sessions.length > 0" class="session-manage-button" :disabled="busy || sessionsLoading" :aria-pressed="isManagingSessions" @click="toggleSessionManagement">{{ isManagingSessions ? '完成' : '管理' }}</button>
            <button class="tiny-icon-button" aria-label="新建对话" :disabled="busy || sessionsLoading" @click="emit('newChat')"><Plus :size="16" /></button>
          </div>
        </div>
        <div v-if="isManagingSessions" class="assistant-session-bulk-toolbar">
          <button type="button" @click="toggleAllSessions">{{ allSessionsSelected ? '取消全选' : '全选' }}</button>
          <span>已选 {{ selectedSessionIds.length }} / {{ sessions.length }}</span>
          <button type="button" class="session-delete-selected" :disabled="selectedSessionIds.length === 0 || busy" @click="deleteSelectedSessions">删除所选</button>
        </div>
        <div v-if="sessionsLoading" class="assistant-session-empty">正在读取对话…</div>
        <div v-for="session in sessions" :key="session.id" class="assistant-session-row" :class="{ selected: activeSessionId === session.id }">
          <label v-if="isManagingSessions" class="assistant-session-select">
            <input type="checkbox" :checked="selectedSessionIds.includes(session.id)" :aria-label="`选择对话：${session.title}`" @change="toggleSessionSelection(session.id)" />
          </label>
          <button class="assistant-session-item" :class="{ selected: activeSessionId === session.id }" :disabled="busy || sessionsLoading" @click="selectSession(session.id)">
            <span><MessageCircle :size="14" /><strong>{{ session.title }}</strong></span><small>{{ sessionTime(session.updatedAt) }}</small>
          </button>
          <div v-if="!isManagingSessions" class="assistant-session-actions">
            <button class="tiny-icon-button session-more-button" :aria-label="`更多操作：${session.title}`" :aria-expanded="openSessionMenuId === session.id" :disabled="busy || sessionsLoading" @click.stop="toggleSessionMenu(session.id, $event)"><MoreHorizontal :size="14" /></button>
            <div v-if="openSessionMenuId === session.id" class="assistant-session-menu" :class="{ up: openSessionMenuUp }" role="menu">
              <button type="button" role="menuitem" @click="requestSessionAction('rename', session.id)"><Pencil :size="12" /> 重命名</button>
              <button type="button" role="menuitem" @click="requestSessionAction('export', session.id)"><Download :size="12" /> 导出为 Markdown</button>
              <button type="button" role="menuitem" class="session-menu-danger" @click="requestSessionAction('delete', session.id)"><Trash2 :size="12" /> 删除</button>
            </div>
          </div>
        </div>
        <div v-if="!sessionsLoading && sessions.length === 0" class="assistant-session-empty">还没有历史对话，点击“新对话”开始。</div>
      </aside>
      <div class="assistant-chat-column">
        <div class="chat-stage">
          <!-- 首次打开一段还没到手的对话：给骨架屏，而不是先闪一下欢迎页。 -->
          <div v-if="historyLoading && messages.length === 0" class="chat-history-skeleton" aria-live="polite">
            <div class="history-skeleton-line"><span></span><span></span><span></span></div>
            <p>正在加载这段对话…</p>
          </div>
          <div v-else-if="messages.length === 0" class="chat-welcome">
            <div class="chat-orb"><Sparkles :size="24" /></div><div class="chat-welcome-kicker">LEARN SOMETHING NEW</div><h2>今天想弄懂什么？</h2><p>我可以陪你梳理概念、总结思路，或把一个问题拆开来看。</p>
            <div class="prompt-grid"><button @click="usePrompt('帮我用简单的例子解释一个复杂概念')"><span class="prompt-icon prompt-lilac"><Sparkles :size="16" /></span><span><strong>拆解复杂概念</strong><small>用例子讲清一个难点</small></span><CornerDownLeft :size="14" /></button><button @click="usePrompt('帮我设计一个本周的学习计划')"><span class="prompt-icon prompt-mint"><Check :size="16" /></span><span><strong>制定学习计划</strong><small>让目标变成可执行步骤</small></span><CornerDownLeft :size="14" /></button><button @click="usePrompt('帮我总结这段时间学习的重点')"><span class="prompt-icon prompt-peach"><FileText :size="16" /></span><span><strong>回顾学习重点</strong><small>把零散收获串联起来</small></span><CornerDownLeft :size="14" /></button></div>
          </div>
          <div v-else class="chat-messages">
            <div v-for="message in messages" :key="message.id" class="chat-message" :class="`message-${message.role}`"><div class="message-avatar"><Sparkles v-if="message.role === 'assistant'" :size="16" /><UserRound v-else :size="16" /></div><div class="message-content"><div class="message-meta"><strong>{{ message.role === 'assistant' ? '知间 AI' : '我' }}</strong><span>{{ message.time }}</span></div><p>{{ message.text }}</p><div v-if="message.toolCalls?.length" class="tool-trace-list"><span class="tool-trace-title"><Wrench :size="12" /> 工具调用</span><span v-if="hasWebSearchCall(message.toolCalls) && message.toolCalls?.some(call => isWebSearchTool(call.name) && call.succeeded)" class="tool-trace-web"><Globe :size="11" /> 已联网搜索</span><span v-for="(call, index) in message.toolCalls" :key="index" class="tool-trace-chip" :class="{ 'tool-trace-failed': !call.succeeded, 'tool-trace-web-chip': isWebSearchTool(call.name) }" :title="call.resultPreview"><Globe v-if="isWebSearchTool(call.name)" :size="10" />{{ call.name }} · {{ call.elapsedMilliseconds }}ms</span></div><div v-if="message.citations?.length" class="citation-list"><BookOpen :size="13" /><span class="citation-title">引用资料</span><span v-for="(citation, index) in message.citations" :key="`${citation.documentId}-${citation.chunkId ?? index}`" class="citation-chip" :class="{ 'citation-chip-playable': hasMediaStart(citation) }" :title="citationTooltip(citation)" @click="openCitation(citation)"><span class="citation-rank">{{ citationRank(citation, index) }}</span><span class="citation-name">{{ citation.fileName }}</span><span v-if="hasMediaStart(citation)" class="citation-time"><Play :size="8" />{{ mediaTimeLabel(citation.mediaStartSeconds) }}</span><span v-if="citationScore(citation.similarity)" class="citation-score">{{ citationScore(citation.similarity) }}</span></span></div><div v-if="message.retrieval?.warning || message.retrieval?.legacyIndex" class="citation-warning"><BookOpen :size="12" />{{ message.retrieval.warning || '本次检索使用旧版索引，结果可能不稳定。' }}</div><div v-if="message.role === 'assistant'" class="message-actions"><button type="button" class="message-action" :disabled="!canSaveAsNote(message)" title="把这一轮问答（含引用资料）存成学习笔记" @click="emit('saveAsNote', message)"><NotebookPen :size="12" /> 存为笔记</button></div></div></div>
            <div v-if="busy" class="chat-message message-assistant"><div class="message-avatar"><Sparkles :size="16" /></div><div class="typing-indicator"><i></i><i></i><i></i></div></div>
            <div ref="scrollAnchor"></div>
          </div>
          <!-- 已有内容时切换会话：保留旧消息并盖一层薄遮罩，避免整块内容被清空再填回来。 -->
          <Transition name="history-scrim">
            <div v-if="historyLoading && messages.length > 0" class="chat-history-scrim" aria-live="polite">
              <span class="history-spinner"></span>正在加载这段对话…
            </div>
          </Transition>
        </div>
        <div class="chat-composer-wrap"><div class="chat-composer"><div class="composer-tools"><button type="button" class="composer-tool" :class="{ on: toolOptions.enableToolCalling && toolsAvailable, muted: !toolsAvailable }" :disabled="!canUseTools" :title="toolsAvailable ? '允许模型调用工具；关闭后只使用知识库资料回答' : '服务端已关闭工具调用'" @click="toggleMaster"><Wrench :size="12" /> 工具</button><button type="button" class="composer-tool" :class="{ on: toolOptions.enableToolCalling && toolOptions.enableWebSearch, muted: !toolOptions.enableToolCalling || !toolsAvailable }" :disabled="!canUseTools || !toolOptions.enableToolCalling" title="允许模型联网搜索知识库以外的实时信息" @click="toggleWebSearch"><Globe :size="12" /> 联网搜索</button><button type="button" class="composer-tool" :class="{ on: toolOptions.enableToolCalling && toolOptions.enableFileAccess, muted: !toolOptions.enableToolCalling || !toolsAvailable }" :disabled="!canUseTools || !toolOptions.enableToolCalling" title="允许模型查看授权目录、工作目录与资料原文" @click="toggleFileAccess"><FolderOpen :size="12" /> 本地文件</button><span class="composer-tool-hint">{{ toolHint }}</span></div><textarea v-model="draft" rows="1" placeholder="输入你的问题，按 Enter 发送" @keydown.enter.exact.prevent="submit"></textarea><div class="composer-bottom"><span class="composer-hint"><span><BookOpen :size="13" /> {{ toolOptions.enableToolCalling ? '工具增强问答' : '知识库问答' }}</span><span><ArrowDown :size="13" /> Enter 发送</span></span><button v-if="busy && canStop" class="send-button send-button-stop" aria-label="停止生成" title="停止生成" @click="emit('stop')"><Square :size="14" /></button><button v-else class="send-button" :disabled="!draft.trim() || busy || sessionsLoading" aria-label="发送" @click="submit"><Send :size="17" /></button></div></div><p class="assistant-disclaimer">回答优先基于已处理资料；开启工具后模型可检索知识库以外的信息，AI 生成内容可能不准确，请核对引用来源。</p></div>
      </div>
    </div>
  </section>
</template>

<style scoped>
.assistant-workspace { min-height: 0; flex: 1; display: grid; grid-template-columns: 205px minmax(0, 1fr); gap: 16px; margin-top: 12px; }
.assistant-session-list { min-width: 0; max-height: calc(100vh - 250px); display: flex; flex-direction: column; gap: 5px; padding: 12px; overflow-y: auto; border: 1px solid #e8ede8; border-radius: 12px; background: #fff; }
.assistant-session-heading { display: flex; align-items: center; justify-content: space-between; margin-bottom: 3px; color: #536258; font-size: 10px; }
.assistant-session-heading .session-count { color: #a4aea6; font-weight: 400; }
.assistant-session-controls { display: flex; align-items: center; gap: 4px; }
.session-manage-button { padding: 4px 6px; border: 0; border-radius: 5px; color: #718078; background: transparent; font-size: 9px; }
.session-manage-button:hover:not(:disabled) { color: #397c65; background: #edf5ee; }
.assistant-session-bulk-toolbar { display: flex; align-items: center; gap: 5px; padding: 5px 2px; color: #89958d; font-size: 8px; }
.assistant-session-bulk-toolbar button { padding: 3px 5px; border: 0; border-radius: 5px; color: #397c65; background: #edf5ee; font-size: inherit; }
.assistant-session-bulk-toolbar .session-delete-selected { margin-left: auto; color: #a54848; background: #f9eded; }
.assistant-session-bulk-toolbar button:disabled { opacity: .45; }
.assistant-session-row { position: relative; min-width: 0; display: flex; align-items: center; gap: 2px; border-radius: 8px; }
.assistant-session-row.selected { color: #397c65; background: #edf5ee; }
.assistant-session-select { flex: none; display: flex; align-items: center; padding-left: 7px; }
.assistant-session-select input { width: 13px; height: 13px; accent-color: #397c65; }
/* flex: 1 是必须的：行里现在多了「⋯」按钮，item 不撑满就会把标题挤成一条细缝。 */
.assistant-session-item { min-width: 0; flex: 1 1 auto; display: flex; flex-direction: column; gap: 5px; padding: 8px; border: 0; border-radius: 8px; color: #75817b; background: transparent; text-align: left; }
.assistant-session-item:hover:not(:disabled), .assistant-session-row.selected .assistant-session-item { color: #397c65; }
.assistant-session-item > span { min-width: 0; display: flex; align-items: center; gap: 7px; }
.assistant-session-item strong { overflow: hidden; color: inherit; font-size: 9px; font-weight: 500; text-overflow: ellipsis; white-space: nowrap; }
.assistant-session-item small { padding-left: 21px; color: #a4aea6; font-size: 8px; }
.assistant-session-actions { position: relative; flex: none; display: flex; align-items: center; padding-right: 3px; }
/* 平时把「⋯」藏起来，否则一列小按钮比标题更抢眼；hover / 键盘聚焦 / 菜单打开时常驻。 */
.assistant-session-actions .session-more-button { opacity: 0; transition: opacity .14s; }
.assistant-session-row:hover .assistant-session-actions .session-more-button,
.assistant-session-row.selected .assistant-session-actions .session-more-button,
.assistant-session-actions .session-more-button:focus-visible,
.assistant-session-actions .session-more-button[aria-expanded='true'] { opacity: 1; }
@media (hover: none) { .assistant-session-actions .session-more-button { opacity: 1; } }
.assistant-session-menu { position: absolute; z-index: 5; top: calc(100% - 3px); right: 2px; min-width: 126px; display: flex; flex-direction: column; gap: 2px; padding: 5px; border: 1px solid #e8ede8; border-radius: 8px; background: #fff; box-shadow: 0 8px 24px #304a3a1a; }
/* 名单末尾几行的菜单向下展开会被列表的 overflow:auto 裁掉，改为向上展开（角度由 JS 测出来）。 */
.assistant-session-menu.up { top: auto; bottom: calc(100% - 3px); }
.assistant-session-menu button { display: flex; align-items: center; gap: 7px; padding: 7px; border: 0; border-radius: 5px; color: #536258; background: transparent; text-align: left; white-space: nowrap; font-size: 9px; }
.assistant-session-menu button:hover { color: #397c65; background: #edf5ee; }
.assistant-session-menu .session-menu-danger { color: #a54848; }
.assistant-session-menu .session-menu-danger:hover { background: #f9eded; }
.assistant-session-empty { padding: 8px 3px; color: #9aa59e; font-size: 9px; line-height: 1.6; }
.assistant-chat-column { min-width: 0; min-height: 0; display: flex; flex-direction: column; }
.assistant-chat-column .chat-stage { position: relative; min-height: 0; flex: 1; }
/* 切换历史对话的加载态：不清空消息，只用遮罩/骨架，避免整屏闪一下。 */
.chat-history-scrim { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; gap: 7px; border-radius: 10px; color: #6f8378; background: #fbfdfbd9; font-size: 9px; pointer-events: none; }
.history-spinner { width: 11px; height: 11px; border: 1.5px solid #cfe0d3; border-top-color: #4b8a67; border-radius: 50%; animation: history-spin .7s linear infinite; }
@keyframes history-spin { to { transform: rotate(360deg); } }
.history-scrim-enter-active, .history-scrim-leave-active { transition: opacity .16s; }
.history-scrim-enter-from, .history-scrim-leave-to { opacity: 0; }
.chat-history-skeleton { width: min(100%, 520px); display: flex; flex-direction: column; align-items: center; gap: 12px; padding: 20px 0; }
.history-skeleton-line { width: 100%; display: flex; flex-direction: column; gap: 10px; }
.history-skeleton-line span { height: 11px; border-radius: 6px; background: linear-gradient(90deg, #f1f5f1 25%, #e8efe9 37%, #f1f5f1 63%); background-size: 400% 100%; animation: history-shimmer 1.4s ease-in-out infinite; }
.history-skeleton-line span:nth-child(1) { width: 62%; }
.history-skeleton-line span:nth-child(2) { width: 92%; }
.history-skeleton-line span:nth-child(3) { width: 78%; }
@keyframes history-shimmer { from { background-position: 100% 0; } to { background-position: 0 0; } }
.chat-history-skeleton p { margin: 4px 0 0; color: #a3ada6; font-size: 9px; }
@media (prefers-reduced-motion: reduce) { .history-spinner, .history-skeleton-line span { animation: none; } }
.assistant-chat-column .chat-messages { width: 100%; max-height: 55vh; }
.composer-tools { display: flex; align-items: center; flex-wrap: wrap; gap: 5px; margin-bottom: 7px; }
.composer-tool { display: inline-flex; align-items: center; gap: 4px; padding: 3px 7px; border: 1px solid #e3eae4; border-radius: 999px; color: #85938b; background: #fbfcfb; font-size: 9px; line-height: 1.4; cursor: pointer; transition: color .15s, border-color .15s, background .15s; }
.composer-tool:hover:not(:disabled) { color: #397c65; border-color: #bcd6c4; background: #f2f8f3; }
.composer-tool.on { color: #2f7357; border-color: #a8cdb5; background: #e9f4ec; font-weight: 600; }
.composer-tool.muted { opacity: .5; }
.composer-tool:disabled { cursor: not-allowed; }
.composer-tool-hint { margin-left: auto; color: #9aa59e; font-size: 8px; }
.message-actions { display: flex; align-items: center; gap: 6px; margin-top: 7px; }
.message-action {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 3px 8px;
  border: 1px solid #e3eae4;
  border-radius: 999px;
  color: #85938b;
  background: #fbfcfb;
  font-size: 9px;
  line-height: 1.4;
  cursor: pointer;
  transition: color .15s, border-color .15s, background .15s;
}
.message-action:hover:not(:disabled) { color: #397c65; border-color: #bcd6c4; background: #f2f8f3; }
.message-action:disabled { opacity: .45; cursor: not-allowed; }

@media (max-width: 700px) {
  .assistant-workspace { grid-template-columns: minmax(0, 1fr); gap: 10px; }
  .assistant-session-list { max-height: 150px; }
  .assistant-chat-column { min-height: 48vh; }
}
</style>
