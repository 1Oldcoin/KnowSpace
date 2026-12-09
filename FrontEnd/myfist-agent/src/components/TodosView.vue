<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import {
  AlarmClock,
  BellOff,
  CalendarDays,
  Check,
  CheckCheck,
  ChevronDown,
  Download,
  LoaderCircle,
  Pause,
  Pencil,
  Plus,
  RefreshCw,
  Repeat,
  Sparkles,
  Trash2,
  X,
} from 'lucide-vue-next'
import { useTodos } from '../composables/useTodos'
import { confirmAction } from '../services/dialog'
import { parseTodos, planTodos } from '../services/api'
import type {
  TodoDraft as ParsedTodoDraft,
  TodoDraftStatus,
  TodoItem,
  TodoPayload,
  TodoRepeatMode,
} from '../services/api'

const props = defineProps<{ apiOnline: boolean; activeKnowledgeBaseId: string }>()
const emit = defineEmits<{ notice: [message: string] }>()

const {
  activeItems,
  pausedItems,
  repeatingCount,
  upcomingCount,
  isLoading,
  isSaving,
  errorMessage,
  includeDisabled,
  load,
  create,
  createBatch,
  update,
  remove,
  toggle,
  complete,
  snooze,
  exportAll,
} = useTodos()

/** ISO 星期与中文短标签；顺序固定为周一→周日，与后端取值一致。 */
const weekdayLabels: { value: number; label: string }[] = [
  { value: 1, label: '一' },
  { value: 2, label: '二' },
  { value: 3, label: '三' },
  { value: 4, label: '四' },
  { value: 5, label: '五' },
  { value: 6, label: '六' },
  { value: 7, label: '日' },
]

const repeatOptions: { value: TodoRepeatMode; label: string; hint: string }[] = [
  { value: 'none', label: '不重复', hint: '只提醒一次' },
  { value: 'daily', label: '每天', hint: '每天同一时刻' },
  { value: 'weekly', label: '自定义周几', hint: '按选中的星期循环' },
]

const leadOptions = [0, 5, 10, 15, 30, 60]

/** 编辑中的草稿；id 为空表示新建。 */
interface TodoDraft {
  id: string
  title: string
  notes: string
  eventTime: string
  endTime: string
  leadMinutes: number
  startDate: string
  repeatMode: TodoRepeatMode
  weekdays: number[]
  muted: boolean
}

function emptyDraft(): TodoDraft {
  return {
    id: '',
    title: '',
    notes: '',
    eventTime: '08:00',
    endTime: '',
    leadMinutes: 10,
    startDate: todayIso(),
    repeatMode: 'none',
    weekdays: [1, 2, 3, 4, 5],
    muted: false,
  }
}

const draft = reactive<TodoDraft>(emptyDraft())
const isEditorOpen = ref(false)
const isEditorValid = computed(() => draft.title.trim().length > 0)

/** 本地日期（yyyy-MM-dd）。用本地时区而不是 toISOString，后者在东八区会把日期提前一天。 */
function todayIso(): string {
  const now = new Date()
  const year = now.getFullYear()
  const month = `${now.getMonth() + 1}`.padStart(2, '0')
  const day = `${now.getDate()}`.padStart(2, '0')
  return `${year}-${month}-${day}`
}

function resetDraft(): void {
  Object.assign(draft, emptyDraft())
}

function openCreate(): void {
  resetDraft()
  isEditorOpen.value = true
}

function openEdit(item: TodoItem): void {
  Object.assign(draft, {
    id: item.id,
    title: item.title,
    notes: item.notes ?? '',
    eventTime: item.eventTime,
    endTime: item.endTime ?? '',
    leadMinutes: item.leadMinutes,
    startDate: item.startDate ?? todayIso(),
    repeatMode: item.repeatMode,
    weekdays: item.weekdays.length > 0 ? [...item.weekdays] : [1, 2, 3, 4, 5],
    muted: item.muted,
  } satisfies TodoDraft)
  isEditorOpen.value = true
}

function closeEditor(): void {
  isEditorOpen.value = false
  resetDraft()
}

/** 选中/取消某一天；不允许把星期清空（后端会拒绝「自定义周几但一天都没选」）。 */
function toggleWeekday(value: number): void {
  const index = draft.weekdays.indexOf(value)
  if (index >= 0) {
    if (draft.weekdays.length === 1) {
      emit('notice', '至少保留一天')
      return
    }
    draft.weekdays.splice(index, 1)
  } else {
    draft.weekdays.push(value)
    draft.weekdays.sort((left, right) => left - right)
  }
}

/** 一键「仅工作日」：本质就是勾上周一至周五，不是一个独立概念。 */
function selectWorkdays(): void {
  draft.weekdays = [1, 2, 3, 4, 5]
}

function selectEveryDay(): void {
  draft.weekdays = [1, 2, 3, 4, 5, 6, 7]
}

// ── 导出 ────────────────────────────────────────────────────────────────────
//
// 两种格式都留是因为用途不同：Markdown 贴进笔记/发给人看，CSV 进表格软件。
// 用一个小菜单而不是两个按钮：工具栏已经够挤，而导出是低频动作。

