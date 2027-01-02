import { afterEach, describe, expect, it, vi } from 'vitest'
import { readJson } from '../src/api'
import { useUiPreferences } from '../src/composables/useUiPreferences'

vi.mock('../src/api', () => ({
  // readJson 字段：存放read Json对应的状态、配置或业务数据。
  readJson: vi.fn(),
  // request 字段：存放request对应的状态、配置或业务数据。
  request: vi.fn(),
}))

afterEach(() => {
  vi.unstubAllGlobals()
  vi.clearAllMocks()
})

describe('设置页偏好兼容', () => {
  it('将已保存的旧导入导出页恢复为站点设置', async () => {
    vi.stubGlobal('localStorage', { removeItem: vi.fn() })
    vi.mocked(readJson).mockResolvedValue({
      // preferences 字段：存放preferences对应的状态、配置或业务数据。
      preferences: { workspace: 'settings', settingsSection: 'transfer' },
    })
    // preferences、loadUiPreferences 常量：分别保存解构或声明所得的字段或状态。
    const { preferences, loadUiPreferences } = useUiPreferences()
    await loadUiPreferences()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(preferences.workspace).toBe('settings')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(preferences.settingsSection).toBe('branding')
  })

  it('已下线的主题会回退到默认主题', async () => {
    vi.stubGlobal('localStorage', { removeItem: vi.fn() })
    vi.mocked(readJson).mockResolvedValue({ preferences: { theme: 'ocean' } })
    const { preferences, loadUiPreferences } = useUiPreferences()
    await loadUiPreferences()
    expect(preferences.theme).toBe('ghibli')
  })

  it('保留的主题可正常加载', async () => {
    vi.stubGlobal('localStorage', { removeItem: vi.fn() })
    vi.mocked(readJson).mockResolvedValue({ preferences: { theme: 'graphite' } })
    const { preferences, loadUiPreferences } = useUiPreferences()
    await loadUiPreferences()
    expect(preferences.theme).toBe('graphite')
  })
})
