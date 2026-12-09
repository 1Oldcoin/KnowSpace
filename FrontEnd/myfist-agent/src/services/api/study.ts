import { request } from './http'

// 学习打卡与统计。数据量小，只需要最简单的 GET/POST。

export interface StudyCheckinDay {
  date: string
  minutes: number
  note?: string | null
}

export interface StudySummary {
  todayCheckedIn: boolean
  currentStreak: number
  longestStreak: number
  totalDays: number
  todayMinutes: number
  thisWeekMinutes: number
  days: StudyCheckinDay[]
  week: StudyCheckinDay[]
}

export async function getStudySummary(days = 30): Promise<StudySummary> {
  return await request<StudySummary>(`/api/study/checkins?days=${days}`)
}

export async function checkInStudy(minutes: number, note?: string): Promise<StudySummary> {
  return await request<StudySummary>('/api/study/checkins', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ minutes, note }),
  })
}

/**
 * 日历弹窗用：取 [from, to] 内**确实有打卡**的日期（后端不补零）。
 * 与 getStudySummary 的区别是这里给的是显式区间而不是「最近 N 天」，所以可以自由翻月。
 */
export async function getStudyCheckinRange(from: string, to: string): Promise<StudyCheckinDay[]> {
  const params = new URLSearchParams({ from, to })
  return await request<StudyCheckinDay[]>(`/api/study/checkins/range?${params.toString()}`)
}
