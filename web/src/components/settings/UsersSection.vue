<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { copyTextNotice } from '../../lib/clipboard'
import { confirmAction } from '../../lib/confirm'
import { formatDateTime } from '../../lib/format'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import {
  MAX_PASSWORD_LENGTH,
  MAX_USERNAME_LENGTH,
  MIN_ADMIN_PASSWORD_LENGTH,
  MIN_PASSWORD_LENGTH,
  // CurrentUser 类型：限定Current User可用的数据形状或取值。
  type CurrentUser,
  // User 类型：限定User可用的数据形状或取值。
  type User,
  // UserRole 类型：限定User Role可用的数据形状或取值。
  type UserRole,
  userRoles,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 用户列表与表单；删除操作统一走确认框。
const props = defineProps<{
  // currentUser 字段：存放current User对应的状态、配置或业务数据。
  currentUser: CurrentUser
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
}>()

// busy 常量：表示对应条件是否成立或功能是否启用。
const busy = ref(false)
// loading 常量：指示相应异步操作是否正在进行。
const loading = ref(false)
// loadError 常量：保存当前操作或请求的错误提示。
const loadError = ref('')
// users 常量：保存users的响应式界面状态。
const users = ref<User[]>([])
// showForm 常量：保存show Form的响应式界面状态。
const showForm = ref(false)
// editingId 常量：保存关联对象的唯一标识。
const editingId = ref<string | null>(null)

// form 常量：保存form的当前状态或计算值。
const form = reactive({
  // username 字段：存放username对应的状态、配置或业务数据。
  username: '',
  // password 字段：存放password对应的状态、配置或业务数据。
  password: '',
  // role 字段：存放role对应的状态、配置或业务数据。
  role: 'viewer' as UserRole,
  // isActive 字段：表示对应条件是否成立或功能是否启用。
  isActive: true,
})

// editForm 常量：保存edit Form的当前状态或计算值。
const editForm = reactive({
  // id 字段：存放关联对象的唯一标识。
  id: '',
  // username 字段：存放username对应的状态、配置或业务数据。
  username: '',
  // password 字段：存放password对应的状态、配置或业务数据。
  password: '',
  // role 字段：存放role对应的状态、配置或业务数据。
  role: 'viewer' as UserRole,
  // isActive 字段：表示对应条件是否成立或功能是否启用。
  isActive: true,
})

// roleOptions 常量：保存界面选项及展示元数据。
const roleOptions = computed(() => userRoles)
// roleSelectOptions 常量：保存界面选项及展示元数据。
const roleSelectOptions = computed(() =>
  roleOptions.value.map((role) => ({ value: role.value, label: role.label })),
)
// canManageUsers 常量：表示对应条件是否成立或功能是否启用。
const canManageUsers = computed(() => props.currentUser.role === 'admin')
// 服务端禁止修改当前账号的角色或禁用自己，编辑弹窗同样锁定这两项。
const editingSelf = computed(
  () => Boolean(editingId.value) && editForm.username === props.currentUser.username,
)
// selectedRole 常量：保存当前选中项或应用状态。
const selectedRole = computed(() =>
  userRoles.find((role) => role.value === (editingId.value ? editForm.role : form.role)),
)

// 新增用户时用户名必须唯一，编辑时用户名不可修改。
const duplicateUsername = computed(() => {
  if (editingId.value) return ''
  // name 常量：保存name的当前状态或计算值。
  const name = form.username.trim()
  return name && users.value.some((user) => user.username === name) ? name : ''
})

// 两组表单共用模板输入项，计算属性把读写路由到当前编辑模式。
const editingUsername = computed({
  // get 字段：存放get对应的状态、配置或业务数据。
  get: () => (editingId.value ? editForm.username : form.username),
  // set 字段：存放set对应的状态、配置或业务数据。
  set: (value: string) => {
    if (editingId.value) editForm.username = value
    else form.username = value
  },
})
// editingPassword 常量：根据依赖状态实时派生editing Password。
const editingPassword = computed({
  // get 字段：存放get对应的状态、配置或业务数据。
  get: () => (editingId.value ? editForm.password : form.password),
  // set 字段：存放set对应的状态、配置或业务数据。
  set: (value: string) => {
    if (editingId.value) editForm.password = value
    else form.password = value
  },
})
// editingRole 常量：根据依赖状态实时派生editing Role。
const editingRole = computed({
  // get 字段：存放get对应的状态、配置或业务数据。
  get: () => (editingId.value ? editForm.role : form.role),
  // set 字段：存放set对应的状态、配置或业务数据。
  set: (value: UserRole) => {
    if (editingId.value) editForm.role = value
    else form.role = value
  },
})
// 管理员权限更大，密码下限与服务端保持一致。
const minimumPasswordLength = computed(() =>
  editingRole.value === 'admin' ? MIN_ADMIN_PASSWORD_LENGTH : MIN_PASSWORD_LENGTH,
)
// editingIsActive 常量：保存当前选中项或应用状态。
const editingIsActive = computed({
  // get 字段：存放get对应的状态、配置或业务数据。
  get: () => (editingId.value ? editForm.isActive : form.isActive),
  // set 字段：存放set对应的状态、配置或业务数据。
  set: (value: boolean) => {
    if (editingId.value) editForm.isActive = value
    else form.isActive = value
  },
})

// loadUsers：读取所需数据并返回调用方需要的结果。
async function loadUsers() {
  loading.value = true
  loadError.value = ''
  try {
    users.value = await readJson<User[]>('/api/users')
  } catch (error) {
    loadError.value = toErrorMessage(error)
  } finally {
    loading.value = false
  }
}

// openCreateForm：处理与open Create Form相关的输入并更新或返回调用方所需状态。
function openCreateForm() {
  showForm.value = true
  editingId.value = null
  form.username = ''
  form.password = ''
  form.role = 'viewer'
  form.isActive = true
}

// openEditForm：处理与open Edit Form相关的输入并更新或返回调用方所需状态。
function openEditForm(user: User) {
  showForm.value = true
  editingId.value = user.id
  editForm.id = user.id
  editForm.username = user.username
  editForm.password = ''
  editForm.role = user.role
  editForm.isActive = user.isActive
}

// closeForm：处理与close Form相关的输入并更新或返回调用方所需状态。
function closeForm() {
  showForm.value = false
  editingId.value = null
}

// saveUser：处理与save User相关的输入并更新或返回调用方所需状态。
async function saveUser() {
  if (editingId.value) {
    await updateUser()
  } else {
    await createUser()
  }
}

// createUser：创建或添加相应数据并返回结果。
async function createUser() {
  if (!form.username.trim() || !form.password) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '用户名和密码均为必填项。', isError: true })
    return
  }
  if (duplicateUsername.value) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `用户“${duplicateUsername.value}”已存在，请使用其他用户名。`, isError: true })
    return
  }

  busy.value = true
  try {
    await request('/api/users', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({
        // username 字段：存放username对应的状态、配置或业务数据。
        username: form.username.trim(),
        // password 字段：存放password对应的状态、配置或业务数据。
        password: form.password,
        // role 字段：存放role对应的状态、配置或业务数据。
        role: form.role,
        // isActive 字段：表示对应条件是否成立或功能是否启用。
        isActive: form.isActive,
      }),
    })
    // closeForm 方法：执行该对象的close Form操作并更新或返回所需状态。
    closeForm()
    await loadUsers()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '用户已创建。', isError: false })
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// updateUser：处理与update User相关的输入并更新或返回调用方所需状态。
async function updateUser() {
  if (!editingId.value) return

  busy.value = true
  try {
    await request(`/api/users/${editingId.value}`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({
        // password 字段：存放password对应的状态、配置或业务数据。
        password: editForm.password || undefined,
        // role 字段：存放role对应的状态、配置或业务数据。
        role: editForm.role,
        // isActive 字段：表示对应条件是否成立或功能是否启用。
        isActive: editForm.isActive,
      }),
    })
    // closeForm 方法：执行该对象的close Form操作并更新或返回所需状态。
    closeForm()
    await loadUsers()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '用户已更新。', isError: false })
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// requestDelete：处理与request Delete相关的输入并更新或返回调用方所需状态。
async function requestDelete(user: User) {
  // 服务端同样禁止删除当前账号；前端提前提示以避免无效请求。
  if (user.username === props.currentUser.username) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '不能删除当前登录的用户。', isError: true })
    return
  }
  // confirmed 常量：保存confirmed的当前状态或计算值。
  const confirmed = await confirmAction(`确定要删除用户“${user.username}”吗？此操作无法撤销。`, {
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '确认删除用户',
    // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
    actionLabel: '确认删除',
    // tone 字段：存放tone对应的状态、配置或业务数据。
    tone: 'danger',
  })
  if (!confirmed) return

  busy.value = true
  try {
    await request(`/api/users/${user.id}`, { method: 'DELETE' })
    await loadUsers()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `用户“${user.username}”已删除。`, isError: false })
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// roleClass：处理与role Class相关的输入并更新或返回调用方所需状态。
function roleClass(role: UserRole) {
  return `is-${role === 'admin' ? 'admin' : role === 'operator' ? 'operator' : 'viewer'}`
}

