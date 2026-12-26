import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { CameraRecordingListItem, UserRole } from '../../types'
import RecordingsPage from './RecordingsPage.vue'
import { recordingRows } from './recordingRows'

// renderPage：处理与render Page相关的输入并更新或返回调用方所需状态。
async function renderPage(role: UserRole) {
  return renderToString(createSSRApp({
    // render 字段：存放render对应的状态、配置或业务数据。
    render: () => h(RecordingsPage, {
      // rooms 字段：存放供界面展示或处理的集合。
      rooms: [],
      // selectedRoomId 字段：存放关联对象的唯一标识。
      selectedRoomId: '',
      // currentUser 字段：存放current User对应的状态、配置或业务数据。
      currentUser: { username: role, role },
    }),
  }))
}

describe('视频录像页面', () => {
  it.each(['admin', 'operator'] as const)('允许 %s 查看独立录像页面', async (role) => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderPage(role)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('视频录像')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('选择教室')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('全部楼栋')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('全部楼层')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('全部教室')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('录像日期')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('全部日期')
  })

  it('不向观看员显示录像页面', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderPage('viewer')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('视频录像')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('选择教室')
  })

  it('向管理员和操作员显示回收站入口', async () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(await renderPage('admin')).toContain('回收站')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(await renderPage('operator')).toContain('回收站')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(await renderPage('viewer')).not.toContain('回收站')
  })

  it('每个文件单独显示一行，隐藏已结束的空录像并保留录制中的状态', () => {
    // item 常量：保存item的当前状态或计算值。
    const item: CameraRecordingListItem = {
      // roomId 字段：存放关联对象的唯一标识。
      roomId: 'room-1', roomName: '教室', building: 'A', floor: '1', canDelete: true,
      // recording 字段：存放recording对应的状态、配置或业务数据。
      recording: {
        // id 字段：存放关联对象的唯一标识。
        id: 'recording-1', status: 'Completed', actor: 'admin',
        // startedAtUtc 字段：存放started At Utc对应的状态、配置或业务数据。
        startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T02:00:00Z', sizeBytes: 3072,
        // segments 字段：存放segments对应的状态、配置或业务数据。
        segments: [
          { id: 'first', fileName: 'first.mp4', sizeBytes: 1024, startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T01:00:00Z' },
          { id: 'second', fileName: 'second.mp4', sizeBytes: 2048, startedAtUtc: '2026-01-01T01:00:00Z', endedAtUtc: '2026-01-01T02:00:00Z' },
        ],
      },
    }
    // empty 常量：保存empty的当前状态或计算值。
    const empty = { ...item, recording: { ...item.recording, id: 'recording-2', segments: [] } }
    // failed 常量：表示对应条件是否成立或功能是否启用。
    const failed = { ...empty, recording: { ...empty.recording, id: 'recording-3', status: 'Failed' } }
    // active 常量：保存当前选中项或应用状态。
    const active = { ...empty, recording: { ...empty.recording, id: 'recording-4', status: 'Recording' } }

    expect(recordingRows([item, empty, failed, active])).toEqual([
      { item, segment: item.recording.segments[1] },
      { item, segment: item.recording.segments[0] },
      { item: active, segment: null },
    ])
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(recordingRows([empty, failed])).toEqual([])
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(recordingRows([])).toEqual([])
  })

  it('按每个文件的开始时间跨录像会话倒序排列', () => {
    // item 常量：保存item的当前状态或计算值。
    const item: CameraRecordingListItem = {
      // roomId 字段：存放关联对象的唯一标识。
      roomId: 'room-1', roomName: '教室', building: 'A', floor: '1', canDelete: true,
      // recording 字段：存放recording对应的状态、配置或业务数据。
      recording: {
        // id 字段：存放关联对象的唯一标识。
        id: 'first-session', status: 'Completed', actor: 'admin',
        // startedAtUtc 字段：存放started At Utc对应的状态、配置或业务数据。
        startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T04:00:00Z', sizeBytes: 2,
        // segments 字段：存放segments对应的状态、配置或业务数据。
        segments: [
          { id: 'early', fileName: 'early.mp4', sizeBytes: 1, startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: null },
          { id: 'late', fileName: 'late.mp4', sizeBytes: 1, startedAtUtc: '2026-01-01T03:00:00Z', endedAtUtc: null },
        ],
      },
    }
    // other 常量：保存other的当前状态或计算值。
    const other: CameraRecordingListItem = {
      ...item, recording: {
        ...item.recording, id: 'second-session', startedAtUtc: '2026-01-01T02:00:00Z',
        // segments 字段：存放segments对应的状态、配置或业务数据。
        segments: [{ ...item.recording.segments[0]!, id: 'middle', startedAtUtc: '2026-01-01T10:00:00+08:00' }],
      },
    }

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(recordingRows([other, item]).map(({ segment }) => segment?.id)).toEqual(['late', 'middle', 'early'])
  })
})