const isExportOpen = ref(false)
const isExporting = ref(false)

async function runExport(format: 'md' | 'csv'): Promise<void> {
  if (isExporting.value) return
  isExporting.value = true
  isExportOpen.value = false
  try {
    const fileName = await exportAll(format)
    // exportAll 失败时已经把原因写进 errorMessage，这里不重复提示。
    if (fileName) emit('notice', `已导出 ${fileName}`)
  } finally {
    isExporting.value = false
  }
}

// ── AI 自然语言创建 ──────────────────────────────────────────────────────────
//
// 两步：/parse 只出草稿（不写库），用户在下面这个面板里改完再 /batch 落库。
// 拆开是因为模型会漏行、算错时间、把一门课拆成两行；直接落库用户只能一条条删。

/** 解析出来的一行：草稿 + 用户编辑 + 勾选状态。 */
interface AiRow {
  title: string
  notes: string
  eventTime: string
  endTime: string
  leadMinutes: number
  startDate: string
  repeatMode: TodoRepeatMode
  weekdays: number[]
  status: TodoDraftStatus
  warnings: string[]
  errors: string[]
  selected: boolean
}

const isAiOpen = ref(false)
const aiText = ref('')
const aiRows = ref<AiRow[]>([])
const aiNotice = ref('')
const aiIsParsing = ref(false)
const aiSkipped = ref<string[]>([])

/**
 * 批次号：打开面板时生成一次，重试/连点都复用它。
 * 后端拿它做幂等去重，所以「点两下创建」不会建出两批。
 */
const aiBatchId = ref('')

const aiSelectedCount = computed(() => aiRows.value.filter(row => row.selected).length)
const aiCanSubmit = computed(() => aiSelectedCount.value > 0 && !isSaving.value)

function newBatchId(): string {
  const cryptoObj = globalThis.crypto
  if (cryptoObj && typeof cryptoObj.randomUUID === 'function') return cryptoObj.randomUUID()
  // 老浏览器/非安全上下文兜底：只要够随机且不重复即可，服务端只当它是去重键。
  return `b-${Date.now()}-${Math.random().toString(16).slice(2, 10)}`
}

function openAiCreate(): void {
  aiText.value = ''
  aiRows.value = []
  aiNotice.value = ''
  aiSkipped.value = []
  aiBatchId.value = newBatchId()
  isAiOpen.value = true
}

function closeAiCreate(): void {
  isAiOpen.value = false
}

/** 服务端的草稿 → 可编辑行。 */
function toAiRow(parsed: ParsedTodoDraft): AiRow {
  return {
    title: parsed.title,
    notes: parsed.notes ?? '',
    eventTime: parsed.eventTime,
    endTime: parsed.endTime ?? '',
    leadMinutes: parsed.leadMinutes,
    startDate: parsed.startDate ?? todayIso(),
    repeatMode: parsed.repeatMode,
    weekdays: parsed.weekdays.length > 0 ? [...parsed.weekdays] : [1, 2, 3, 4, 5],
    status: parsed.status,
    warnings: [...parsed.warnings],
    errors: [...parsed.errors],
    // 重复项默认不勾：用户已经有一条了，再建一条就是噪音。但仍然允许手动勾上。
    selected: parsed.status !== 'invalid',
  }
}

async function runAiParse(): Promise<void> {
  const text = aiText.value.trim()
  if (!text) {
    emit('notice', '请先输入要创建的待办内容')
    return
  }

  aiIsParsing.value = true
  aiSkipped.value = []
  try {
    const result = await parseTodos(text)
    aiNotice.value = result.notice
    aiRows.value = result.drafts.map(toAiRow)
  } catch (error) {
    // AI 不可用不该挡住用户：面板留着，关掉它照样能手搓。
    aiNotice.value = error instanceof Error ? error.message : 'AI 解析失败'
    aiRows.value = []
  } finally {
    aiIsParsing.value = false
  }
}

/**
 * 按学习画像排计划。
 *
 * 刻意复用同一个对话框与同一批可编辑草稿：用户不需要学两套界面，
 * 而“AI 给出的日程”在两种入口下都必须经过「确认再落库」这一步。
 */
async function runAiPlan(): Promise<void> {
  if (!props.activeKnowledgeBaseId) {
    emit('notice', '请先选择一个知识库')
    return
  }

  aiIsParsing.value = true
  aiSkipped.value = []
  try {
    // 输入框里的内容这次当“时间安排要求”用，空着也完全可用。
    const result = await planTodos(props.activeKnowledgeBaseId, aiText.value.trim())
    aiNotice.value = result.notice
    aiRows.value = result.drafts.map(toAiRow)
  } catch (error) {
    aiNotice.value = error instanceof Error ? error.message : '生成学习计划失败'
    aiRows.value = []
  } finally {
    aiIsParsing.value = false
  }
}

function toggleAiRow(row: AiRow): void {
  if (row.status === 'invalid') return
  row.selected = !row.selected
}

