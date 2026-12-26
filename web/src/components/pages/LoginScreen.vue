<script setup lang="ts">
import { ref } from 'vue'
import { ApiError, readJson, request, toErrorMessage } from '../../api'
import {
  MAX_PASSWORD_LENGTH,
  MAX_USERNAME_LENGTH,
  // Branding 类型：限定Branding可用的数据形状或取值。
  type Branding,
  // CurrentUser 类型：限定Current User可用的数据形状或取值。
  type CurrentUser,
} from '../../types'
import BrandLogo from '../ui/BrandLogo.vue'
import CanvasNest from '../ui/CanvasNest.vue'
import UiIcon from '../ui/UiIcon.vue'

// 登录页自行管理表单与请求，成功后把会话身份交给根组件继续加载站点数据。
defineProps<{ branding: Branding }>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // authenticated 字段：存放authenticated对应的状态、配置或业务数据。
  authenticated: [user: CurrentUser]
}>()

// username 常量：保存username的响应式界面状态。
const username = ref('')
// password 常量：保存password的响应式界面状态。
const password = ref('')
// showPassword 常量：保存show Password的响应式界面状态。
const showPassword = ref(false)
// busy 常量：表示对应条件是否成立或功能是否启用。
const busy = ref(false)
// errorMessage 常量：保存当前操作或请求的错误提示。
const errorMessage = ref('')

// 登录接口的 401 表示账号或密码无效，通用提示容易误导为会话过期。
function loginFailureMessage(error: unknown) {
  return error instanceof ApiError && error.status === 401
    ? new Error('用户名或密码错误，请与系统管理员联系。')
    : error
}

// login：处理与login相关的输入并更新或返回调用方所需状态。
async function login() {
  busy.value = true
  errorMessage.value = ''
  try {
    await request('/api/auth/login', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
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
    // me 常量：保存me的当前状态或计算值。
    const me = await readJson<CurrentUser>('/api/auth/me')
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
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
