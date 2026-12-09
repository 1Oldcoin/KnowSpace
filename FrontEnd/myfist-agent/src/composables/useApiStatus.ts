import { ref } from 'vue'
import { checkApiHealth, getJobCounts } from '../services/api'

/**
 * API 在线状态与任务角标，模块级单例：多个 composable 都要读（决定是否发请求）
 * 或写（请求失败时标记离线），做成 prop 传参会把依赖链拖得很长。
 */
const apiOnline = ref(false)
const pendingJobCount = ref(0)

/** 侧栏任务角标：只关心「还在跑/在排队」的数量，失败与完成不叫人。 */
export async function refreshPendingJobs() {
  if (!apiOnline.value) {
    pendingJobCount.value = 0
    return
  }

  try {
    const counts = await getJobCounts()
    pendingJobCount.value = counts.queued + counts.running
  } catch {
    // 角标是辅助信息，失败就保持原值，不弹提示。
  }
}

/** 请求失败时标记离线，让顶栏与各页面切到不可用状态。 */
export function markApiOffline() {
  apiOnline.value = false
}

/**
 * 开始健康轮询（15 秒一次），返回停止函数。
 *
 * 用返回值而不是在内部持有定时器：调用方是根组件，只可能有一处启动，
 * 返回值让「什么时候初始化、什么时候停止」都留在组件生命周期里。
 */
export function startHealthPolling(intervalMs = 15_000) {
  const tick = async () => {
    apiOnline.value = await checkApiHealth()
    void refreshPendingJobs()
  }
  void tick()
  const timer = window.setInterval(() => void tick(), intervalMs)
  return () => window.clearInterval(timer)
}

/** 读取 API 在线状态与任务角标。 */
export function useApiStatus() {
  return { apiOnline, pendingJobCount, refreshPendingJobs, markApiOffline }
}