function toggleAiWeekday(row: AiRow, value: number): void {
  const index = row.weekdays.indexOf(value)
  if (index >= 0) {
    if (row.weekdays.length === 1) {
      emit('notice', '至少保留一天')
      return
    }
    row.weekdays.splice(index, 1)
  } else {
    row.weekdays.push(value)
    row.weekdays.sort((left, right) => left - right)
  }
  reviseAiRow(row)
}

/**
 * 用户改动某一行后，把服务端给的那条报错清掉。
 *
 * 报错针对的是**原来的值**（如"开始时间不是 HH:mm"），改完就不成立了；
 * 真正的校验在 /batch 落库时还会再跑一遍，所以清掉不会放过坏数据。
 */
function reviseAiRow(row: AiRow): void {
  if (row.errors.length === 0) return
  row.errors = []
  if (row.status === 'invalid') {
    row.status = 'ok'
    row.selected = true
  }
}

async function submitAiBatch(): Promise<void> {
  const chosen = aiRows.value.filter(row => row.selected)
  if (chosen.length === 0) {
    emit('notice', '请至少勾选一条待办')
    return
  }

  const payloads: TodoPayload[] = chosen.map(row => ({
    title: row.title.trim(),
    notes: row.notes.trim() ? row.notes.trim() : null,
    eventTime: row.eventTime,
    endTime: row.endTime ? row.endTime : null,
    leadMinutes: row.leadMinutes,
    startDate: row.repeatMode === 'none' ? row.startDate : null,
    repeatMode: row.repeatMode,
    weekdays: row.repeatMode === 'weekly' ? [...row.weekdays] : [],
  }))

  const result = await createBatch(payloads, aiBatchId.value)
  if (!result) return // errorMessage 已经带上原因

  if (result.skipped.length === 0) {
    emit('notice', result.created ? `已创建 ${result.todos.length} 条待办` : '这一批之前已经创建过了')
    closeAiCreate()
    return
  }

  // 有跳过项时面板留着，让用户看到是哪几条、为什么没建。
  aiSkipped.value = result.skipped.map(
    skip => `「${skip.title || `第 ${skip.index + 1} 条`}」：${skip.reason}`,
  )
  aiNotice.value = `创建 ${result.todos.length} 条，跳过 ${result.skipped.length} 条`

  // 批次号已经被这次请求用掉了：不换新号的话，用户修好再点一次会命中幂等键、
  // 拿回上一次的结果，看起来像"点了没反应"。
  aiBatchId.value = newBatchId()
}

async function submit(): Promise<void> {
  if (!isEditorValid.value) {
    emit('notice', '请填写待办标题')
    return
  }

  const payload: TodoPayload = {
    title: draft.title.trim(),
    notes: draft.notes.trim() ? draft.notes.trim() : null,
    eventTime: draft.eventTime,
    endTime: draft.endTime ? draft.endTime : null,
    leadMinutes: draft.leadMinutes,
    startDate: draft.repeatMode === 'none' ? draft.startDate : null,
    repeatMode: draft.repeatMode,
    weekdays: draft.repeatMode === 'weekly' ? [...draft.weekdays] : [],
    muted: draft.muted,
  }

  const ok = draft.id ? await update(draft.id, payload) : await create(payload)
  if (ok) {
    emit('notice', draft.id ? '待办已保存' : '待办已创建')
    closeEditor()
  }
}

async function handleDelete(item: TodoItem): Promise<void> {
  // 不用 window.confirm：Electron 里是原生同步弹窗，样式脱节且无法做危险色区分。
  const confirmed = await confirmAction({
    title: '删除待办',
    message: `确定删除「${item.title}」？删除后不再提醒。`,
    confirmText: '删除',
    tone: 'danger',
  })
  if (!confirmed) return

  if (await remove(item.id)) emit('notice', '待办已删除')
}

function repeatText(item: TodoItem): string {
  if (item.repeatMode === 'daily') return '每天'
  if (item.repeatMode === 'weekly') {
    if (item.weekdays.length === 7) return '每天'
    if (item.weekdays.join(',') === '1,2,3,4,5') return '周一至周五'
    return item.weekdays.map(day => `周${weekdayLabels.find(item => item.value === day)?.label ?? ''}`).join(' ')
  }
  return item.startDate ? `${item.startDate} 一次` : '一次'
}

/** 下次提醒的相对描述；null 表示不会再提醒。 */
function nextRemindText(item: TodoItem): string {
  if (!item.enabled) return '已暂停'
  if (!item.nextRemindAt) return '不再提醒'

  const target = new Date(item.nextRemindAt).getTime()
  const diffMinutes = Math.round((target - Date.now()) / 60000)
  if (diffMinutes <= 0) return '即将提醒'
  if (diffMinutes < 60) return `${diffMinutes} 分钟后`
  if (diffMinutes < 60 * 24) return `${Math.round(diffMinutes / 60)} 小时后`
  return `${Math.round(diffMinutes / (60 * 24))} 天后`
}

onMounted(() => {
  if (props.apiOnline) void load()
})

