import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { UserRole } from '../../types'
import RecordingsPage from './RecordingsPage.vue'

async function renderPage(role: UserRole) {
  return renderToString(createSSRApp({
    render: () => h(RecordingsPage, {
      rooms: [],
      selectedRoomId: '',
      currentUser: { username: role, role },
    }),
  }))
}

describe('视频录像页面', () => {
  it.each(['admin', 'operator'] as const)('允许 %s 查看独立录像页面', async (role) => {
    const html = await renderPage(role)
    expect(html).toContain('视频录像')
    expect(html).toContain('选择教室')
    expect(html).toContain('全部楼栋')
    expect(html).toContain('全部楼层')
    expect(html).toContain('全部教室')
    expect(html).toContain('录像日期')
    expect(html).toContain('全部日期')
  })

  it('不向观看员显示录像页面', async () => {
    const html = await renderPage('viewer')
    expect(html).not.toContain('视频录像')
    expect(html).not.toContain('选择教室')
  })
})
