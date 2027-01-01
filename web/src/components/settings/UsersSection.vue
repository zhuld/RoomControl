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
  type CurrentUser,
  type User,
  type UserRole,
  userRoles,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 用户列表与表单；删除操作统一走确认框。
// currentUser 用于判断管理员权限，以及禁止修改/禁用/删除当前登录账号。
const props = defineProps<{
  currentUser: CurrentUser
}>()

const emit = defineEmits<{
  notify: [payload: { message: string; isError: boolean }]
}>()

// busy 控制写操作（保存/删除/启停）；loading/loadError 描述用户列表加载状态；
// showForm 控制新增/编辑弹窗，editingId 为空表示新增，非空表示编辑对应用户。
const busy = ref(false)
const loading = ref(false)
const loadError = ref('')
const users = ref<User[]>([])
const showForm = ref(false)
const editingId = ref<string | null>(null)

// 新增用户表单：用户名、初始密码、角色（默认观看员 viewer）与启用状态。
const form = reactive({
  username: '',
  password: '',
  role: 'viewer' as UserRole,
  isActive: true,
})

// 编辑用户表单：用户名只读、密码留空表示不修改；id 保留在表单中用于提交。
const editForm = reactive({
  id: '',
  username: '',
  password: '',
  role: 'viewer' as UserRole,
  isActive: true,
})

const roleOptions = computed(() => userRoles)
const roleSelectOptions = computed(() =>
  roleOptions.value.map((role) => ({ value: role.value, label: role.label })),
)
// 只有管理员能打开新增表单并执行编辑、启停与删除；模板中据此隐藏或禁用操作。
const canManageUsers = computed(() => props.currentUser.role === 'admin')
// 服务端禁止修改当前账号的角色或禁用自己，编辑弹窗同样锁定这两项。
const editingSelf = computed(
  () => Boolean(editingId.value) && editForm.username === props.currentUser.username,
)
// 当前表单所选角色（新增或编辑模式）对应的角色元数据，用于展示说明文字。
const selectedRole = computed(() =>
  userRoles.find((role) => role.value === (editingId.value ? editForm.role : form.role)),
)

// 新增用户时用户名必须唯一，编辑时用户名不可修改。
const duplicateUsername = computed(() => {
  if (editingId.value) return ''
  const name = form.username.trim()
  return name && users.value.some((user) => user.username === name) ? name : ''
})

// 两组表单共用模板输入项，计算属性把读写路由到当前编辑模式。
// 以下 computed 代理按 editingId 把模板输入双向绑定到新增表单 form 或编辑表单 editForm。
const editingUsername = computed({
  get: () => (editingId.value ? editForm.username : form.username),
  set: (value: string) => {
    if (editingId.value) editForm.username = value
    else form.username = value
  },
})
const editingPassword = computed({
  get: () => (editingId.value ? editForm.password : form.password),
  set: (value: string) => {
    if (editingId.value) editForm.password = value
    else form.password = value
  },
})
const editingRole = computed({
  get: () => (editingId.value ? editForm.role : form.role),
  set: (value: UserRole) => {
    if (editingId.value) editForm.role = value
    else form.role = value
  },
})
// 管理员权限更大，密码下限与服务端保持一致。
const minimumPasswordLength = computed(() =>
  editingRole.value === 'admin' ? MIN_ADMIN_PASSWORD_LENGTH : MIN_PASSWORD_LENGTH,
)
const editingIsActive = computed({
  get: () => (editingId.value ? editForm.isActive : form.isActive),
  set: (value: boolean) => {
    if (editingId.value) editForm.isActive = value
    else form.isActive = value
  },
})

// 读取用户列表并维护加载态与错误提示。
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

// 打开新增弹窗并重置新增表单默认值。
function openCreateForm() {
  showForm.value = true
  editingId.value = null
  form.username = ''
  form.password = ''
  form.role = 'viewer'
  form.isActive = true
}

// 打开编辑弹窗并预填用户信息；密码始终清空，留空提交即保持原密码。
function openEditForm(user: User) {
  showForm.value = true
  editingId.value = user.id
  editForm.id = user.id
  editForm.username = user.username
  editForm.password = ''
  editForm.role = user.role
  editForm.isActive = user.isActive
}

function closeForm() {
  showForm.value = false
  editingId.value = null
}

