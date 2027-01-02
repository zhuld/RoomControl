import { reactive, watch } from 'vue'
import { readJson, request } from '../api'
import {
  resolveMotionPreference,
  resolveThemeName,
  type Density,
  type MotionPreference,
  type OverviewRoomView,
  settingsSections,
  type SettingsSection,
  type ThemeName,
  type Workspace,
} from '../types'

// 保存在服务端账号上的界面偏好（按账号持久化）。
export interface UiPreferences {
  // 主题名称。
  theme: ThemeName
  // 显示密度。
  density: Density
  // 界面动效偏好。
  motion: MotionPreference
  // 左侧导航栏是否折叠。
  railCollapsed: boolean
  // 上次停留的工作区。
  workspace: Workspace
  // 上次停留的配置页步骤。
  settingsSection: SettingsSection
  // 上次在操作态选中的教室 ID。
  room: string
  // 操作记录页是否自动刷新。
  auditAutoRefresh: boolean
  // 操作记录页每页条数，只允许 20/50/100/200。
  auditPageSize: number
  // 系统总览中教室列表的显示方式。
  overviewRoomView: OverviewRoomView
  // 系统总览各分区是否折叠：待关注、即将执行、手动任务。
  overviewCollapsed: {
    // 「待关注」分区是否折叠。
    attention: boolean
    // 「即将执行」分区是否折叠。
    upcoming: boolean
    // 「手动任务」分区是否折叠。
    manual: boolean
  }
}

// 首次登录或字段缺失时使用的默认偏好。
const defaults: UiPreferences = {
  theme: 'ghibli',
  density: 'comfortable',
  motion: 'auto',
  railCollapsed: false,
  workspace: 'overview',
  settingsSection: 'branding',
  room: '',
  auditAutoRefresh: true,
  auditPageSize: 100,
  overviewRoomView: 'grid',
  overviewCollapsed: { attention: false, upcoming: false, manual: false },
}

// 旧版本保存在 localStorage 的键名，迁移到账号偏好后需要清理。
const legacyKeys = [
  'theme',
  'roomcontrol.density',
  'roomcontrol.motion',
  'roomcontrol.rail.collapsed',
  'roomcontrol.workspace',
  'roomcontrol.room',
  'roomcontrol.audit.autorefresh',
  'roomcontrol.audit.pagesize',
  'roomcontrol.overview.collapsed',
]

// 模块级单例偏好；所有 useUiPreferences 调用方共享同一份响应式状态。
const preferences = reactive<UiPreferences>(structuredClone(defaults))
// 加载完成前忽略 watch 触发的变更，避免把初始赋值当成用户修改。
let initialized = false
// 是否有尚未成功保存到服务端的本地修改。
let dirty = false
// 是否正在发送保存请求，防止并发写入。
let saving = false
// 防抖保存定时器句柄。
let saveTimer: ReturnType<typeof setTimeout> | undefined

// 从旧版 localStorage 读取偏好并逐项校验，非法值回退到默认值。
function readLegacyPreferences(): UiPreferences {
  const legacy = { ...defaults }
  try {
    legacy.theme = resolveThemeName(localStorage.getItem('theme'))
    legacy.density = localStorage.getItem('roomcontrol.density') === 'compact'
      ? 'compact'
      : 'comfortable'
    legacy.motion = resolveMotionPreference(localStorage.getItem('roomcontrol.motion'))
    legacy.railCollapsed = localStorage.getItem('roomcontrol.rail.collapsed') === '1'
    const workspace = localStorage.getItem('roomcontrol.workspace')
    if (workspace === 'overview' || workspace === 'operate' || workspace === 'recordings' ||
        workspace === 'settings' || workspace === 'audit') {
      legacy.workspace = workspace
    }
    legacy.room = localStorage.getItem('roomcontrol.room') ?? ''
    legacy.auditAutoRefresh = localStorage.getItem('roomcontrol.audit.autorefresh') !== '0'
    const pageSize = Number(localStorage.getItem('roomcontrol.audit.pagesize'))
    if ([20, 50, 100, 200].includes(pageSize)) legacy.auditPageSize = pageSize
    const collapsed = JSON.parse(localStorage.getItem('roomcontrol.overview.collapsed') ?? '{}') as {
      attention?: boolean
      upcoming?: boolean
      manual?: boolean
    }
    legacy.overviewCollapsed = {
      attention: collapsed.attention === true,
      upcoming: collapsed.upcoming === true,
      manual: collapsed.manual === true,
    }
  } catch {
    // Ignore unavailable or malformed legacy browser data and keep valid defaults.
  }
  return legacy
}

