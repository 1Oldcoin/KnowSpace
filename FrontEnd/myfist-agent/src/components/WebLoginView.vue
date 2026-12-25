<script setup lang="ts">
import { computed, ref } from 'vue'
import { ArrowLeft, KeyRound, Lock, RefreshCw, ShieldCheck, User } from 'lucide-vue-next'
import { registerAdmin, verifyBootstrapKey, webLogin } from '../services/api'
import { adminInitialized, authNotice, clearAuthNotice } from '../services/authState'

const props = defineProps<{
  /** 是否允许网页初始化管理员账号或登录；false 表示当前只接受桌面客户端的一次性令牌。 */
  loginAvailable: boolean
}>()

const emit = defineEmits<{
  (e: 'authenticated', nickname?: string | null): void
  (e: 'retry'): void
}>()

/** 首次初始化流程分两步：先校验访问密钥，再注册管理员资料。 */
const setupStep = ref<'key' | 'profile'>('key')

const keyInput = ref('')
/** 密钥校验通过后暂存在内存中，用于提交注册；注册完成立即清空。 */
const verifiedKey = ref('')
const nicknameInput = ref('')
const usernameInput = ref('')
const passwordInput = ref('')
const confirmPasswordInput = ref('')
const loginUsernameInput = ref('')
const loginPasswordInput = ref('')
const busy = ref(false)
const error = ref<string | null>(null)

/** 允许网页访问但管理员尚未初始化时，展示首次初始化流程。 */
const isSetup = computed(() => props.loginAvailable && !adminInitialized.value)

/** 优先展示本次提交的错误，没有时展示会话失效提示。 */
const message = computed(() => error.value ?? authNotice.value)

/** 首次初始化页脚提示。 */
const footText = computed(() =>
  isSetup.value
    ? '访问密钥仅用于首次初始化管理员账号，不会作为日常登录凭据；初始化完成后请使用账号密码登录。'
    : '登录状态保存在 HttpOnly Cookie 中，服务重启或过期后需要重新登录。'
)

/** 吞掉服务端错误时保留可读说明。 */
function errorMessage(value: unknown, fallback: string): string {
  return value instanceof Error && value.message ? value.message : fallback
}

/** 第一步：校验访问密钥，通过后进入管理员资料注册。 */
async function submitKey() {
  if (!props.loginAvailable || busy.value) return

  const key = keyInput.value.trim()
  if (!key) {
    error.value = '请输入访问密钥。'
    return
  }

  busy.value = true
  error.value = null
  try {
    await verifyBootstrapKey(key)
    verifiedKey.value = key
    keyInput.value = ''
    setupStep.value = 'profile'
  } catch (submitError) {
    error.value = errorMessage(submitError, '密钥验证失败，请稍后重试。')
  } finally {
    busy.value = false
  }
}

/** 返回密钥校验步骤并清空已暂存密钥。 */
function backToKey() {
  verifiedKey.value = ''
  setupStep.value = 'key'
  error.value = null
  passwordInput.value = ''
  confirmPasswordInput.value = ''
}

/** 第二步：注册管理员昵称、账号、密码并进入工作台。 */
async function submitRegister() {
  if (!props.loginAvailable || busy.value) return

  if (!nicknameInput.value.trim()) {
    error.value = '请输入昵称。'
    return
  }
  if (!usernameInput.value.trim()) {
    error.value = '请输入账号。'
    return
  }
  if (!passwordInput.value) {
    error.value = '请输入密码。'
    return
  }
  if (passwordInput.value !== confirmPasswordInput.value) {
    error.value = '两次输入的密码不一致。'
    return
  }

  busy.value = true
  error.value = null
  try {
    const result = await registerAdmin({
      key: verifiedKey.value,
      nickname: nicknameInput.value.trim(),
      username: usernameInput.value.trim(),
      password: passwordInput.value
    })
    verifiedKey.value = ''
    nicknameInput.value = ''
    usernameInput.value = ''
    passwordInput.value = ''
    confirmPasswordInput.value = ''
    clearAuthNotice()
    emit('authenticated', result.nickname ?? null)
  } catch (submitError) {
    error.value = errorMessage(submitError, '初始化失败，请稍后重试。')
  } finally {
    busy.value = false
  }
}

