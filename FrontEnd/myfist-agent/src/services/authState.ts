import { ref } from 'vue'

/**
 * 网页管理员认证状态（模块级单例）。
 *
 * 桌面客户端由 Tauri 本地代理注入 X-Api-Token，不需要登录页；
 * 服务端部署首次使用访问密钥初始化管理员账号，此后通过账号密码登录。
 */
export type AuthPhase = 'checking' | 'authenticated' | 'login' | 'unavailable'

/** 当前认证阶段；AuthGate 据此决定渲染登录页还是主界面。 */
export const authPhase = ref<AuthPhase>('checking')

/** 管理员账号是否已经初始化（false 时登录页展示首次初始化注册流程）。 */
export const adminInitialized = ref(false)

/** 当前登录管理员昵称；用于主界面默认显示名。 */
export const adminNickname = ref<string | null>(null)

/** 当前部署是否允许网页初始化管理员账号并登录。 */
export const webLoginAvailable = ref(false)

/** 当前浏览器是否持有有效的网页登录会话（用于显示退出按钮）。 */
export const webSessionActive = ref(false)

/** 会话失效等提示，显示在登录页上。 */
export const authNotice = ref<string | null>(null)

/** 递增该值会触发 AuthGate 重新查询认证状态。 */
export const authRefreshToken = ref(0)

/**
 * 任意受保护的 /api 请求返回 401 时调用：切回「验证中」并重新查询状态。
 * 只处理主界面阶段，避免登录页自身的失败请求反复触发。
 */
export function markSessionRequiresLogin(): void {
  if (authPhase.value !== 'authenticated') return
  authNotice.value = '登录状态已失效，请重新登录。'
  authPhase.value = 'checking'
  authRefreshToken.value += 1
}

/** 清除登录页上的提示信息。 */
export function clearAuthNotice(): void {
  authNotice.value = null
}