// 后端从离线恢复时补一次加载：否则用户会盯着一个空列表以为数据丢了。
watch(() => props.apiOnline, online => {
  if (online) void load()
})

watch(includeDisabled, () => { void load() })
</script>

<template>
  <section class="page-heading-row">
    <div>
      <div class="eyebrow"><span class="eyebrow-line"></span> TODO CENTER</div>
      <h1>待办提醒</h1>
      <p class="welcome-copy">到点由系统右下角弹出提醒。循环待办勾选完成只算今天这一次，明天照常提醒。</p>
    </div>
    <div class="todo-heading-actions">
      <button class="button button-soft" :disabled="!apiOnline || isLoading" @click="load()">
        <RefreshCw :size="14" :class="{ spinning: isLoading }" /> 刷新
      </button>
      <button class="button button-soft" :disabled="!apiOnline || isSaving" @click="openAiCreate()">
        <Sparkles :size="14" /> AI 创建
      </button>
      <div class="todo-export">
        <button
          class="button button-soft"
          :disabled="!apiOnline || isExporting || activeItems.length === 0"
          @click="isExportOpen = !isExportOpen"
        >
          <LoaderCircle v-if="isExporting" :size="14" class="spinning" />
          <Download v-else :size="14" />
          导出
        </button>
        <div v-if="isExportOpen" class="todo-export-menu">
          <button type="button" @click="runExport('md')">Markdown（贴笔记）</button>
          <button type="button" @click="runExport('csv')">CSV（进表格）</button>
        </div>
      </div>
      <button class="button button-primary" :disabled="!apiOnline || isSaving" @click="openCreate()">
        <Plus :size="15" /> 新建待办
      </button>
    </div>
  </section>

  <div class="todo-summary-row">
    <article class="todo-summary-card">
      <div class="summary-icon mint"><AlarmClock :size="17" /></div>
      <div><strong>{{ upcomingCount }}</strong><span>等待提醒</span></div>
    </article>
    <article class="todo-summary-card">
      <div class="summary-icon lilac"><Repeat :size="17" /></div>
      <div><strong>{{ repeatingCount }}</strong><span>循环中</span></div>
    </article>
    <article class="todo-summary-card">
      <div class="summary-icon peach"><Pause :size="17" /></div>
      <div><strong>{{ pausedItems.length }}</strong><span>已暂停</span></div>
    </article>
    <article class="todo-summary-card">
      <div class="summary-icon sage"><CheckCheck :size="17" /></div>
      <div><strong>{{ activeItems.filter(item => item.completedToday).length }}</strong><span>今日已完成</span></div>
    </article>
  </div>

  <p v-if="errorMessage" class="todo-error">{{ errorMessage }}</p>

  <div class="todo-toolbar">
    <span class="todo-count">共 {{ activeItems.length }} 条待办</span>
    <label class="todo-toggle-inline">
      <input type="checkbox" v-model="includeDisabled" /> 显示已暂停
    </label>
  </div>

  <div v-if="isLoading && activeItems.length === 0 && pausedItems.length === 0" class="todo-empty">
    <LoaderCircle :size="16" class="spinning" /> 正在加载待办…
  </div>

  <div v-else-if="activeItems.length === 0 && pausedItems.length === 0" class="todo-empty">
    <CalendarDays :size="18" />
    <p>还没有待办。点右上角「新建待办」，或者让 AI 从一句话 / 课程表里生成。</p>
  </div>

  <ul v-else class="todo-list">
    <li v-for="item in [...activeItems, ...(includeDisabled ? pausedItems : [])]" :key="item.id" class="todo-row" :class="{ 'todo-row-paused': !item.enabled }">
      <button
        class="todo-check"
        :class="{ done: item.completedToday }"
        :title="item.completedToday ? '今天已完成' : '标记完成（只算今天）'"
        :disabled="isSaving"
        @click="complete(item.id)"
      >
        <Check :size="12" />
      </button>

      <div class="todo-main">
        <div class="todo-title-line">
          <strong>{{ item.title }}</strong>
          <span v-if="item.source === 'Ai'" class="todo-badge ai">AI</span>
          <span v-if="item.completedToday" class="todo-badge done">今日已完成</span>
          <span v-if="item.muted" class="todo-badge muted"><BellOff :size="9" /> 静音</span>
        </div>
        <div class="todo-meta">
          <span class="todo-time">{{ item.eventTime }}<template v-if="item.endTime">–{{ item.endTime }}</template></span>
          <span class="todo-sep">·</span>
          <span>提前 {{ item.leadMinutes }} 分钟（{{ item.remindTime }}）</span>
          <span class="todo-sep">·</span>
          <span class="todo-repeat"><Repeat :size="10" /> {{ repeatText(item) }}</span>
        </div>
      </div>

      <div class="todo-next">
        <span :class="{ 'todo-next-off': !item.enabled }">{{ nextRemindText(item) }}</span>
      </div>

      <div class="todo-actions">
        <button class="tiny-icon-button" title="延后 10 分钟提醒" :disabled="isSaving" @click="snooze(item.id, 10)">
          <AlarmClock :size="13" />
        </button>
        <button class="tiny-icon-button" title="编辑" :disabled="isSaving" @click="openEdit(item)">
          <Pencil :size="13" />
        </button>
        <button class="tiny-icon-button" title="删除" :disabled="isSaving" @click="handleDelete(item)">
          <Trash2 :size="13" />
        </button>
        <button
          class="todo-switch"
          :class="{ on: item.enabled }"
          :aria-label="item.enabled ? '暂停提醒' : '启用提醒'"
          :disabled="isSaving"
          @click="toggle(item.id, !item.enabled)"
        >
          <span></span>
        </button>
      </div>
    </li>
  </ul>

  <div v-if="isEditorOpen" class="todo-editor-scrim" @click.self="closeEditor()">
    <div class="todo-editor" role="dialog" aria-modal="true">
      <header class="todo-editor-head">
        <div>
          <div class="eyebrow"><span class="eyebrow-line"></span> {{ draft.id ? 'EDIT TODO' : 'NEW TODO' }}</div>
          <h2>{{ draft.id ? '编辑待办' : '新建待办' }}</h2>
        </div>
        <button class="tiny-icon-button" aria-label="关闭" @click="closeEditor()"><X :size="15" /></button>
      </header>

      <div class="todo-field">
        <label for="todo-title">标题</label>
        <input id="todo-title" v-model="draft.title" type="text" maxlength="200" placeholder="例如：英语课" />
      </div>

      <div class="todo-field-grid">
        <div class="todo-field">
          <label for="todo-event-time">开始时间</label>
          <input id="todo-event-time" v-model="draft.eventTime" type="time" />
        </div>
        <div class="todo-field">
          <label for="todo-end-time">结束时间（可选）</label>
          <input id="todo-end-time" v-model="draft.endTime" type="time" />
        </div>
        <div class="todo-field">
          <label for="todo-lead">提前提醒</label>
          <div class="todo-select-wrap">
            <select id="todo-lead" v-model.number="draft.leadMinutes">
              <option v-for="minutes in leadOptions" :key="minutes" :value="minutes">
                {{ minutes === 0 ? '准点提醒' : `提前 ${minutes} 分钟` }}
              </option>
            </select>
            <ChevronDown :size="12" />
          </div>
        </div>
      </div>

      <div class="todo-field">
        <label>重复</label>
        <div class="todo-segmented">
          <button
            v-for="option in repeatOptions"
            :key="option.value"
            type="button"
            :class="{ active: draft.repeatMode === option.value }"
            :title="option.hint"
            @click="draft.repeatMode = option.value"
          >
            {{ option.label }}
          </button>
        </div>
      </div>

      <div v-if="draft.repeatMode === 'none'" class="todo-field">
        <label for="todo-date">提醒日期</label>
        <input id="todo-date" v-model="draft.startDate" type="date" />
      </div>

      <div v-else-if="draft.repeatMode === 'weekly'" class="todo-field">
        <label>哪几天</label>
        <div class="todo-weekdays">
          <button
            v-for="day in weekdayLabels"
            :key="day.value"
            type="button"
            class="todo-weekday"
            :class="{ active: draft.weekdays.includes(day.value) }"
            @click="toggleWeekday(day.value)"
          >
            {{ day.label }}
          </button>
          <span class="todo-weekday-quick">
            <button type="button" @click="selectWorkdays()">仅周一至周五</button>
            <button type="button" @click="selectEveryDay()">每天</button>
          </span>
        </div>
      </div>

      <div class="todo-field">
        <label for="todo-notes">备注（可选）</label>
        <textarea id="todo-notes" v-model="draft.notes" rows="3" maxlength="8000" placeholder="补充说明"></textarea>
      </div>

      <label class="todo-muted-line">
        <input type="checkbox" v-model="draft.muted" /> 静音这条待办的提醒（仍会推进下次提醒时间）
      </label>

      <footer class="todo-editor-foot">
        <button class="button button-soft" :disabled="isSaving" @click="closeEditor()">取消</button>
        <button class="button button-primary" :disabled="isSaving || !isEditorValid" @click="submit()">
          <LoaderCircle v-if="isSaving" :size="14" class="spinning" />
          {{ draft.id ? '保存' : '创建' }}
        </button>
      </footer>
    </div>
  </div>

  <div v-if="isAiOpen" class="todo-editor-scrim" @click.self="closeAiCreate()">
    <div class="todo-editor todo-ai" role="dialog" aria-modal="true">
      <header class="todo-editor-head">
        <div>
          <div class="eyebrow"><span class="eyebrow-line"></span> AI TODO</div>
          <h2>用一句话创建待办</h2>
        </div>
        <button class="tiny-icon-button" aria-label="关闭" @click="closeAiCreate()"><X :size="15" /></button>
      </header>

      <p class="todo-ai-hint">
        可以直接贴一整张课程表。识别结果是草稿，<strong>确认之前不会写入任何数据</strong>；识别不准就在下面改。
        输入框里的话也能当「时间安排要求」，让 AI 按你最近的学习记录排一份计划。
      </p>

      <div class="todo-field">
        <label for="todo-ai-text">内容</label>
        <textarea
          id="todo-ai-text"
          v-model="aiText"
          rows="5"
          maxlength="8000"
          placeholder="例如：每周一三五 8:20-9:20 上英语课，提前 10 分钟提醒"
        ></textarea>
      </div>

      <p class="todo-ai-hint todo-ai-plan-hint">
        按学习画像排计划只看当前知识库最近 30 天的记录；记录太少时它会直接告诉你排不了，而不是编一份计划。
      </p>

      <div class="todo-ai-bar">
        <button class="button button-primary" :disabled="aiIsParsing || isSaving" @click="runAiParse()">
          <LoaderCircle v-if="aiIsParsing" :size="14" class="spinning" />
          <Sparkles v-else :size="14" />
          {{ aiRows.length > 0 ? '重新识别' : '识别' }}
        </button>
        <button
          class="button button-soft"
          :disabled="aiIsParsing || isSaving || !props.activeKnowledgeBaseId"
          @click="runAiPlan()"
        >
          <CalendarDays :size="14" />
          按学习画像排计划
        </button>
        <span v-if="aiNotice" class="todo-ai-notice">{{ aiNotice }}</span>
      </div>

      <ul v-if="aiRows.length > 0" class="todo-ai-list">
        <li
          v-for="(row, index) in aiRows"
          :key="index"
          class="todo-ai-row"
          :class="{ 'todo-ai-row-invalid': row.status === 'invalid', 'todo-ai-row-duplicate': row.status === 'duplicate' }"
        >
          <label class="todo-ai-check">
            <input
              type="checkbox"
              :checked="row.selected"
              :disabled="row.status === 'invalid'"
              @change="toggleAiRow(row)"
            />
          </label>

          <div class="todo-ai-body" @input="reviseAiRow(row)" @change="reviseAiRow(row)">
            <input v-model="row.title" class="todo-ai-title" type="text" maxlength="200" placeholder="标题" />
            <div class="todo-ai-fields">
              <input v-model="row.eventTime" type="time" title="开始时间" />
              <input v-model="row.endTime" type="time" title="结束时间（可选）" />
              <select v-model="row.repeatMode" title="重复">
                <option v-for="option in repeatOptions" :key="option.value" :value="option.value">
                  {{ option.label }}
                </option>
              </select>
              <input v-if="row.repeatMode === 'none'" v-model="row.startDate" type="date" title="提醒日期" />
              <select v-model.number="row.leadMinutes" title="提前量">
                <option v-for="minutes in leadOptions" :key="minutes" :value="minutes">
                  {{ minutes === 0 ? '准点' : `提前 ${minutes} 分` }}
                </option>
              </select>
            </div>

            <div v-if="row.repeatMode === 'weekly'" class="todo-ai-weekdays">
              <button
                v-for="day in weekdayLabels"
                :key="day.value"
                type="button"
                :class="{ active: row.weekdays.includes(day.value) }"
                @click="toggleAiWeekday(row, day.value)"
              >
                {{ day.label }}
              </button>
            </div>

            <div v-if="row.status === 'duplicate'" class="todo-ai-note">已有相同待办，默认不勾选。</div>
            <div v-for="warning in row.warnings" :key="warning" class="todo-ai-note">{{ warning }}</div>
            <div v-for="error in row.errors" :key="error" class="todo-ai-note error">{{ error }}</div>
          </div>
        </li>
      </ul>

      <ul v-if="aiSkipped.length > 0" class="todo-ai-skipped">
        <li v-for="line in aiSkipped" :key="line">{{ line }}</li>
      </ul>

      <footer class="todo-editor-foot">
        <button class="button button-soft" :disabled="isSaving" @click="closeAiCreate()">取消</button>
        <button class="button button-primary" :disabled="!aiCanSubmit" @click="submitAiBatch()">
          <LoaderCircle v-if="isSaving" :size="14" class="spinning" />
          创建 {{ aiSelectedCount }} 条
        </button>
      </footer>
    </div>
  </div>
