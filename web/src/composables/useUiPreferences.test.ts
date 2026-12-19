import { afterEach, describe, expect, it, vi } from 'vitest'
import { readJson } from '../api'
import { useUiPreferences } from './useUiPreferences'

vi.mock('../api', () => ({
  readJson: vi.fn(),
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
      preferences: { workspace: 'settings', settingsSection: 'transfer' },
    })
    const { preferences, loadUiPreferences } = useUiPreferences()
    await loadUiPreferences()
    expect(preferences.workspace).toBe('settings')
    expect(preferences.settingsSection).toBe('branding')
  })
})
