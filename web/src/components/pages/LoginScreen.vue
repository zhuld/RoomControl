<script setup lang="ts">
import { ref } from 'vue'
import { ApiError, readJson, request, toErrorMessage } from '../../api'
import {
  MAX_PASSWORD_LENGTH,
  MAX_USERNAME_LENGTH,
  type Branding,
  type CurrentUser,
} from '../../types'
import BrandLogo from '../ui/BrandLogo.vue'
import UiIcon from '../ui/UiIcon.vue'

// 登录页自行管理表单与请求，成功后把会话身份交给根组件继续加载站点数据。
defineProps<{ branding: Branding }>()

// 登录成功后将会话身份交给根组件，由根组件加载站点数据并切换页面。
const emit = defineEmits<{
  authenticated: [user: CurrentUser]
}>()

// 表单字段与提交状态。
const username = ref('')
const password = ref('')
const showPassword = ref(false)
// 登录请求进行中时禁用提交按钮，防止重复提交。
const busy = ref(false)
// 登录失败时展示在表单内的错误提示。
const errorMessage = ref('')

// 登录接口的 401 表示账号或密码无效，通用提示容易误导为会话过期。
function loginFailureMessage(error: unknown) {
  return error instanceof ApiError && error.status === 401
    ? new Error('用户名或密码错误，请与系统管理员联系。')
    : error
}

// 提交登录请求；成功后清空密码字段并再次读取会话确认，最后通知根组件进入应用。
async function login() {
  busy.value = true
  errorMessage.value = ''
  try {
    await request('/api/auth/login', {
      method: 'POST',
      body: JSON.stringify({ username: username.value, password: password.value }),
    })
  } catch (error) {
    errorMessage.value = toErrorMessage(loginFailureMessage(error))
    busy.value = false
    return
  }

  password.value = ''
  showPassword.value = false
  try {
    // 登录接口成功后重新获取当前用户，确认 Cookie 会话已生效并取得角色信息。
    const me = await readJson<CurrentUser>('/api/auth/me')
    emit('authenticated', { username: me.username, role: me.role })
  } catch {
    // 登录接口成功但会话未生效时留在登录页，提示重新登录。
    errorMessage.value = '登录状态无效，请重试。'
    busy.value = false
  }
}
</script>

<template>
  <main class="login-screen login-screen--focus">
    <section class="login-shell">
      <aside class="login-showcase">
        <div class="login-brand-row">
          <BrandLogo class="login-brand" :logo-data-url="branding.logoDataUrl" :label="branding.displayName" />
          <div class="login-brand-copy">
            <strong>{{ branding.displayName }}</strong>
            <span>{{ branding.subtitle || '教室中控平台' }}</span>
          </div>
        </div>

        <div class="login-showcase-main">
          <span class="login-eyebrow"><i></i> ROOM CONTROL / SECURE ACCESS</span>
          <h1>让每间教室<br />保持掌控。</h1>
          <p>中控连接、指令下发、定时任务与视频录像，统一在一个工作台完成。</p>
        </div>

        <div class="login-system-grid" aria-label="平台能力概览">
          <div><strong>24/7</strong><span>实时监控</span></div>
          <div><strong>RC</strong><span>统一中控</span></div>
          <div><strong>ON</strong><span>安全会话</span></div>
        </div>
      </aside>

      <div class="login-card">
        <div class="login-card-head">
          <span class="login-card-index">ACCESS / 01</span>
          <h2>登录平台</h2>
          <p>使用管理员分配的账号进入工作区。</p>
        </div>
        <form class="login-form" @submit.prevent="login">
          <label class="field">
            用户名
            <input name="username" v-model="username" class="input" :maxlength="MAX_USERNAME_LENGTH"
              autocomplete="off" required />
          </label>
          <label class="field">
            密码
            <span class="login-password">
              <input name="password" placeholder="输入密码" v-model="password" class="input"
                :type="showPassword ? 'text' : 'password'" :maxlength="MAX_PASSWORD_LENGTH" autocomplete="current-password"
                required />
              <button type="button" class="login-password-toggle" :aria-label="showPassword ? '隐藏密码' : '显示密码'"
                :aria-pressed="showPassword" :title="showPassword ? '隐藏密码' : '显示密码'"
                @click.stop="showPassword = !showPassword">
                <UiIcon :name="showPassword ? 'eye' : 'eye-off'" :size="16" />
              </button>
            </span>
          </label>
          <span v-if="errorMessage" class="login-error" role="alert">{{ errorMessage }}</span>
          <button class="btn btn-primary btn-block" :disabled="busy">
            {{ busy ? '正在登录…' : '登录平台' }}
          </button>
        </form>
        <p class="login-footnote">账号由管理员分配，角色权限请联系管理员确认；连续失败会触发登录限制。</p>
      </div>
    </section>
  </main>
</template>
