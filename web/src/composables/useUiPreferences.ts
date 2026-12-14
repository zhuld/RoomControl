import { reactive, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../api'
import { showToast } from '../lib/toast'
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

export interface UiPreferences {
  theme: ThemeName
  density: Density
  motion: MotionPreference
  railCollapsed: boolean
  workspace: Workspace
  settingsSection: SettingsSection
  room: string
  auditAutoRefresh: boolean
  auditPageSize: number
  overviewRoomView: OverviewRoomView
  overviewCollapsed: {
    attention: boolean
    upcoming: boolean
    manual: boolean
  }
}

const defaults: UiPreferences = {
  theme: 'pine',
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

const preferences = reactive<UiPreferences>(structuredClone(defaults))
let initialized = false
let dirty = false
let saving = false
let saveTimer: ReturnType<typeof setTimeout> | undefined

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
    if (workspace === 'overview' || workspace === 'operate' || workspace === 'settings' || workspace === 'audit') {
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

function normalizePreferences(value: Partial<UiPreferences> | null): UiPreferences {
  const result = structuredClone(defaults)
  if (!value) return result
  result.theme = resolveThemeName(typeof value.theme === 'string' ? value.theme : null)
  result.density = value.density === 'compact' ? 'compact' : 'comfortable'
  result.motion = resolveMotionPreference(typeof value.motion === 'string' ? value.motion : null)
  result.railCollapsed = value.railCollapsed === true
  if (value.workspace === 'overview' || value.workspace === 'operate' ||
      value.workspace === 'settings' || value.workspace === 'audit') {
    result.workspace = value.workspace
  }
  const settingsSection = settingsSections.find((section) => section.value === value.settingsSection)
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

function assignPreferences(value: UiPreferences) {
  Object.assign(preferences, value)
  Object.assign(preferences.overviewCollapsed, value.overviewCollapsed)
}

function removeLegacyPreferences() {
  for (const key of legacyKeys) localStorage.removeItem(key)
}

async function writePreferences() {
  await request('/api/auth/ui-preferences', {
    method: 'PUT',
    body: JSON.stringify({ preferences: { ...preferences, overviewCollapsed: { ...preferences.overviewCollapsed } } }),
  })
}

async function flushPreferences() {
  if (!initialized || saving || !dirty) return
  saving = true
  dirty = false
  try {
    await writePreferences()
  } catch (error) {
    showToast(`界面偏好保存失败：${toErrorMessage(error)}`, true)
  } finally {
    saving = false
    if (dirty) scheduleSave()
  }
}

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
    scheduleSave()
  },
  { deep: true, flush: 'sync' },
)

export function useUiPreferences() {
  async function loadUiPreferences() {
    initialized = false
    dirty = false
    if (saveTimer !== undefined) {
      clearTimeout(saveTimer)
      saveTimer = undefined
    }
    assignPreferences(structuredClone(defaults))
    let response: { preferences: Partial<UiPreferences> | null }
    try {
      response = await readJson<{ preferences: Partial<UiPreferences> | null }>(
        '/api/auth/ui-preferences',
      )
    } catch (error) {
      initialized = true
      throw error
    }
    if (response.preferences) {
      assignPreferences(normalizePreferences(response.preferences))
      removeLegacyPreferences()
    } else {
      assignPreferences(readLegacyPreferences())
      try {
        await writePreferences()
        removeLegacyPreferences()
      } catch (error) {
        initialized = true
        throw error
      }
    }
    initialized = true
  }

  return { preferences, loadUiPreferences }
}
