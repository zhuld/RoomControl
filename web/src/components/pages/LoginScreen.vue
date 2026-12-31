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
import CanvasNest from '../ui/CanvasNest.vue'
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
  <main class="login-screen">
    <CanvasNest />
    <section class="login-shell">
      <div class="login-intro">
        <div class="row">
          <BrandLogo class="login-brand" :logo-data-url="branding.logoDataUrl" :label="branding.displayName" />
          <span class="brand-copy">
            <strong>{{ branding.displayName }}</strong>
            <span>{{ branding.subtitle || 'ROOM CONTROL PLATFORM' }}</span>
          </span>
        </div>

        <ul class="login-features">
          <li class="login-feature">
            <UiIcon name="connection" :size="16" />
            <div><strong>实时状态</strong><span>中控连接与 Join 回报通过实时通道同步。</span></div>
          </li>
          <li class="login-feature">
            <UiIcon name="shield" :size="16" />
            <div><strong>受控操作</strong><span>高风险指令可要求二次确认，角色权限即时生效。</span></div>
          </li>
          <li class="login-feature">
            <UiIcon name="audit" :size="16" />
            <div><strong>可追溯</strong><span>每次下发都有会话回执，服务端保留操作记录。</span></div>
          </li>
        </ul>
      </div>

      <div class="login-card">
        <div>
          <h2>登录平台</h2>
          <p class="panel-sub">使用管理员分配的账号进入。</p>
        </div>
        <form class="login-form" @submit.prevent="login">
          <label class="field">
            用户名
            <input name="username" v-model="username" class="input" :maxlength="MAX_USERNAME_LENGTH"
              autocomplete="off" required />
          </label>
          <div class="login-role">
            <strong>提示</strong>
            <span>请联系管理员确认账号权限</span>
          </div>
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
        <p class="login-footnote">账号由管理员分配；连续失败会触发登录限制。</p>
      </div>
    </section>
  </main>
</template>
