import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import type { UserRole } from '../../types'
import SettingsPage from './SettingsPage.vue'

vi.mock('../../api', () => ({
  readJson: vi.fn().mockResolvedValue([]),
  request: vi.fn(),
  toErrorMessage: String,
}))

function renderSettings(role: UserRole) {
  return renderToString(createSSRApp({
    render: () => h(SettingsPage, {
      rooms: [],
      branding: { displayName: '测试站点', subtitle: '', logoDataUrl: null },
      theme: 'pine',
      density: 'comfortable',
      motion: 'auto',
      section: 'branding',
      currentUser: { username: role, role },
      schedules: [],
      manualTasks: [],
      selectedRoomId: '',
      automationTarget: null,
      now: new Date('2026-01-01T00:00:00Z'),
    }),
  }))
}

describe('站点设置中的配置迁移', () => {
  it('为管理员展示导入导出，但不再单独列为设置步骤', async () => {
    const html = await renderSettings('admin')
    const navigation = html.slice(html.indexOf('<nav'), html.indexOf('</nav>'))
    expect(navigation).toContain('站点设置')
    expect(navigation).not.toContain('导入与导出')
    expect(html).not.toContain('录像存储')
    expect(html).toContain('导出配置文件')
    expect(html).toContain('选择配置文件')
    expect(html).toContain('href="/api/openapi/v1.json"')
    expect(html).toContain('查看 OpenAPI 文档')
  })

  it('不向操作员展示导入导出', async () => {
    const html = await renderSettings('operator')
    expect(html).not.toContain('导出配置文件')
    expect(html).not.toContain('选择配置文件')
  })
})
