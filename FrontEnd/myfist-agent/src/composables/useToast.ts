import { ref } from 'vue'

/**
 * 全局轻提示。
 *
 * 放在模块作用域而不是 composable 内部：资料、笔记、问答、设置这些相互独立的
 * composable 都要往同一处弹提示，做成逐层传引用会把依赖链拉得很长。
 */
const toastMessage = ref('')
let toastTimer: ReturnType<typeof setTimeout> | undefined

/** 弹一条提示，3.4 秒后自动消失；新提示会重置计时。 */
export function showToast(message: string) {
  toastMessage.value = message
  if (toastTimer) clearTimeout(toastTimer)
  toastTimer = setTimeout(() => { toastMessage.value = '' }, 3400)
}

/** 用户点关闭：立刻收起，并取消自动消失的计时。 */
export function dismissToast() {
  if (toastTimer) clearTimeout(toastTimer)
  toastTimer = undefined
  toastMessage.value = ''
}

/** 释放计时器；应用级单例，只在根组件卸载时调用。 */
export function disposeToast() {
  if (toastTimer) clearTimeout(toastTimer)
  toastTimer = undefined
}

/** 读取轻提示状态与操作。 */
export function useToast() {
  return { toastMessage, showToast, dismissToast }
}
