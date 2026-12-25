import { request, requestVoid } from './http'

// 网页管理员认证：仅在服务端部署（配置了 Server:ApiToken / MAF_SERVER_TOKEN）时可用。
// 首次使用访问密钥初始化管理员账号，之后使用账号密码登录。
// 桌面客户端由 Tauri 本地代理注入 X-Api-Token，不需要调用这些接口。

/** 当前浏览器的网页登录状态。 */
export interface WebAuthStatus {
  /** 本次进程是否启用了 /api 访问闸门。 */
  securityEnabled: boolean
  /** 当前请求是否已通过（有效令牌或有效网页会话）。 */
  authenticated: boolean
  /** 是否允许使用服务端长期密钥初始化管理员账号并开放网页登录。 */
  loginAvailable: boolean
  /** 当前请求是否携带有效的网页会话 Cookie。 */
  sessionActive: boolean
  /** 管理员账号是否已经初始化。 */
  adminInitialized: boolean
  /** 已认证时的管理员昵称，用于界面默认显示名；匿名或桌面无账号时为 null。 */
  nickname: string | null
}

/** 登录或初始化成功响应。 */
export interface WebLoginResult {
  authenticated: boolean
  expiresAt: string
  nickname?: string | null
}

/** 管理员注册参数。 */
export interface AdminRegistration {
  /** 服务端访问密钥，仅用于首次初始化校验。 */
  key: string
  /** 管理员昵称。 */
  nickname: string
  /** 登录账号。 */
  username: string
  /** 登录密码。 */
  password: string
}

/** 读取网页认证状态；该端点本身免令牌。 */
export async function getWebAuthStatus(): Promise<WebAuthStatus> {
  return await request<WebAuthStatus>('/api/auth/status', { timeoutMs: 5000 })
}

/** 首次初始化前校验访问密钥，不创建账号与会话。 */
export async function verifyBootstrapKey(key: string): Promise<void> {
  await request<{ valid: boolean }>('/api/auth/bootstrap/verify-key', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ key })
  })
}

/** 用访问密钥初始化管理员账号，成功后服务端写入会话 Cookie。 */
export async function registerAdmin(
  registration: AdminRegistration
): Promise<WebLoginResult> {
  return await request<WebLoginResult>('/api/auth/bootstrap/register', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(registration)
  })
}

/** 使用管理员账号密码登录，成功后服务端写入 HttpOnly 会话 Cookie。 */
export async function webLogin(
  username: string,
  password: string
): Promise<WebLoginResult> {
  return await request<WebLoginResult>('/api/auth/login', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username, password })
  })
}

/** 退出当前网页登录会话。 */
export async function webLogout(): Promise<void> {
  await requestVoid('/api/auth/logout', { method: 'POST' })
}