// copyValue：处理与copy Value相关的输入并更新或返回调用方所需状态。
async function copyValue(value: string, label: string) {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('notify', await copyTextNotice(value, label))
}

// toggleActive：切换相应状态并更新派生界面。
async function toggleActive(user: User) {
  busy.value = true
  try {
    await request(`/api/users/${user.id}`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ role: user.role, isActive: !user.isActive }),
    })
    await loadUsers()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `用户“${user.username}”已${user.isActive ? '禁用' : '启用'}。`, isError: false })
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// userMenuItems：处理与user Menu Items相关的输入并更新或返回调用方所需状态。
function userMenuItems(user: User): MenuItem[] {
  // isSelf 常量：表示对应条件是否成立或功能是否启用。
  const isSelf = user.username === props.currentUser.username
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'edit',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '编辑用户',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'edit',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canManageUsers.value || busy.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => openEditForm(user),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'toggle',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: user.isActive ? '禁用账号' : '启用账号',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'shield',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canManageUsers.value || isSelf || busy.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void toggleActive(user),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制用户名',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(user.username, '用户名'),
    },
    menuSeparator('sep-delete'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'delete',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '删除用户',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'x',
      // danger 字段：存放danger对应的状态、配置或业务数据。
      danger: true,
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canManageUsers.value || isSelf || busy.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => requestDelete(user),
    },
  ]
}

