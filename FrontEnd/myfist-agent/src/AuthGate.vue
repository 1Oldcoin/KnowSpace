<script setup lang="ts">
import { onMounted, watch } from 'vue'
import App from './App.vue'
import WebLoginView from './components/WebLoginView.vue'
import { getWebAuthStatus } from './services/api'
import {
  adminInitialized,
  adminNickname,
  authPhase,
  authRefreshToken,
  clearAuthNotice,
  webLoginAvailable,
  webSessionActive
} from './services/authState'

/**
 * 查询后端认证状态并决定渲染登录页还是主界面。
 *
 * 桌面客户端由 Tauri 代理注入 X-Api-Token，状态直接返回 authenticated；
 * 服务端部署未登录时返回 login，前端据此展示登录页或首次初始化注册流程。
 */
async function resolveAuth(): Promise<void> {
  authPhase.value = 'checking'
  try {
    const status = await getWebAuthStatus()
    webLoginAvailable.value = status.loginAvailable
    webSessionActive.value = status.sessionActive
    adminInitialized.value = status.adminInitialized
    adminNickname.value = status.nickname ?? null

    if (status.authenticated) {
      clearAuthNotice()
      authPhase.value = 'authenticated'
      return
    }

    authPhase.value = status.loginAvailable ? 'login' : 'unavailable'
  } catch {
    // 后端尚未就绪（桌面冷启动等）：先按已登录渲染主界面，App 自己会显示离线状态。
    // 后端就绪后若需要网页登录，受保护请求返回 401 会触发重新检查并切到登录页。
    webLoginAvailable.value = false
    webSessionActive.value = false
    authPhase.value = 'authenticated'
  }
}

/** 登录或初始化成功后进入主界面；App 卸载再挂载会重新加载数据。 */
function onAuthenticated(nickname?: string | null): void {
  clearAuthNotice()
  webLoginAvailable.value = true
  webSessionActive.value = true
  adminInitialized.value = true
  if (nickname !== undefined) adminNickname.value = nickname ?? null
  authPhase.value = 'authenticated'
}

onMounted(() => {
  void resolveAuth()
})

watch(authRefreshToken, () => {
  void resolveAuth()
})
</script>

<template>
  <div v-if="authPhase === 'checking'" class="auth-gate-checking">正在验证访问权限…</div>
  <WebLoginView
    v-else-if="authPhase === 'login' || authPhase === 'unavailable'"
    :login-available="authPhase === 'login'"
    @authenticated="onAuthenticated"
    @retry="resolveAuth"
  />
  <App v-else />
</template>

<style scoped>
.auth-gate-checking {
  min-height: 100vh;
  display: grid;
  place-items: center;
  color: #89938e;
  background: var(--canvas);
  font-size: 12px;
}
</style>
