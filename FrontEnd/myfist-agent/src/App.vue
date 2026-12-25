<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { Bell, CircleHelp, LogOut, Search, Sparkles, X } from 'lucide-vue-next'
import { getAppSettings, saveAppSettings, webLogout } from './services/api'
import type { AppSettings, SaveSettingsPayload } from './services/api'
import { confirmAction } from './services/dialog'
import { adminNickname, authNotice, authPhase, webSessionActive } from './services/authState'
import AssistantView from './components/AssistantView.vue'
import AvatarView from './components/AvatarView.vue'
import CompanionView from './components/CompanionView.vue'
import JobsView from './components/JobsView.vue'
import LibraryView from './components/LibraryView.vue'
import NotesView from './components/NotesView.vue'
import GraphView from './components/GraphView.vue'
import OverviewView from './components/OverviewView.vue'
import McpClientsView from './components/McpClientsView.vue'
import PluginsView from './components/PluginsView.vue'
import SearchOverlay from './components/SearchOverlay.vue'
import SettingsView from './components/SettingsView.vue'
import SidebarNav from './components/SidebarNav.vue'
import TodosView from './components/TodosView.vue'
import TopicsView from './components/TopicsView.vue'
import AppDialogHost from './components/AppDialogHost.vue'
import DocumentReaderModal from './components/DocumentReaderModal.vue'
import MediaPlayerModal from './components/MediaPlayerModal.vue'
import type { ViewName } from './types'
import { startHealthPolling, useApiStatus } from './composables/useApiStatus'
import { useChatToolOptions } from './composables/useChatToolOptions'
import { useKnowledgeBases } from './composables/useKnowledgeBases'
import { useKnowledgeChat } from './composables/useKnowledgeChat'
import { useMaterials } from './composables/useMaterials'
import { useNotes } from './composables/useNotes'
import { useSearch } from './composables/useSearch'
import { useStudy } from './composables/useStudy'
import { dismissToast, disposeToast, useToast } from './composables/useToast'

const currentView = ref<ViewName>('overview')
const sidebarOpen = ref(false)
const appSettings = ref<AppSettings | null>(null)
const isSettingsLoading = ref(false)
const isSettingsSaving = ref(false)

const { apiOnline, pendingJobCount } = useApiStatus()
const { toastMessage, showToast } = useToast()
const {
  chatToolOptions,
  chatToolsAvailable,
  updateChatToolOptions,
  inheritChatToolOptions,
  loadChatToolAvailability,
} = useChatToolOptions()

/** 统一的「去资料页」导航：顶栏搜索、专题跳转、导入后引导都走它。 */
function goToMaterials() {
  currentView.value = 'materials'
  sidebarOpen.value = false
}

const knowledgeBaseState = useKnowledgeBases({ navigateToMaterials: goToMaterials })
const {
  knowledgeBases,
  activeKnowledgeBaseId,
  topics,
  activeTopicId,
  knowledgeBaseNameMap,
  loadKnowledgeBases,
  changeKnowledgeBase,
  onKnowledgeBaseImported,
  requestCreateTopic,
  renameTopic,
  removeTopic,
  selectTopic,
  requestNewKnowledgeBase,
  requestDeleteKnowledgeBase,
} = knowledgeBaseState

const materialState = useMaterials(knowledgeBaseState)
const {
  materials,
  readerDocument,
  playingMedia,
  stopPolling,
  receiveFiles,
  retryProcessing,
  deleteMaterial,
  downloadMaterial,
  changeDocumentTopic,
  openReaderById,
  openReaderFromMaterial,
  openCitationMedia,
} = materialState

const noteState = useNotes(knowledgeBaseState)
const {
  notes,
  notesLoading,
  notesSaving,
  loadNotes,
  createNoteHandler,
  updateNoteHandler,
  deleteNoteHandler,
  pinNoteHandler,
  exportNotesHandler,
  saveExcerptNote,
} = noteState

const chatState = useKnowledgeChat({
  knowledgeBases: knowledgeBaseState,
  chatToolOptions,
  notes: noteState,
})
const {
  chatMessages,
  knowledgeChatSessions,
  activeKnowledgeChatSessionId,
  isChatSessionListLoading,
  isChatHistoryLoading,
  isChatHistoryMutating,
  isChatBusy,
  chatAbortController,
  sendMessage,
  stopChat,
  startNewChat,
  selectKnowledgeChatSession,
  renameHistorySession,
  deleteHistorySession,
  deleteSelectedHistorySessions,
  exportHistorySession,
  saveAssistantNoteHandler,
} = chatState