// 保存入口：有 editingId 走更新，否则走新增。
async function saveUser() {
  if (editingId.value) {
    await updateUser()
  } else {
    await createUser()
  }
}

// 新增用户：校验必填与用户名唯一后 POST，成功关闭弹窗并刷新列表。
async function createUser() {
  if (!form.username.trim() || !form.password) {
    emit('notify', { message: '用户名和密码均为必填项。', isError: true })
    return
  }
  if (duplicateUsername.value) {
    emit('notify', { message: `用户“${duplicateUsername.value}”已存在，请使用其他用户名。`, isError: true })
    return
  }

  busy.value = true
  try {
    await request('/api/users', {
      method: 'POST',
      body: JSON.stringify({
        username: form.username.trim(),
        password: form.password,
        role: form.role,
        isActive: form.isActive,
      }),
    })
    closeForm()
    await loadUsers()
    emit('notify', { message: '用户已创建。', isError: false })
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// 更新用户：仅当编辑表单填写了密码时才提交 password 字段。
async function updateUser() {
  if (!editingId.value) return

  busy.value = true
  try {
    await request(`/api/users/${editingId.value}`, {
      method: 'PUT',
      body: JSON.stringify({
        password: editForm.password || undefined,
        role: editForm.role,
        isActive: editForm.isActive,
      }),
    })
    closeForm()
    await loadUsers()
    emit('notify', { message: '用户已更新。', isError: false })
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// 删除用户：禁止删除当前登录账号，确认后删除并刷新列表。
async function requestDelete(user: User) {
  // 服务端同样禁止删除当前账号；前端提前提示以避免无效请求。
  if (user.username === props.currentUser.username) {
    emit('notify', { message: '不能删除当前登录的用户。', isError: true })
    return
  }
  const confirmed = await confirmAction(`确定要删除用户“${user.username}”吗？此操作无法撤销。`, {
    title: '确认删除用户',
    actionLabel: '确认删除',
    tone: 'danger',
  })
  if (!confirmed) return

  busy.value = true
  try {
    await request(`/api/users/${user.id}`, { method: 'DELETE' })
    await loadUsers()
    emit('notify', { message: `用户“${user.username}”已删除。`, isError: false })
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// 把角色映射为徽标样式类名（admin/operator/viewer）。
function roleClass(role: UserRole) {
  return `is-${role === 'admin' ? 'admin' : role === 'operator' ? 'operator' : 'viewer'}`
}

async function copyValue(value: string, label: string) {
  emit('notify', await copyTextNotice(value, label))
}

// 启用/禁用账号：带上当前角色提交新状态，成功后刷新列表并提示结果。
async function toggleActive(user: User) {
  busy.value = true
  try {
    await request(`/api/users/${user.id}`, {
      method: 'PUT',
      body: JSON.stringify({ role: user.role, isActive: !user.isActive }),
    })
    await loadUsers()
    emit('notify', { message: `用户“${user.username}”已${user.isActive ? '禁用' : '启用'}。`, isError: false })
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

function userMenuItems(user: User): MenuItem[] {
  // 当前登录账号不能被禁用或删除，对应菜单项直接禁用；非管理员所有管理项均禁用。
  const isSelf = user.username === props.currentUser.username
  return [
    {
      key: 'edit',
      label: '编辑用户',
      icon: 'edit',
      disabled: !canManageUsers.value || busy.value,
      onSelect: () => openEditForm(user),
    },
    {
      key: 'toggle',
      label: user.isActive ? '禁用账号' : '启用账号',
      icon: 'shield',
      disabled: !canManageUsers.value || isSelf || busy.value,
      onSelect: () => void toggleActive(user),
    },
    {
      key: 'copy',
      label: '复制用户名',
      icon: 'copy',
      onSelect: () => copyValue(user.username, '用户名'),
    },
    menuSeparator('sep-delete'),
    {
      key: 'delete',
      label: '删除用户',
      icon: 'x',
      danger: true,
      disabled: !canManageUsers.value || isSelf || busy.value,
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
                <span :class="user.username === currentUser.username ? 'is-strong' : ''">{{ user.username }}</span>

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
                <button v-if="canManageUsers && user.username !== currentUser.username" class="btn btn-quiet btn-sm"
                  @click="toggleActive(user)">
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
