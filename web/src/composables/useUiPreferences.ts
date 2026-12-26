import { reactive, watch } from 'vue'
import { readJson, request } from '../api'
import {
  resolveMotionPreference,
  resolveThemeName,
  // Density 类型：限定Density可用的数据形状或取值。
  type Density,
  // MotionPreference 类型：限定Motion Preference可用的数据形状或取值。
  type MotionPreference,
  // OverviewRoomView 类型：限定Overview Room View可用的数据形状或取值。
  type OverviewRoomView,
  settingsSections,
  // SettingsSection 类型：限定Settings Section可用的数据形状或取值。
  type SettingsSection,
  // ThemeName 类型：限定Theme Name可用的数据形状或取值。
  type ThemeName,
  // Workspace 类型：限定Workspace可用的数据形状或取值。
  type Workspace,
} from '../types'

// UiPreferences 接口：约束Ui Preferences所需的数据结构及字段类型。
export interface UiPreferences {
  // theme 字段：存放theme对应的状态、配置或业务数据。
  theme: ThemeName
  // density 字段：存放density对应的状态、配置或业务数据。
  density: Density
  // motion 字段：存放motion对应的状态、配置或业务数据。
  motion: MotionPreference
  // railCollapsed 字段：存放rail Collapsed对应的状态、配置或业务数据。
  railCollapsed: boolean
  // workspace 字段：存放workspace对应的状态、配置或业务数据。
  workspace: Workspace
  // settingsSection 字段：存放settings Section对应的状态、配置或业务数据。
  settingsSection: SettingsSection
  // room 字段：存放room对应的状态、配置或业务数据。
  room: string
  // auditAutoRefresh 字段：存放audit Auto Refresh对应的状态、配置或业务数据。
  auditAutoRefresh: boolean
  // auditPageSize 字段：存放筛选或汇总后的数量。
  auditPageSize: number
  // overviewRoomView 字段：存放overview Room View对应的状态、配置或业务数据。
  overviewRoomView: OverviewRoomView
  // overviewCollapsed 字段：存放overview Collapsed对应的状态、配置或业务数据。
  overviewCollapsed: {
    // attention 字段：存放attention对应的状态、配置或业务数据。
    attention: boolean
    // upcoming 字段：存放upcoming对应的状态、配置或业务数据。
    upcoming: boolean
    // manual 字段：存放manual对应的状态、配置或业务数据。
    manual: boolean
  }
}

// defaults 常量：保存defaults的当前状态或计算值。
const defaults: UiPreferences = {
  // theme 字段：存放theme对应的状态、配置或业务数据。
  theme: 'pine',
  // density 字段：存放density对应的状态、配置或业务数据。
  density: 'comfortable',
  // motion 字段：存放motion对应的状态、配置或业务数据。
  motion: 'auto',
  // railCollapsed 字段：存放rail Collapsed对应的状态、配置或业务数据。
  railCollapsed: false,
  // workspace 字段：存放workspace对应的状态、配置或业务数据。
  workspace: 'overview',
  // settingsSection 字段：存放settings Section对应的状态、配置或业务数据。
  settingsSection: 'branding',
  // room 字段：存放room对应的状态、配置或业务数据。
  room: '',
  // auditAutoRefresh 字段：存放audit Auto Refresh对应的状态、配置或业务数据。
  auditAutoRefresh: true,
  // auditPageSize 字段：存放筛选或汇总后的数量。
  auditPageSize: 100,
  // overviewRoomView 字段：存放overview Room View对应的状态、配置或业务数据。
  overviewRoomView: 'grid',
  // overviewCollapsed 字段：存放overview Collapsed对应的状态、配置或业务数据。
  overviewCollapsed: { attention: false, upcoming: false, manual: false },
}

// legacyKeys 常量：保存legacy Keys的当前状态或计算值。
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

// preferences 常量：保存preferences的当前状态或计算值。
const preferences = reactive<UiPreferences>(structuredClone(defaults))
// initialized 变量：保存initialized的当前状态或计算值。
let initialized = false
// dirty 变量：保存dirty的当前状态或计算值。
let dirty = false
// saving 变量：保存saving的当前状态或计算值。
let saving = false
// saveTimer 变量：保存定时器句柄，用于启动或清理。
let saveTimer: ReturnType<typeof setTimeout> | undefined