onMounted(() => {
  void loadUsers()
})
</script>

<template>
  <div class="workspace-inner">
    <div class="automation-layout">
      <div class="panel-toolbar">
        <div class="row row-wrap">
          <span class="text-sm muted">{{ users.length }} 个账号</span>
          <span v-if="loading" class="loading-inline"><span class="spinner"></span>正在读取…</span>
          <span v-else class="text-xs muted">角色变更在下次请求时立即生效</span>
        </div>
        <div class="row">
          <button type="button" class="btn btn-quiet btn-sm" :disabled="loading" @click="loadUsers">
            <UiIcon name="refresh" :size="14" />刷新
          </button>
          <button v-if="canManageUsers" type="button" class="btn btn-primary btn-sm" @click="openCreateForm">
            <UiIcon name="plus" :size="14" />添加用户
          </button>
        </div>
      </div>

      <div v-if="loadError" class="banner is-danger user-load-error" role="alert">
        <UiIcon name="alert" :size="16" />
        <div>
          <strong>用户列表读取失败</strong>
          <p>{{ loadError }}</p>
        </div>
        <button type="button" class="btn btn-quiet btn-sm" :disabled="loading" @click="loadUsers">重试</button>
      </div>
      <div v-if="users.length">
        <div class="main-table-head user-table">
          <div>用户名</div>
          <div>角色</div>
          <div>状态</div>
          <div>创建时间</div>
          <div class="table-actions">操作</div>
        </div>
        <div class="table-wrap room-table-wrap">
          <ContextMenu v-for="user in users" :key="user.id" :items="userMenuItems(user)"
            :label="`用户 ${user.username} 快捷操作`">
            <div class="main-table-body user-table">
              <div>
                <span :class="user.username === currentUser.username? 'is-strong' : ''">{{ user.username }}</span>

              </div>
              <div>
                <span class="role-badge" :class="roleClass(user.role)">{{ user.roleDisplayName }}</span>
              </div>
              <div>
                <StatusPill :tone="user.isActive ? 'success' : 'neutral'" :label="user.isActive ? '启用' : '禁用'" dot />
              </div>
              <span class="text-xs muted">{{ formatDateTime(user.createdAt) }}</span>

              <div class="table-actions">
                <button v-if="canManageUsers" class="btn btn-quiet btn-sm" @click="openEditForm(user)">
                  编辑
                </button>
                <button v-if="canManageUsers && user.username !== currentUser.username"
                  class="btn btn-quiet btn-sm" @click="toggleActive(user)">
                  {{ user.isActive ? '禁用' : '启用' }}
                </button>
                <button v-if="canManageUsers && user.username !== currentUser.username"
                  class="btn btn-danger-quiet btn-sm" @click="requestDelete(user)">
                  删除
                </button>
              </div>
            </div>
          </ContextMenu>
        </div>
      </div>
      <EmptyState v-else-if="!loading && !loadError" icon="user" title="还没有账号" description="添加管理员、操作员或观看员，并分配最小必要权限。">
        <button v-if="canManageUsers" type="button" class="btn btn-primary btn-sm empty-action" @click="openCreateForm">
          添加用户
        </button>
      </EmptyState>

      <div v-if="showForm" class="dialog-overlay" @click.self="closeForm" @keydown.esc.stop.prevent="closeForm">
        <section class="dialog" role="dialog" aria-modal="true" aria-labelledby="user-form-title">
          <h2 id="user-form-title">{{ editingId ? '编辑用户' : '添加用户' }}</h2>
          <form class="user-form" @submit.prevent="saveUser">
            <div class="dialog-body form-grid">
              <label class="field">
                用户名
                <input name="username" autocomplete="off" v-model="editingUsername" class="input"
                  placeholder="例如：operator01" :maxlength="MAX_USERNAME_LENGTH" :disabled="Boolean(editingId)"
                  required />
                <span v-if="duplicateUsername" class="form-note is-error">该用户名已存在，请换一个名称</span>
              </label>
              <label class="field">
                密码
                <input name="password" v-model="editingPassword" class="input" type="password"
                  :placeholder="editingId ? '留空表示不修改密码' : '设置初始密码'" :minlength="minimumPasswordLength"
                  :maxlength="MAX_PASSWORD_LENGTH" />
                <span class="form-note">
                  {{ editingRole === 'admin' ? '管理员密码至少 12 个字符' : '密码至少 8 个字符' }}
                </span>
              </label>
              <div class="field">
                角色
                <SelectField v-model="editingRole" :options="roleSelectOptions" label="角色" :disabled="editingSelf" />
              </div>
              <label class="checkbox">
                <input name="isActive" v-model="editingIsActive" type="checkbox" :disabled="editingSelf" />
                账号启用
              </label>
            </div>
            <p v-if="selectedRole" class="form-note">{{ selectedRole.description }}</p>
            <p v-if="editingSelf" class="form-note is-warning">
              不能修改当前登录账号的角色或禁用它，请由其他管理员操作。
            </p>
            <p v-if="editingId" class="form-note">用户名不可修改；密码留空表示保持原密码。</p>
            <p v-else class="form-note">初始密码可在首次登录后由用户自行修改。</p>
            <div class="form-actions">
              <button type="button" class="btn btn-quiet" @click="closeForm">取消</button>
              <button type="submit" class="btn btn-primary" :disabled="busy || Boolean(duplicateUsername)">
                {{ busy ? '保存中…' : '保存' }}
              </button>
            </div>
          </form>
        </section>
      </div>
    </div>
  </div>
</template>