/** 已初始化后：使用管理员账号密码登录。 */
async function submitLogin() {
  if (!props.loginAvailable || busy.value) return

  const username = loginUsernameInput.value.trim()
  if (!username) {
    error.value = '请输入账号。'
    return
  }
  if (!loginPasswordInput.value) {
    error.value = '请输入密码。'
    return
  }

  busy.value = true
  error.value = null
  try {
    const result = await webLogin(username, loginPasswordInput.value)
    loginPasswordInput.value = ''
    clearAuthNotice()
    emit('authenticated', result.nickname ?? null)
  } catch (submitError) {
    error.value = errorMessage(submitError, '登录失败，请稍后重试。')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="login-page">
    <div class="login-card">
      <div class="login-brand">
        <span class="login-mark"><ShieldCheck :size="22" /></span>
        <div>
          <p class="login-kicker">知间 · 本地知识库</p>
          <h1 v-if="!loginAvailable">管理员访问</h1>
          <h1 v-else-if="!isSetup">管理员登录</h1>
          <h1 v-else-if="setupStep === 'key'">初始化管理员账号</h1>
          <h1 v-else>注册管理员账号</h1>
        </div>
      </div>

      <template v-if="loginAvailable && isSetup && setupStep === 'key'">
        <p class="login-desc">
          首次使用需要先输入服务端访问密钥（<code>Server:ApiToken</code> 或环境变量
          <code>MAF_SERVER_TOKEN</code>）。验证通过后请注册管理员昵称、账号和密码；
          之后登录改用账号密码，不再使用密钥。
        </p>

        <form class="login-form" @submit.prevent="submitKey">
          <div class="login-field">
            <label for="web-bootstrap-key">访问密钥</label>
            <div class="login-input-row">
              <KeyRound :size="16" />
              <input
                id="web-bootstrap-key"
                v-model="keyInput"
                type="password"
                autocomplete="off"
                placeholder="请输入访问密钥"
                :disabled="busy"
                autofocus
              />
            </div>
          </div>
          <p v-if="message" class="login-message" role="alert">{{ message }}</p>
          <button type="submit" class="login-submit" :disabled="busy || !keyInput.trim()">
            {{ busy ? '正在验证…' : '验证密钥并继续' }}
          </button>
        </form>
      </template>

      <template v-else-if="loginAvailable && isSetup">
        <p class="login-desc">
          访问密钥已验证。请设置管理员昵称、登录账号和密码，完成后即可使用账号密码登录。
        </p>

        <form class="login-form" @submit.prevent="submitRegister">
          <div class="login-field">
            <label for="web-bootstrap-nickname">昵称</label>
            <div class="login-input-row">
              <User :size="16" />
              <input
                id="web-bootstrap-nickname"
                v-model="nicknameInput"
                type="text"
                autocomplete="nickname"
                placeholder="界面展示的昵称"
                maxlength="32"
                :disabled="busy"
                autofocus
              />
            </div>
          </div>
          <div class="login-field">
            <label for="web-bootstrap-username">账号</label>
            <div class="login-input-row">
              <User :size="16" />
              <input
                id="web-bootstrap-username"
                v-model="usernameInput"
                type="text"
                autocomplete="username"
                placeholder="3-32 位字母、数字或下划线"
                maxlength="32"
                :disabled="busy"
              />
            </div>
          </div>
          <div class="login-field">
            <label for="web-bootstrap-password">密码</label>
            <div class="login-input-row">
              <Lock :size="16" />
              <input
                id="web-bootstrap-password"
                v-model="passwordInput"
                type="password"
                autocomplete="new-password"
                placeholder="至少 8 位"
                maxlength="128"
                :disabled="busy"
              />
            </div>
          </div>
          <div class="login-field">
            <label for="web-bootstrap-password-confirm">确认密码</label>
            <div class="login-input-row">
              <Lock :size="16" />
              <input
                id="web-bootstrap-password-confirm"
                v-model="confirmPasswordInput"
                type="password"
                autocomplete="new-password"
                placeholder="请再次输入密码"
                maxlength="128"
                :disabled="busy"
              />
            </div>
          </div>
          <p v-if="message" class="login-message" role="alert">{{ message }}</p>
          <button type="submit" class="login-submit" :disabled="busy">
            {{ busy ? '正在初始化…' : '完成初始化并进入' }}
          </button>
          <button type="button" class="login-back" :disabled="busy" @click="backToKey">
            <ArrowLeft :size="14" />返回上一步
          </button>
        </form>
      </template>

      <template v-else-if="loginAvailable">
        <p class="login-desc">
          请输入初始化时注册的管理员账号和密码。访问密钥仅用于首次初始化，不再用于日常登录。
        </p>

        <form class="login-form" @submit.prevent="submitLogin">
          <div class="login-field">
            <label for="web-login-username">账号</label>
            <div class="login-input-row">
              <User :size="16" />
              <input
                id="web-login-username"
                v-model="loginUsernameInput"
                type="text"
                autocomplete="username"
                placeholder="请输入管理员账号"
                :disabled="busy"
                autofocus
              />
            </div>
          </div>
          <div class="login-field">
            <label for="web-login-password">密码</label>
            <div class="login-input-row">
              <Lock :size="16" />
              <input
                id="web-login-password"
                v-model="loginPasswordInput"
                type="password"
                autocomplete="current-password"
                placeholder="请输入管理员密码"
                :disabled="busy"
              />
            </div>
          </div>
          <p v-if="message" class="login-message" role="alert">{{ message }}</p>
          <button type="submit" class="login-submit" :disabled="busy || !loginUsernameInput.trim() || !loginPasswordInput">
            {{ busy ? '正在登录…' : '登录' }}
          </button>
        </form>
      </template>

      <template v-else>
        <p class="login-desc">
          当前服务使用桌面客户端的一次性令牌保护，未开放网页登录。请通过桌面客户端访问；
          若要在浏览器中使用，请在服务端配置 <code>Server:ApiToken</code>（或 <code>MAF_SERVER_TOKEN</code>）后重启。
        </p>
        <button type="button" class="login-submit" @click="emit('retry')">
          <RefreshCw :size="15" />重新检查
        </button>
      </template>

      <p class="login-foot">{{ footText }}</p>
    </div>
  </div>
</template>

<style scoped>
.login-page {
  min-height: 100vh;
  display: grid;
  place-items: center;
  padding: 24px;
  background:
    radial-gradient(circle at 18% 8%, #e7f3ea 0, transparent 42%),
    radial-gradient(circle at 86% 92%, #eef4e9 0, transparent 38%),
    var(--canvas);
}

.login-card {
  width: min(100%, 430px);
  padding: 30px 28px 24px;
  border: 1px solid var(--line);
  border-radius: 18px;
  background: var(--surface);
  box-shadow: 0 18px 46px #233c2d14;
}

.login-brand {
  display: flex;
  align-items: center;
  gap: 12px;
}

.login-mark {
  width: 42px;
  height: 42px;
  display: grid;
  place-items: center;
  color: #fff;
  background: var(--green);
  border-radius: 13px 13px 13px 5px;
  box-shadow: 0 7px 16px #397c6529;
}

.login-kicker {
  margin: 0 0 3px;
  color: #9aa59e;
  font-size: 10px;
  letter-spacing: .8px;
  font-weight: 600;
}

.login-card h1 {
  margin: 0;
  color: #26342e;
  font-size: 22px;
  letter-spacing: -.6px;
  font-weight: 600;
}

.login-desc {
  margin: 18px 0 0;
  color: #7d8981;
  font-size: 12px;
  line-height: 1.75;
}

.login-desc code {
  padding: 1px 5px;
  border-radius: 4px;
  background: #f0f4ef;
  color: #4c6c59;
  font-size: 11px;
}

.login-form {
  display: grid;
  gap: 10px;
  margin-top: 20px;
}

.login-field {
  display: grid;
  gap: 6px;
}

.login-form label {
  color: #55615b;
  font-size: 11px;
  font-weight: 600;
}

.login-input-row {
  height: 42px;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 0 12px;
  border: 1px solid #dfe7e0;
  border-radius: 10px;
  background: #fff;
  transition: border-color .18s, box-shadow .18s;
}

.login-input-row:focus-within {
  border-color: #6ba184;
  box-shadow: 0 0 0 3px #9cc9ae55;
}

.login-input-row svg {
  flex: 0 0 auto;
  color: #8a9a90;
}

.login-input-row input {
  min-width: 0;
  flex: 1;
  border: 0;
  outline: 0;
  background: transparent;
  color: #33413a;
  font-size: 13px;
}

.login-submit {
  min-height: 42px;
  margin-top: 4px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  border: 0;
  border-radius: 10px;
  color: #fff;
  background: var(--green);
  font-size: 12px;
  font-weight: 600;
  box-shadow: 0 7px 16px #397c6524;
}

.login-submit:hover:not(:disabled) {
  background: var(--green-dark);
}

.login-submit:disabled {
  opacity: .55;
  cursor: not-allowed;
  box-shadow: none;
}

.login-back {
  min-height: 34px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  border: 0;
  border-radius: 9px;
  background: transparent;
  color: #6f7d75;
  font-size: 11px;
  font-weight: 600;
}

.login-back:hover:not(:disabled) {
  background: #f2f6f2;
  color: #45564c;
}

.login-back:disabled {
  opacity: .55;
  cursor: not-allowed;
}

.login-message {
  margin: 0;
  color: #b06a60;
  font-size: 11px;
  line-height: 1.6;
}

.login-foot {
  margin: 18px 0 0;
  padding-top: 14px;
  border-top: 1px solid #eef1ee;
  color: #a2aaa4;
  font-size: 10px;
  line-height: 1.6;
}
</style>
