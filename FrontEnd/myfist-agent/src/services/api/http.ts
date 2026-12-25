// 请求层：地址拼接、错误解析、超时与取消只在这里实现一次。
//
// 其余业务模块一律通过本文件发请求，不要再各自调用 fetch；
// 新增横切行为（令牌、重试、401）改这里就够了。

import { markSessionRequiresLogin } from '../authState'

// 默认同源：发布后前端由内嵌 Kestrel 直接托管；Vite 开发服务器通过 vite.config.ts 的 /api 代理转发。
// 桌面 Tauri 壳会把基地址指向 Rust 本地反向代理（令牌由代理注入，渲染进程不可见）。
// 如需连接其他主机，可设置 VITE_API_BASE_URL（例如 http://192.168.1.10:5056）。
const desktopApiBase = (globalThis as { __ZHIJIAN_API_BASE__?: string }).__ZHIJIAN_API_BASE__ ?? ''
const apiBaseUrl = (desktopApiBase || import.meta.env.VITE_API_BASE_URL || '').replace(/\/+$/, '')
/** 给需要自己拼 URL 的组件（视频播放等）用，避免各自重复读一次环境变量。 */
export { apiBaseUrl }

export async function getErrorMessage(response: Response) {
  try {
    const body = await response.json() as {
      error?: string
      detail?: string
      title?: string
      message?: string
      errors?: string[]
    }
    // 插件安装/操作类接口把具体原因放在 errors 数组里，逐条展示比“安装失败”有用得多。
    if (body.errors?.length) return `${body.message ?? body.error ?? '请求失败'}：${body.errors.join('；')}`
    return body.error || body.message || body.detail || body.title || `请求失败（${response.status}）`
  } catch {
    return `请求失败（${response.status}）`
  }
}

/**
 * 请求层：地址拼接、错误解析、超时与取消只在这里实现一次。
 *
 * <p>
 * 之前 116 处 `fetch` 各自重复同一段 `if (!response.ok)`，导致任何横切行为
 * （超时、取消、401、请求头）都要改一百多处。新代码一律走 `request` / `requestVoid`；
 * 上传分片、流式响应这类需要拿到原始响应体的场景用 `sendRequest`。
 * </p>
 */
const defaultRequestTimeoutMs = 60_000

/** `request` 的扩展选项：除标准 `RequestInit` 外可用毫秒级超时。 */
export interface ApiRequestOptions extends RequestInit {
  /** 超时毫秒数；`0` 表示不设超时（大文件上传/下载用）。默认 60 秒。 */
  timeoutMs?: number
}

/** 发请求并返回原始响应（不做 `ok` 检查）；需要流式或 Blob 时用它。 */
export async function sendRequest(path: string, options: ApiRequestOptions = {}): Promise<Response> {
  const { timeoutMs = defaultRequestTimeoutMs, signal, ...init } = options
  const controller = new AbortController()
  const timer = timeoutMs > 0
    ? setTimeout(() => controller.abort(new DOMException(`请求超时（${timeoutMs}ms）`, 'TimeoutError')), timeoutMs)
    : null

  const forwardAbort = () => controller.abort(signal?.reason)
  if (signal) {
    if (signal.aborted) forwardAbort()
    else signal.addEventListener('abort', forwardAbort, { once: true })
  }

  try {
    const response = await fetch(path.startsWith('http') ? path : `${apiBaseUrl}${path}`, { ...init, signal: controller.signal })
    // 网页登录会话过期或未登录：交回 AuthGate 重新查询状态并展示登录页。
    // /api/auth/* 自身的 401（如账号密码错误）不触发，避免登录页被重置。
    if (response.status === 401 && !path.startsWith('/api/auth/')) markSessionRequiresLogin()
    return response
  } catch (error) {
    // AbortSignal.timeout 的 reason 与外部取消要能区分：前者是超时，后者是用户主动停止。
    if (controller.signal.aborted && controller.signal.reason instanceof Error) throw controller.signal.reason
    throw error
  } finally {
    if (timer) clearTimeout(timer)
    if (signal) signal.removeEventListener('abort', forwardAbort)
  }
}

/** 请求并解析 JSON。 */
export async function request<T>(path: string, options: ApiRequestOptions = {}): Promise<T> {
  const response = await sendRequest(path, options)
  if (!response.ok) throw new Error(await getErrorMessage(response))
  return await response.json() as T
}

/** 请求但不关心响应体（删除、轮换等返回 204/空体的接口）。 */
export async function requestVoid(path: string, options: ApiRequestOptions = {}): Promise<void> {
  const response = await sendRequest(path, options)
  if (!response.ok) throw new Error(await getErrorMessage(response))
}

/** 请求并返回 Blob（下载）。 */
export async function requestBlob(path: string, options: ApiRequestOptions = {}): Promise<Blob> {
  const response = await sendRequest(path, options)
  if (!response.ok) throw new Error(await getErrorMessage(response))
  return await response.blob()
}

export async function checkApiHealth(): Promise<boolean> {
  try {
    // 健康检查自己需要更短的超时：默认 60 秒会让“后端已经没了”依然当成“在线”。
    const response = await sendRequest('/api/health', { timeoutMs: 4000 })
    return response.ok
  } catch {
    return false
  }
}