// 校验并补全服务端返回的部分偏好，缺失或非法字段回退到默认值。
function normalizePreferences(value: Partial<UiPreferences> | null): UiPreferences {
  const result = structuredClone(defaults)
  if (!value) return result
  result.theme = resolveThemeName(typeof value.theme === 'string' ? value.theme : null)
  result.density = value.density === 'compact' ? 'compact' : 'comfortable'
  result.motion = resolveMotionPreference(typeof value.motion === 'string' ? value.motion : null)
  result.railCollapsed = value.railCollapsed === true
  if (value.workspace === 'overview' || value.workspace === 'operate' || value.workspace === 'recordings' ||
      value.workspace === 'settings' || value.workspace === 'audit') {
    result.workspace = value.workspace
  }
  // 配置步骤需是当前存在的步骤；兼容旧地址 transfer → branding。
  const savedSection = String(value.settingsSection ?? '')
  const settingsSection = settingsSections.find(
    (section) => section.value === (savedSection === 'transfer' ? 'branding' : savedSection),
  )
  if (settingsSection) result.settingsSection = settingsSection.value
  result.room = typeof value.room === 'string' ? value.room : ''
  result.auditAutoRefresh = value.auditAutoRefresh !== false
  if ([20, 50, 100, 200].includes(value.auditPageSize ?? 0)) {
    result.auditPageSize = value.auditPageSize!
  }
  result.overviewRoomView = value.overviewRoomView === 'list' ? 'list' : 'grid'
  result.overviewCollapsed = {
    attention: value.overviewCollapsed?.attention === true,
    upcoming: value.overviewCollapsed?.upcoming === true,
    manual: value.overviewCollapsed?.manual === true,
  }
  return result
}

// 将完整偏好写入响应式单例；overviewCollapsed 需单独合并以保持嵌套响应性。
function assignPreferences(value: UiPreferences) {
  Object.assign(preferences, value)
  Object.assign(preferences.overviewCollapsed, value.overviewCollapsed)
}

// 删除旧版 localStorage 偏好键。
function removeLegacyPreferences() {
  for (const key of legacyKeys) localStorage.removeItem(key)
}

// 将当前偏好整体覆盖保存到服务端账号。
async function writePreferences() {
  await request('/api/auth/ui-preferences', {
    method: 'PUT',
    // 显式展开嵌套对象，避免与服务端浅合并产生引用共享。
    body: JSON.stringify({ preferences: { ...preferences, overviewCollapsed: { ...preferences.overviewCollapsed } } }),
  })
}

// 将本地未保存的修改提交到服务端；成功后再有修改时重新调度保存。
async function flushPreferences() {
  if (!initialized || saving || !dirty) return
  saving = true
  dirty = false
  // 保存期间若产生新修改，dirty 会被重新置位。
  let saved = false
  try {
    await writePreferences()
    saved = true
  } catch (error) {
    dirty = true
    console.error('界面偏好保存失败', error)
  } finally {
    saving = false
    if (saved && dirty) scheduleSave()
  }
}

// 防抖 400ms 后保存，合并短时间内的连续偏好变更。
function scheduleSave() {
  if (saveTimer !== undefined) clearTimeout(saveTimer)
  saveTimer = setTimeout(() => {
    saveTimer = undefined
    void flushPreferences()
  }, 400)
}

// 同步监听所有偏好变更（包括嵌套字段），初始化完成后才标记待保存。
watch(
  preferences,
  () => {
    if (!initialized) return
    dirty = true
    scheduleSave()
  },
  { deep: true, flush: 'sync' },
)

// 提供共享的界面偏好，并负责在登录后从服务端加载（必要时迁移旧版本地偏好）。
export function useUiPreferences() {
  // 登录后加载当前账号偏好：先重置为默认值并取消待执行保存，
  // 优先读取服务端数据；首次无数据时迁移旧版浏览器本地偏好并回写服务端。
  async function loadUiPreferences() {
    initialized = false
    dirty = false
    if (saveTimer !== undefined) {
      clearTimeout(saveTimer)
      saveTimer = undefined
    }
    assignPreferences(structuredClone(defaults))
    const response = await readJson<{ preferences: Partial<UiPreferences> | null }>(
      '/api/auth/ui-preferences',
    )
    if (response.preferences) {
      assignPreferences(normalizePreferences(response.preferences))
      removeLegacyPreferences()
    } else {
      assignPreferences(readLegacyPreferences())
      await writePreferences()
      removeLegacyPreferences()
    }
    initialized = true
  }

  return { preferences, loadUiPreferences }
}
