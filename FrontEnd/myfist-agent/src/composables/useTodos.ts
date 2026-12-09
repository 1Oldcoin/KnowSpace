import { computed, ref } from 'vue'
import {
  completeTodo,
  createTodo,
  createTodosBatch,
  deleteTodo,
  exportTodos,
  listTodos,
  setTodoEnabled,
  snoozeTodo,
  updateTodo,
} from '../services/api'
import type { TodoBatchResult, TodoItem, TodoPayload } from '../services/api'
import { downloadBlob } from '../utils/download'

/**
 * 告诉桌面壳「待办排期变了」，让它把 Windows 计划任务重新武装。
 *
 * 只在 Electron 壳里存在（`window.desktopHost`），浏览器里静默跳过。
 * 不通知也不会丢提醒（内存调度器仍在跑），但应用退出后系统那一路会指向旧时间点：
 * 要么提前空跑一次，要么错过新加的更早提醒。
 */
function notifyDesktopScheduleChanged(): void {
  const host = (window as unknown as {
    desktopHost?: { notifyTodosChanged?: () => Promise<void> }
  }).desktopHost
  void host?.notifyTodosChanged?.()
}

/**
 * 待办状态。
 *
 * 只做「加载 + 调用接口 + 就地更新」，不缓存第二份真相：
 * 每次写操作都用后端返回的对象替换本地那一行，避免前端自己推算 nextRemindAt / completedToday
 * 与后端算出来的不一致（这两个值都由时区和「今天」决定，前端重算必然有偏差）。
 */
export function useTodos() {
  const items = ref<TodoItem[]>([])
  const isLoading = ref(false)
  const isSaving = ref(false)
  const errorMessage = ref('')
  const includeDisabled = ref(false)

  const activeItems = computed(() => items.value.filter(item => item.enabled))
  const pausedItems = computed(() => items.value.filter(item => !item.enabled))
  const repeatingCount = computed(() => activeItems.value.filter(item => item.repeatMode !== 'none').length)
  const upcomingCount = computed(() =>
    activeItems.value.filter(item => item.nextRemindAt !== null && item.nextRemindAt !== undefined).length
  )

  async function load(): Promise<void> {
    isLoading.value = true
    errorMessage.value = ''
    try {
      items.value = await listTodos(includeDisabled.value)
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '待办加载失败'
    } finally {
      isLoading.value = false
    }
  }

  /** 用后端返回的对象替换本地那一行；列表里没有就按顺序插进去。 */
  function upsert(item: TodoItem): void {
    const index = items.value.findIndex(existing => existing.id === item.id)
    if (index >= 0) items.value.splice(index, 1, item)
    else items.value.push(item)
  }

  async function create(payload: TodoPayload): Promise<boolean> {
    isSaving.value = true
    errorMessage.value = ''
    try {
      upsert(await createTodo(payload))
      await load()
      notifyDesktopScheduleChanged()
      return true
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '待办创建失败'
      return false
    } finally {
      isSaving.value = false
    }
  }

  async function update(id: string, payload: TodoPayload): Promise<boolean> {
    isSaving.value = true
    errorMessage.value = ''
    try {
      upsert(await updateTodo(id, payload))
      notifyDesktopScheduleChanged()
      return true
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '待办保存失败'
      return false
    } finally {
      isSaving.value = false
    }
  }

  /**
   * 批量创建（AI 草稿确认后落库）。
   *
   * 返回完整结果而不是 boolean：调用方要显示「创建了 N 条，跳过 M 条」以及每条跳过原因。
   * 失败一律返回 null，错误信息进 errorMessage，与其它写操作保持一致。
   *
   * @param clientBatchId 打开对话框时生成一次，重试/连点都复用它，后端据此去重。
   */
  async function createBatch(
    payloads: TodoPayload[],
    clientBatchId: string,
  ): Promise<TodoBatchResult | null> {
    isSaving.value = true
    errorMessage.value = ''
    try {
      const result = await createTodosBatch(payloads, clientBatchId)
      await load()
      notifyDesktopScheduleChanged()
      return result
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '批量创建失败'
      return null
    } finally {
      isSaving.value = false
    }
  }

  async function remove(id: string): Promise<boolean> {
    isSaving.value = true
    errorMessage.value = ''
    try {
      await deleteTodo(id)
      items.value = items.value.filter(item => item.id !== id)
      notifyDesktopScheduleChanged()
      return true
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '待办删除失败'
      return false
    } finally {
      isSaving.value = false
    }
  }

  async function toggle(id: string, enabled: boolean): Promise<void> {
    errorMessage.value = ''
    try {
      upsert(await setTodoEnabled(id, enabled))
      notifyDesktopScheduleChanged()
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '开关切换失败'
    }
  }

  async function complete(id: string): Promise<void> {
    errorMessage.value = ''
    try {
      upsert(await completeTodo(id))
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '标记完成失败'
    }
  }

  async function snooze(id: string, minutes: number): Promise<void> {
    errorMessage.value = ''
    try {
      upsert(await snoozeTodo(id, minutes))
      notifyDesktopScheduleChanged()
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '延后提醒失败'
    }
  }

  /**
   * 导出当前视图中的待办（是否包含已暂停的跟随 `includeDisabled`）。
   *
   * 返回文件名而不是 boolean：调用方要把它显示在成功提示里（「已导出 待办-20261122-0905.csv」）。
   */
  async function exportAll(format: 'md' | 'csv'): Promise<string | null> {
    errorMessage.value = ''
    try {
      const { blob, fileName } = await exportTodos(format, includeDisabled.value)
      downloadBlob(blob, fileName)
      return fileName
    } catch (error) {
      errorMessage.value = error instanceof Error ? error.message : '导出失败'
      return null
    }
  }

  return {
    items,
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
  }
}