const {
  searchQuery,
  isSearchOpen,
  semanticResults,
  isSemanticLoading,
  openSearch,
  closeSearch,
  submitSearch,
  disposeSearch,
} = useSearch({
  activeKnowledgeBaseId,
  apiOnline,
  isSidebarOpen: () => sidebarOpen.value,
  goToMaterials,
})

const { studySummary, loadStudySummary, recordCheckin } = useStudy()

const pageTitle = computed(() => ({ overview: '总览', materials: '我的资料', notes: '学习笔记', graph: '知识图谱', assistant: 'AI 知识问答', companions: 'AI 伴侣', avatar: '我的分身', topics: '我的专题', todos: '待办提醒', jobs: '任务中心', plugins: '插件', mcp: '接入的 AI 工具', settings: '设置' })[currentView.value])
const displayName = computed(() => {
  const configured = appSettings.value?.preferences.displayName?.trim()
  // 网页端注册的管理员昵称作为默认显示名；用户在设置页改成其它名称后以设置为准。
  if (configured && configured !== 'Lin') return configured
  return adminNickname.value || configured || 'Lin'
})
const dailyGoalMinutes = computed(() => appSettings.value?.preferences.dailyGoalMinutes ?? 60)

let stopHealthPolling: (() => void) | undefined
/** 首屏知识库列表是否已成功读到；失败时留给恢复在线的补拉。 */
let knowledgeBasesLoaded = false

/** 读一次知识库列表并记录成败。 */
async function loadKnowledgeBasesOnce() {
  knowledgeBasesLoaded = await loadKnowledgeBases()
}
/**
 * 托盘/通知卡片把窗口叫起来时会带一个视图名（目前只有 'todos'）。
 * 拿不到 desktopHost（浏览器里）或它没提供 onNavigate 时什么都不做。
 */
let unsubscribeDesktopNavigate: (() => void) | undefined

onMounted(() => {
  stopHealthPolling = startHealthPolling()
  void loadKnowledgeBasesOnce()
  void loadAppSettings()
  void loadStudySummary()
  void loadChatToolAvailability()
  window.addEventListener('keydown', handleGlobalKeydown)

  const host = (window as unknown as { desktopHost?: { onNavigate?: (cb: (view: string) => void) => () => void } }).desktopHost
  if (host?.onNavigate) {
    unsubscribeDesktopNavigate = host.onNavigate((view) => {
      // 主进程只发已知视图名；未知值忽略，不把界面打到空白页。
      if (view === 'todos') navigate('todos')
    })
  }
})

onBeforeUnmount(() => {
  stopHealthPolling?.()
  unsubscribeDesktopNavigate?.()
  disposeToast()
  disposeSearch()
  stopPolling()
  window.removeEventListener('keydown', handleGlobalKeydown)
})

/**
 * 恢复在线后补拉首屏数据。
 *
 * 桌面壳冷启动时 sidecar 可能比界面晚十几秒就绪，onMounted 那批请求会整批失败，
 * 界面却停在「0 个知识库」的空状态。健康轮询一报在线，这里按需补齐，避免用户
 * 误以为本地数据被清掉了。
 */
watch(apiOnline, (online) => {
  // 知识库列表读到了就说明首屏那批请求是通的，无须重复拉；只在整批失败时补一次。
  if (!online || knowledgeBasesLoaded) return
  void loadKnowledgeBasesOnce()
  if (!appSettings.value) void loadAppSettings()
  if (!studySummary.value) void loadStudySummary()
})

function handleGlobalKeydown(event: KeyboardEvent) {
  if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
    event.preventDefault()
    openSearch()
  }
}

function navigate(view: ViewName) {
  currentView.value = view
  sidebarOpen.value = false
  searchQuery.value = ''
}

function onJobCounts(count: number) {
  pendingJobCount.value = count
}

async function loadAppSettings() {
  isSettingsLoading.value = true
  try {
    appSettings.value = await getAppSettings()
    inheritChatToolOptions(appSettings.value?.agent)
  } catch {
    // API 未连接时保持空状态，由设置页面提示。
  } finally {
    isSettingsLoading.value = false
  }
}

async function saveSettings(payload: SaveSettingsPayload) {
  if (isSettingsSaving.value) return
  isSettingsSaving.value = true
  try {
    appSettings.value = await saveAppSettings(payload)
    showToast('设置已保存，新的模型配置立即生效。')
  } catch (error) {
    showToast(error instanceof Error ? error.message : '保存设置失败。')
  } finally {
    isSettingsSaving.value = false
  }
}

