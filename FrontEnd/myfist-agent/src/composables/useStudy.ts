import { ref } from 'vue'
import { checkInStudy, getStudySummary } from '../services/api'
import type { StudySummary } from '../services/api'
import { showToast } from './useToast'

/** 学习打卡：今日统计与打卡动作。 */
export function useStudy() {
  const studySummary = ref<StudySummary | null>(null)

  async function loadStudySummary() {
    try {
      studySummary.value = await getStudySummary()
    } catch {
      // 打卡数据不可用时保持空状态，不影响其他功能。
    }
  }

  async function recordCheckin(minutes: number, note?: string) {
    try {
      studySummary.value = await checkInStudy(minutes, note)
      showToast(minutes > 0 ? `今日学习 ${minutes} 分钟，已打卡。` : '今日已打卡。')
    } catch (error) {
      showToast(error instanceof Error ? error.message : '打卡失败。')
    }
  }

  return { studySummary, loadStudySummary, recordCheckin }
}
