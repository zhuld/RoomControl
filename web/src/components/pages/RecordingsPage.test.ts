import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { CameraRecordingListItem, UserRole } from '../../types'
import RecordingsPage from './RecordingsPage.vue'
import { recordingRows } from './recordingRows'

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

  it('向管理员和操作员显示回收站入口', async () => {
    expect(await renderPage('admin')).toContain('回收站')
    expect(await renderPage('operator')).toContain('回收站')
    expect(await renderPage('viewer')).not.toContain('回收站')
  })

  it('每个文件单独显示一行，隐藏已结束的空录像并保留录制中的状态', () => {
    const item: CameraRecordingListItem = {
      roomId: 'room-1', roomName: '教室', building: 'A', floor: '1', canDelete: true,
      recording: {
        id: 'recording-1', status: 'Completed', actor: 'admin',
        startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T02:00:00Z', sizeBytes: 3072,
        segments: [
          { id: 'first', fileName: 'first.mp4', sizeBytes: 1024, startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T01:00:00Z' },
          { id: 'second', fileName: 'second.mp4', sizeBytes: 2048, startedAtUtc: '2026-01-01T01:00:00Z', endedAtUtc: '2026-01-01T02:00:00Z' },
        ],
      },
    }
    const empty = { ...item, recording: { ...item.recording, id: 'recording-2', segments: [] } }
    const failed = { ...empty, recording: { ...empty.recording, id: 'recording-3', status: 'Failed' } }
    const active = { ...empty, recording: { ...empty.recording, id: 'recording-4', status: 'Recording' } }

    expect(recordingRows([item, empty, failed, active])).toEqual([
      { item, segment: item.recording.segments[1] },
      { item, segment: item.recording.segments[0] },
      { item: active, segment: null },
    ])
    expect(recordingRows([empty, failed])).toEqual([])
    expect(recordingRows([])).toEqual([])
  })

  it('按每个文件的开始时间跨录像会话倒序排列', () => {
    const item: CameraRecordingListItem = {
      roomId: 'room-1', roomName: '教室', building: 'A', floor: '1', canDelete: true,
      recording: {
        id: 'first-session', status: 'Completed', actor: 'admin',
        startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T04:00:00Z', sizeBytes: 2,
        segments: [
          { id: 'early', fileName: 'early.mp4', sizeBytes: 1, startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: null },
          { id: 'late', fileName: 'late.mp4', sizeBytes: 1, startedAtUtc: '2026-01-01T03:00:00Z', endedAtUtc: null },
        ],
      },
    }
    const other: CameraRecordingListItem = {
      ...item, recording: {
        ...item.recording, id: 'second-session', startedAtUtc: '2026-01-01T02:00:00Z',
        segments: [{ ...item.recording.segments[0]!, id: 'middle', startedAtUtc: '2026-01-01T10:00:00+08:00' }],
      },
    }

    expect(recordingRows([other, item]).map(({ segment }) => segment?.id)).toEqual(['late', 'middle', 'early'])
  })
})
