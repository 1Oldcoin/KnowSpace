import { ref } from 'vue'
import { defaultChatToolOptions, getAgentInfo } from '../services/api'
import type { AgentSettings, ChatToolOptions } from '../services/api'

/**
 * 问答页的单轮工具开关。
 *
 * 与设置页的全局偏好分离：设置页保存的是「默认」，本页开关是「这一次提问」。
 * 未手动调整过时沿用设置页偏好；手动调整后写入 localStorage 并优先采用，
 * 这样下次打开应用仍是用户上次在问答页选的那套。
 */
const STORAGE_KEY = 'myfirstmafagent.chatToolOptions'

/** 从 localStorage 读取用户手动选过的开关；没有或损坏时返回 null。 */
function readStoredChatToolOptions(): Required<ChatToolOptions> | null {
  try {
    const raw = window.localStorage.getItem(STORAGE_KEY)
    if (!raw) return null
    const parsed = JSON.parse(raw) as Partial<ChatToolOptions>
    return {
      enableToolCalling: typeof parsed.enableToolCalling === 'boolean' ? parsed.enableToolCalling : defaultChatToolOptions.enableToolCalling,
      enableWebSearch: typeof parsed.enableWebSearch === 'boolean' ? parsed.enableWebSearch : defaultChatToolOptions.enableWebSearch,
      enableFileAccess: typeof parsed.enableFileAccess === 'boolean' ? parsed.enableFileAccess : defaultChatToolOptions.enableFileAccess,
    }
  } catch {
    return null
  }
}

/** 问答页工具开关：状态、可用性探测与「从设置页继承默认值」。 */
export function useChatToolOptions() {
  const stored = readStoredChatToolOptions()
  const chatToolOptions = ref<Required<ChatToolOptions>>(stored ?? { ...defaultChatToolOptions })
  const chatToolOptionsCustomized = ref(stored !== null)
  const chatToolsAvailable = ref(true)

  /** 用户在本页改了开关：记住选择，此后不再被设置页的偏好覆盖。 */
  function updateChatToolOptions(options: Required<ChatToolOptions>) {
    chatToolOptions.value = options
    chatToolOptionsCustomized.value = true
    try {
      window.localStorage.setItem(STORAGE_KEY, JSON.stringify(options))
    } catch {
      // 隐私模式下 localStorage 不可写，开关仍在本页生效。
    }
  }

  /** 设置页保存过偏好时，让问答页的初始开关与之保持一致。 */
  function inheritChatToolOptions(agent: AgentSettings | undefined) {
    if (chatToolOptionsCustomized.value || !agent) return
    chatToolOptions.value = {
      enableToolCalling: agent.enableToolCalling,
      enableWebSearch: agent.enableWebSearch,
      enableFileAccess: agent.enableFileAccess,
    }
  }

  /** 全局总闸关闭时 registry 不提供任何工具，前端对应置灰。 */
  async function loadChatToolAvailability() {
    try {
      const info = await getAgentInfo()
      chatToolsAvailable.value = info.toolCallingEnabled
    } catch {
      chatToolsAvailable.value = true
    }
  }

  return {
    chatToolOptions,
    chatToolOptionsCustomized,
    chatToolsAvailable,
    updateChatToolOptions,
    inheritChatToolOptions,
    loadChatToolAvailability,
  }
}