/** 退出网页登录会话：确认后清理 Cookie 并回到账号密码登录页。 */
async function handleLogout() {
  const confirmed = await confirmAction({
    title: '退出登录',
    message: '退出后需要重新输入管理员账号和密码才能进入。',
    confirmText: '退出登录'
  })
  if (!confirmed) return

  try {
    await webLogout()
  } catch {
    // 服务端会话已失效时也回到登录页，用户重新输入账号密码即可。
  }

  webSessionActive.value = false
  adminNickname.value = null
  authNotice.value = null
  authPhase.value = 'login'
}

/** 阅读器摘录要带上当前文档归属，所以在这里把两处状态接起来。 */
async function saveReaderNote(payload: { title: string; content: string }) {
  const document = readerDocument.value
  await saveExcerptNote(payload, { documentId: document?.id, fileName: document?.fileName ?? document?.title })
}

// API 恢复后把离线期间没加载成功的块补上；已经有数据的部分不重复请求。
watch(apiOnline, (online) => {
  if (!online) return
  if (!appSettings.value) void loadAppSettings()
  if (!studySummary.value) void loadStudySummary()
  if (notes.value.length === 0) void loadNotes()
})
</script>

<template>
  <div class="app-shell" :class="{ 'sidebar-open': sidebarOpen }">
    <button v-if="sidebarOpen" class="mobile-scrim" aria-label="关闭菜单" @click="sidebarOpen = false"></button>
     <SidebarNav
       :active-view="currentView"
       :knowledge-bases="knowledgeBases"
       :active-knowledge-base-id="activeKnowledgeBaseId"
       :topics="topics"
       :active-topic-id="activeTopicId"
       :material-count="materials.length"
       :note-count="notes.length"
       :pending-job-count="pendingJobCount"
       :display-name="displayName"
       @navigate="navigate"
       @select-knowledge-base="changeKnowledgeBase"
       @create-knowledge-base="requestNewKnowledgeBase"
       @delete-knowledge-base="requestDeleteKnowledgeBase"
       @create-topic="requestCreateTopic"
       @select-topic="selectTopic"
       @edit-topics="navigate('topics')"
     />
    <main class="main-shell">
      <header class="topbar">
        <button class="mobile-menu icon-button" aria-label="打开菜单" @click="sidebarOpen = true"><span class="menu-lines"></span></button>
        <div class="breadcrumbs"><span>我的空间</span><span class="crumb-slash">/</span><strong>{{ pageTitle }}</strong></div>
        <div class="topbar-right">
          <label class="global-search" @click="openSearch"><Search :size="16" /><input v-model="searchQuery" placeholder="搜索资料、笔记..." @focus="openSearch" @keydown.enter="submitSearch" /><kbd>Ctrl K</kbd></label>
          <button class="icon-button help-button" aria-label="帮助"><CircleHelp :size="18" /></button>
          <button class="icon-button notification-button" aria-label="通知"><Bell :size="18" /><i></i></button>
          <button v-if="webSessionActive" class="icon-button" aria-label="退出登录" title="退出登录" @click="handleLogout"><LogOut :size="18" /></button>
          <button class="topbar-avatar" aria-label="用户菜单">{{ displayName.slice(0, 1) }}</button>
        </div>
      </header>

      <div class="page-content" :class="{ 'page-content-assistant': currentView === 'assistant' || currentView === 'companions' }">
        <OverviewView v-if="currentView === 'overview'" :materials="materials" :notes="notes" :is-api-online="apiOnline" :study="studySummary" :display-name="displayName" :daily-goal-minutes="dailyGoalMinutes" :active-knowledge-base-id="activeKnowledgeBaseId" @upload="receiveFiles" @navigate="navigate" @search="openSearch" @checkin="recordCheckin" @read="openReaderFromMaterial" />
        <LibraryView v-else-if="currentView === 'materials'" :materials="materials" :query="searchQuery" :topics="topics" :active-topic-id="activeTopicId" @upload="receiveFiles" @retry="retryProcessing" @delete="deleteMaterial" @download="downloadMaterial" @notice="showToast" @select-topic="selectTopic" @assign-topic="changeDocumentTopic" @read="openReaderFromMaterial" />
        <NotesView v-else-if="currentView === 'notes'" :notes="notes" :query="searchQuery" :api-online="apiOnline" :busy="notesSaving" :loading="notesLoading" :active-knowledge-base-id="activeKnowledgeBaseId" :topics="topics" @create="createNoteHandler" @update="updateNoteHandler" @delete="deleteNoteHandler" @pin="pinNoteHandler" @export-notes="exportNotesHandler" @read-source="openReaderById" @notice="showToast" />
        <GraphView v-else-if="currentView === 'graph'" :active-knowledge-base-id="activeKnowledgeBaseId" :is-api-online="apiOnline" @notice="showToast" />
        <TopicsView v-else-if="currentView === 'topics'" :topics="topics" :materials="materials" :api-online="apiOnline" :active-topic-id="activeTopicId" @create="requestCreateTopic" @rename="renameTopic" @delete="removeTopic" @open="selectTopic" />
        <SettingsView v-else-if="currentView === 'settings'" :settings="appSettings" :api-online="apiOnline" :busy="isSettingsSaving" :loading="isSettingsLoading" :knowledge-base-names="knowledgeBaseNameMap" :knowledge-bases="knowledgeBases" :active-knowledge-base-id="activeKnowledgeBaseId" @save="saveSettings" @reload="loadAppSettings" @imported="onKnowledgeBaseImported" @navigate="navigate" />
        <AssistantView v-else-if="currentView === 'assistant'" :messages="chatMessages" :busy="isChatBusy || isChatHistoryMutating" :can-stop="chatAbortController !== null" :api-online="apiOnline" :sessions="knowledgeChatSessions" :active-session-id="activeKnowledgeChatSessionId" :sessions-loading="isChatSessionListLoading" :history-loading="isChatHistoryLoading" :tool-options="chatToolOptions" :tools-available="chatToolsAvailable" @send="sendMessage" @stop="stopChat" @new-chat="startNewChat" @select-session="selectKnowledgeChatSession" @rename-session="renameHistorySession" @delete-session="deleteHistorySession" @delete-sessions="deleteSelectedHistorySessions" @export-session="exportHistorySession" @save-as-note="saveAssistantNoteHandler" @play-media="openCitationMedia" @update:tool-options="updateChatToolOptions" />
        <AvatarView v-else-if="currentView === 'avatar'" :api-online="apiOnline" @notice="showToast" />
        <JobsView v-else-if="currentView === 'jobs'" :api-online="apiOnline" @notice="showToast" @counts="onJobCounts" />
        <TodosView v-else-if="currentView === 'todos'" :api-online="apiOnline" :active-knowledge-base-id="activeKnowledgeBaseId" @notice="showToast" />
        <PluginsView v-else-if="currentView === 'plugins'" :api-online="apiOnline" :knowledge-bases="knowledgeBases" :active-knowledge-base-id="activeKnowledgeBaseId" @notice="showToast" />
        <McpClientsView v-else-if="currentView === 'mcp'" :api-online="apiOnline" :knowledge-bases="knowledgeBases" :active-knowledge-base-id="activeKnowledgeBaseId" @notice="showToast" @back="navigate('settings')" />
        <CompanionView v-else />
      </div>
      <footer v-if="currentView !== 'assistant'" class="page-footer"><span>知间 <span>·</span> 让每一份学习都有迹可循</span><span>本地优先，安心记录 <span class="footer-leaf">✳</span></span></footer>
    </main>
    <Transition name="toast"><div v-if="toastMessage" class="toast-message"><Sparkles :size="16" />{{ toastMessage }}<button aria-label="关闭" @click="dismissToast"><X :size="15" /></button></div></Transition>
    <SearchOverlay
      v-if="isSearchOpen"
      :query="searchQuery"
      :materials="materials"
      :notes="notes"
      :semantic-results="semanticResults"
      :semantic-loading="isSemanticLoading"
      :api-online="apiOnline"
      @update:query="searchQuery = $event"
      @close="closeSearch"
      @submit="submitSearch"
      @open-material="navigate('materials'); closeSearch()"
      @open-note="navigate('notes'); closeSearch()"
      @open-document="openReaderById($event); closeSearch()"
    />
    <DocumentReaderModal
      v-if="readerDocument"
      :document-id="readerDocument.id"
      :title="readerDocument.title"
      :file-name="readerDocument.fileName"
      :api-online="apiOnline"
      @close="readerDocument = null"
      @save-note="saveReaderNote"
    />
    <MediaPlayerModal
      v-if="playingMedia"
      :document-id="playingMedia.documentId"
      :title="playingMedia.title"
      :file-name="playingMedia.fileName"
      :seconds="playingMedia.seconds"
      :api-online="apiOnline"
      @close="playingMedia = null"
    />
    <AppDialogHost />
  </div>
</template>