</template>

<style scoped>
.todo-heading-actions { display: flex; align-items: center; gap: 9px; }

.todo-summary-row { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; margin: 22px 0 18px; }
.todo-summary-card { min-height: 66px; display: flex; align-items: center; gap: 11px; padding: 11px 14px; border: 1px solid #e9ede8; border-radius: 10px; background: #fff; }
.todo-summary-card > div:last-child { display: flex; flex-direction: column; gap: 3px; }
.todo-summary-card strong { color: #3b4a41; font-size: 18px; line-height: 1.1; letter-spacing: -.4px; }
.todo-summary-card span { color: #a2aaa4; font-size: 9px; }

.todo-error { margin: 0 0 12px; padding: 9px 12px; border: 1px solid #f0d6d2; border-radius: 8px; background: #fdf3f2; color: #a8564c; font-size: 10px; }

.todo-toolbar { display: flex; align-items: center; justify-content: space-between; padding-bottom: 12px; border-bottom: 1px solid #e8ece7; }
.todo-count { color: #98a29b; font-size: 9px; }
.todo-toggle-inline { display: inline-flex; align-items: center; gap: 6px; color: #98a29b; font-size: 9px; cursor: pointer; }

.todo-empty { display: flex; flex-direction: column; align-items: center; gap: 8px; padding: 46px 20px; color: #a2aaa4; font-size: 10px; text-align: center; }
.todo-empty p { margin: 0; max-width: 380px; line-height: 1.7; }

.todo-list { list-style: none; margin: 12px 0 0; padding: 0; overflow: hidden; border: 1px solid #e9ede8; border-radius: 10px; background: #fff; }
.todo-row { display: grid; grid-template-columns: 26px minmax(0, 1fr) 92px auto; align-items: center; gap: 12px; min-height: 62px; padding: 10px 14px; border-top: 1px solid #f0f2ef; }
.todo-row:first-child { border-top: none; }
.todo-row-paused { opacity: .58; }

.todo-check { width: 20px; height: 20px; display: grid; place-items: center; border: 1px solid #dbe3dc; border-radius: 50%; background: #fff; color: transparent; cursor: pointer; transition: all .16s; }
.todo-check:hover { border-color: #8db9a3; color: #b7cdc2; }
.todo-check.done { border-color: #4d8f74; background: #4d8f74; color: #fff; }

.todo-main { min-width: 0; display: flex; flex-direction: column; gap: 3px; }
.todo-title-line { display: flex; align-items: center; gap: 7px; min-width: 0; }
.todo-title-line strong { color: #43524a; font-size: 11px; font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.todo-badge { display: inline-flex; align-items: center; gap: 3px; padding: 1px 6px; border-radius: 20px; font-size: 8px; white-space: nowrap; }
.todo-badge.ai { background: #eef2fb; color: #6a7fb4; }
.todo-badge.done { background: #eaf4ed; color: #4d8f74; }
.todo-badge.muted { background: #f4f2ec; color: #a09577; }

.todo-meta { display: flex; align-items: center; flex-wrap: wrap; gap: 5px; color: #a2aaa4; font-size: 9px; }
.todo-time { color: #6f7d74; font-family: ui-monospace, SFMono-Regular, Menlo, monospace; }
.todo-sep { color: #d3dad4; }
.todo-repeat { display: inline-flex; align-items: center; gap: 3px; }

.todo-next { text-align: right; color: #6f7d74; font-size: 9px; }
.todo-next-off { color: #b6bdb8; }

.todo-actions { display: flex; align-items: center; gap: 4px; }
.todo-switch { position: relative; width: 30px; height: 17px; margin-left: 4px; border: 1px solid #e0e6e1; border-radius: 20px; background: #f2f5f2; cursor: pointer; transition: all .18s; }
.todo-switch span { position: absolute; top: 2px; left: 2px; width: 11px; height: 11px; border-radius: 50%; background: #fff; box-shadow: 0 1px 2px rgba(0,0,0,.12); transition: all .18s; }
.todo-switch.on { border-color: #7db297; background: #4d8f74; }
.todo-switch.on span { left: 15px; }

.todo-editor-scrim { position: fixed; inset: 0; z-index: 60; display: grid; place-items: center; padding: 24px; background: rgba(32, 44, 38, .38); }
.todo-editor { width: min(520px, 100%); max-height: 88vh; overflow: auto; padding: 20px; border-radius: 14px; background: #fff; box-shadow: 0 24px 60px rgba(28, 43, 35, .22); }
.todo-editor-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 12px; margin-bottom: 16px; }
.todo-editor-head h2 { margin: 4px 0 0; color: #35443c; font-size: 16px; letter-spacing: -.3px; }

.todo-field { display: flex; flex-direction: column; gap: 5px; margin-bottom: 13px; }
.todo-field label { color: #89958c; font-size: 9px; }
.todo-field input[type="text"], .todo-field input[type="time"], .todo-field input[type="date"], .todo-field textarea {
  width: 100%; padding: 8px 10px; border: 1px solid #e4eae5; border-radius: 8px; background: #fbfcfb; color: #43524a; font-size: 10px; font-family: inherit;
}
.todo-field textarea { resize: vertical; }
.todo-field-grid { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 10px; }
.todo-select-wrap { position: relative; display: flex; align-items: center; }
.todo-select-wrap select { width: 100%; padding: 8px 10px; border: 1px solid #e4eae5; border-radius: 8px; background: #fbfcfb; color: #43524a; font-size: 10px; appearance: none; }
.todo-select-wrap svg { position: absolute; right: 9px; color: #a9b2ac; pointer-events: none; }

.todo-segmented { display: inline-flex; padding: 3px; border: 1px solid #e9ede8; border-radius: 8px; background: #f7f9f7; }
.todo-segmented button { padding: 6px 12px; border: none; border-radius: 6px; background: transparent; color: #89958c; font-size: 9px; cursor: pointer; transition: all .16s; }
.todo-segmented button.active { background: #fff; color: #35705a; font-weight: 600; box-shadow: 0 1px 3px rgba(0,0,0,.08); }

.todo-weekdays { display: flex; align-items: center; flex-wrap: wrap; gap: 5px; }
.todo-weekday { width: 26px; height: 26px; border: 1px solid #e4eae5; border-radius: 7px; background: #fbfcfb; color: #89958c; font-size: 9px; cursor: pointer; transition: all .16s; }
.todo-weekday.active { border-color: #7db297; background: #eaf4ed; color: #35705a; font-weight: 600; }
.todo-weekday-quick { display: inline-flex; gap: 4px; margin-left: 4px; }
.todo-weekday-quick button { padding: 3px 7px; border: 1px dashed #dbe3dc; border-radius: 6px; background: transparent; color: #98a29b; font-size: 8px; cursor: pointer; }
.todo-weekday-quick button:hover { border-color: #a8c4b5; color: #43806a; }

.todo-muted-line { display: flex; align-items: center; gap: 6px; margin: 4px 0 0; color: #98a29b; font-size: 9px; cursor: pointer; }
.todo-editor-foot { display: flex; justify-content: flex-end; gap: 9px; margin-top: 18px; }

/* AI 创建面板：比编辑面板宽，因为每行要塞下时间 + 重复 + 提前量。 */
.todo-ai { width: min(680px, 100%); }.todo-ai-hint { margin: 0 0 14px; color: #98a29b; font-size: 9px; line-height: 1.7; }
.todo-ai-hint strong { color: #43806a; }
/* 画像模式说明比常规提示更弱一档：它是补充信息，不该和正文抢注意力。 */
.todo-ai-plan-hint { margin-top: -4px; color: #a8b1aa; }
.todo-ai-bar { display: flex; align-items: center; gap: 10px; margin-bottom: 14px; flex-wrap: wrap; }
.todo-ai-notice { color: #89958c; font-size: 9px; line-height: 1.6; }

.todo-ai-list { list-style: none; margin: 0 0 14px; padding: 0; display: flex; flex-direction: column; gap: 8px; }
.todo-ai-row { display: grid; grid-template-columns: 20px minmax(0, 1fr); gap: 9px; padding: 10px 12px; border: 1px solid #e9ede8; border-radius: 9px; background: #fbfcfb; }
.todo-ai-row-duplicate { border-color: #eee4cf; background: #fdfbf5; }
.todo-ai-row-invalid { border-color: #f0d6d2; background: #fdf3f2; }
.todo-ai-check { display: flex; align-items: flex-start; padding-top: 7px; }
.todo-ai-body { min-width: 0; display: flex; flex-direction: column; gap: 6px; }
.todo-ai-title { width: 100%; padding: 6px 9px; border: 1px solid #e4eae5; border-radius: 7px; background: #fff; color: #43524a; font-size: 10px; font-family: inherit; }
.todo-ai-fields { display: flex; align-items: center; flex-wrap: wrap; gap: 6px; }
.todo-ai-fields input, .todo-ai-fields select { padding: 5px 8px; border: 1px solid #e4eae5; border-radius: 7px; background: #fff; color: #43524a; font-size: 9px; font-family: inherit; }
.todo-ai-weekdays { display: flex; gap: 4px; }
.todo-ai-weekdays button { width: 22px; height: 22px; border: 1px solid #e4eae5; border-radius: 6px; background: #fff; color: #89958c; font-size: 8px; cursor: pointer; }
.todo-ai-weekdays button.active { border-color: #7db297; background: #eaf4ed; color: #35705a; font-weight: 600; }
.todo-ai-note { color: #a09577; font-size: 8px; line-height: 1.6; }
.todo-ai-note.error { color: #a8564c; }
.todo-ai-skipped { list-style: none; margin: 0 0 14px; padding: 9px 12px; border: 1px solid #f0d6d2; border-radius: 8px; background: #fdf3f2; color: #a8564c; font-size: 9px; line-height: 1.8; }

/* 导出菜单：低频动作，收进一个小浮层，别把工具栏堆满。 */
.todo-export { position: relative; }
.todo-export-menu { position: absolute; top: calc(100% + 6px); right: 0; z-index: 20; display: flex; flex-direction: column; min-width: 168px; padding: 5px; border: 1px solid #e6ebe7; border-radius: 10px; background: #fff; box-shadow: 0 12px 28px rgba(28, 43, 35, .14); }
.todo-export-menu button { padding: 8px 10px; border: none; border-radius: 7px; background: transparent; color: #43524a; font-size: 9px; text-align: left; cursor: pointer; }
.todo-export-menu button:hover { background: #f3f7f4; color: #35705a; }

.spinning { animation: todo-spin .9s linear infinite; }
@keyframes todo-spin { to { transform: rotate(360deg); } }

@media (max-width: 900px) {
  .todo-summary-row { grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .todo-row { grid-template-columns: 26px minmax(0, 1fr); grid-auto-rows: min-content; }
  .todo-next, .todo-actions { grid-column: 2; justify-content: flex-start; text-align: left; }
  .todo-field-grid { grid-template-columns: 1fr; }
}
</style>