// readLegacyPreferences：读取所需数据并返回调用方需要的结果。
function readLegacyPreferences(): UiPreferences {
  // legacy 常量：保存legacy的当前状态或计算值。
  const legacy = { ...defaults }
  try {
    legacy.theme = resolveThemeName(localStorage.getItem('theme'))
    legacy.density = localStorage.getItem('roomcontrol.density') === 'compact'
      ? 'compact'
      : 'comfortable'
    legacy.motion = resolveMotionPreference(localStorage.getItem('roomcontrol.motion'))
    legacy.railCollapsed = localStorage.getItem('roomcontrol.rail.collapsed') === '1'
    // workspace 常量：保存当前选中项或应用状态。
    const workspace = localStorage.getItem('roomcontrol.workspace')
    if (workspace === 'overview' || workspace === 'operate' || workspace === 'settings' || workspace === 'audit') {
      legacy.workspace = workspace
    }
    legacy.room = localStorage.getItem('roomcontrol.room') ?? ''
    legacy.auditAutoRefresh = localStorage.getItem('roomcontrol.audit.autorefresh') !== '0'
    // pageSize 常量：保存筛选或汇总后的数量。
    const pageSize = Number(localStorage.getItem('roomcontrol.audit.pagesize'))
    if ([20, 50, 100, 200].includes(pageSize)) legacy.auditPageSize = pageSize
    // collapsed 常量：表示对应条件是否成立或功能是否启用。
    const collapsed = JSON.parse(localStorage.getItem('roomcontrol.overview.collapsed') ?? '{}') as {
      // attention 字段：存放attention对应的状态、配置或业务数据。
      attention?: boolean
      // upcoming 字段：存放upcoming对应的状态、配置或业务数据。
      upcoming?: boolean
      // manual 字段：存放manual对应的状态、配置或业务数据。
      manual?: boolean
    }
    legacy.overviewCollapsed = {
      // attention 字段：存放attention对应的状态、配置或业务数据。
      attention: collapsed.attention === true,
      // upcoming 字段：存放upcoming对应的状态、配置或业务数据。
      upcoming: collapsed.upcoming === true,
      // manual 字段：存放manual对应的状态、配置或业务数据。
      manual: collapsed.manual === true,
    }
  } catch {
    // Ignore unavailable or malformed legacy browser data and keep valid defaults.
  }
  return legacy
}

// normalizePreferences：处理与normalize Preferences相关的输入并更新或返回调用方所需状态。
function normalizePreferences(value: Partial<UiPreferences> | null): UiPreferences {
  // result 常量：保存result的当前状态或计算值。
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
  // savedSection 常量：保存当前选中项或应用状态。
  const savedSection = String(value.settingsSection ?? '')
  // settingsSection 常量：保存当前选中项或应用状态。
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
    // attention 字段：存放attention对应的状态、配置或业务数据。
    attention: value.overviewCollapsed?.attention === true,
    // upcoming 字段：存放upcoming对应的状态、配置或业务数据。
    upcoming: value.overviewCollapsed?.upcoming === true,
    // manual 字段：存放manual对应的状态、配置或业务数据。
    manual: value.overviewCollapsed?.manual === true,
  }
  return result
}

// assignPreferences：处理与assign Preferences相关的输入并更新或返回调用方所需状态。
function assignPreferences(value: UiPreferences) {
  Object.assign(preferences, value)
  Object.assign(preferences.overviewCollapsed, value.overviewCollapsed)
}

// removeLegacyPreferences：移除相应数据或状态。
function removeLegacyPreferences() {
  for (const key of legacyKeys) localStorage.removeItem(key)
}

// writePreferences：处理与write Preferences相关的输入并更新或返回调用方所需状态。
async function writePreferences() {
  await request('/api/auth/ui-preferences', {
    // method 字段：存放method对应的状态、配置或业务数据。
    method: 'PUT',
    // body 字段：存放body对应的状态、配置或业务数据。
    body: JSON.stringify({ preferences: { ...preferences, overviewCollapsed: { ...preferences.overviewCollapsed } } }),
  })
}

// flushPreferences：处理与flush Preferences相关的输入并更新或返回调用方所需状态。
async function flushPreferences() {
  if (!initialized || saving || !dirty) return
  saving = true
  dirty = false
  // saved 变量：保存saved的当前状态或计算值。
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

// scheduleSave：处理与schedule Save相关的输入并更新或返回调用方所需状态。
function scheduleSave() {
  if (saveTimer !== undefined) clearTimeout(saveTimer)
  saveTimer = setTimeout(() => {
    saveTimer = undefined
    void flushPreferences()
  }, 400)
}

watch(
  preferences,
  () => {
    if (!initialized) return
    dirty = true
    // scheduleSave 方法：执行该对象的schedule Save操作并更新或返回所需状态。
    scheduleSave()
  },
  { deep: true, flush: 'sync' },
)

// useUiPreferences：处理与use Ui Preferences相关的输入并更新或返回调用方所需状态。
export function useUiPreferences() {
  // loadUiPreferences：读取所需数据并返回调用方需要的结果。
  async function loadUiPreferences() {
    initialized = false
    dirty = false
    if (saveTimer !== undefined) {
      // clearTimeout 方法：执行该对象的clear Timeout操作并更新或返回所需状态。
      clearTimeout(saveTimer)
      saveTimer = undefined
    }
    // assignPreferences 方法：执行该对象的assign Preferences操作并更新或返回所需状态。
    assignPreferences(structuredClone(defaults))
    // response 常量：保存response的当前状态或计算值。
    const response = await readJson<{ preferences: Partial<UiPreferences> | null }>(
      '/api/auth/ui-preferences',
    )
    if (response.preferences) {
      // assignPreferences 方法：执行该对象的assign Preferences操作并更新或返回所需状态。
      assignPreferences(normalizePreferences(response.preferences))
      // removeLegacyPreferences 方法：执行该对象的remove Legacy Preferences操作并更新或返回所需状态。
      removeLegacyPreferences()
    } else {
      // assignPreferences 方法：执行该对象的assign Preferences操作并更新或返回所需状态。
      assignPreferences(readLegacyPreferences())
      await writePreferences()
      // removeLegacyPreferences 方法：执行该对象的remove Legacy Preferences操作并更新或返回所需状态。
      removeLegacyPreferences()
    }
    initialized = true
  }

  return { preferences, loadUiPreferences }
}
