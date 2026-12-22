import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import { useUiPreferences } from '../../composables/useUiPreferences'
import type { CommandReceipt, Room } from '../../types'
import OverviewWorkspace from './OverviewWorkspace.vue'

describe('总览面板', () => {
  it('提供各面板的关闭按钮，并保留通过统计卡片重新展开的入口', async () => {
    const collapsed = useUiPreferences().preferences.overviewCollapsed
    Object.assign(collapsed, { attention: true, upcoming: false, manual: false })
    try {
      const html = await renderToString(createSSRApp({
        render: () => h(OverviewWorkspace, {
          rooms: [],
          schedules: [],
          manualTasks: [],
          receipts: [],
          currentUser: { username: 'admin', role: 'admin' },
          now: new Date('2026-01-01T00:00:00Z'),
        }),
      }))
      for (const name of ['需要处理', '定时任务', '手动任务']) {
        expect(html).toContain(`aria-label="关闭${name}面板"`)
      }
      expect(html).toContain('aria-label="展开「需要处理」面板"')
      expect(html).toContain('aria-label="收起「定时任务」面板"')
      expect(html).toContain('aria-label="收起「手动任务」面板"')
    } finally {
      Object.assign(collapsed, { attention: false, upcoming: false, manual: false })
    }
  })
})

describe('总览摄像头标志', () => {
  it('仅为已配置摄像头的教室显示标志', async () => {
    const room: Room = {
      id: 'room-1',
      name: '教室一',
      building: '楼栋',
      buildingSortOrder: 0,
      floor: '一层',
      version: 1,
      camera: {
        cameraRtspUrl: 'rtsp://camera/live',
        cameraUsername: '',
        cameraWebRtcUrl: '/api/rooms/room-1/camera/webrtc',
      },
      controller: null,
    }
    const html = await renderToString(createSSRApp({
      render: () => h(OverviewWorkspace, {
        rooms: [room, { ...room, id: 'room-2', name: '教室二', camera: null }],
        schedules: [],
        manualTasks: [],
        receipts: [],
        currentUser: { username: 'viewer', role: 'viewer' },
        now: new Date('2026-01-01T00:00:00Z'),
      }),
    }))
    expect(html).toContain('教室一：摄像头已配置，录像状态未知')
    expect(html).not.toContain('教室二：摄像头已配置')
    expect(html.match(/class="room-camera-indicator/g)).toHaveLength(1)
  })
})

describe('总览教室操作', () => {
  const makeRoom = (overrides: Partial<Room> = {}): Room => ({
    id: 'room-1',
    name: '教室一',
    building: '楼栋',
    buildingSortOrder: 0,
    floor: '一层',
    version: 1,
    camera: null,
    controller: {
      id: 'controller-1',
      name: '中控一',
      adapterType: 'CrestronCip',
      host: '127.0.0.1',
      port: 41794,
      ipid: 3,
      enabled: true,
      isOnline: true,
      lastError: null,
      joins: [{
        id: 'join-1',
        name: '投影',
        sendJoinNumber: 1,
        stateJoinNumber: 2,
        enableJoinNumber: 0,
        stateSnapshot: { digitalValue: false, lastReportedAtUtc: null },
        enableSnapshot: null,
        showConfirmationPopup: false,
        version: 1,
      }],
    },
    ...overrides,
  })

  async function renderRoom(
    room: Room,
    role: 'admin' | 'viewer' = 'admin',
    receipts: CommandReceipt[] = [],
  ) {
    return renderToString(createSSRApp({
      render: () => h(OverviewWorkspace, {
        rooms: [room],
        schedules: [],
        manualTasks: [],
        receipts,
        currentUser: { username: role, role },
        now: new Date('2026-01-01T00:00:00Z'),
      }),
    }))
  }

  it('renders room controls as actionable buttons for operators', async () => {
    const html = await renderRoom(makeRoom())

    expect(html).toContain('<button type="button" class="room-join"')
    expect(html).toContain('aria-label="发送「投影」指令至教室「教室一」"')
    expect(html).not.toContain('class="room-join" disabled')
    expect(html).not.toContain('class="room-card-main" disabled')
  })

  it('keeps room navigation disabled for read-only users', async () => {
    const html = await renderRoom(makeRoom(), 'viewer')

    expect(html).toContain('class="room-card-main" disabled')
  })

  it('disables a room control while its command is being sent', async () => {
    const html = await renderRoom(makeRoom(), 'admin', [{
      id: 'receipt-1',
      at: '2026-01-01T00:00:00Z',
      roomId: 'room-1',
      roomName: '教室一',
      joinId: 'join-1',
      joinName: '投影',
      status: 'sending',
      message: null,
    }])

    expect(html).toContain('class="room-join" disabled')
    expect(html).toContain('title="指令正在下发"')
  })

  it.each([
    ['viewer', makeRoom(), '当前账号只读'],
    ['offline', makeRoom({
      controller: { ...makeRoom().controller!, isOnline: false },
    }), '中控离线'],
    ['enable signal off', makeRoom({
      controller: {
        ...makeRoom().controller!,
        joins: [{
          ...makeRoom().controller!.joins[0],
          enableJoinNumber: 3,
          enableSnapshot: { digitalValue: false, lastReportedAtUtc: null },
        }],
      },
    }), '使能信号未就绪'],
  ])('disables room control when %s', async (reason, room, title) => {
    const role = reason === 'viewer' ? 'viewer' : 'admin'
    const html = await renderRoom(room, role)

    expect(html).toContain('class="room-join" disabled')
    expect(html).toContain(`title="${title}"`)
  })
})
