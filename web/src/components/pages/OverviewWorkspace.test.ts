import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { Room } from '../../types'
import OverviewWorkspace from './OverviewWorkspace.vue'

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
        currentUser: { username: 'viewer', role: 'viewer' },
        now: new Date('2026-01-01T00:00:00Z'),
      }),
    }))
    expect(html).toContain('教室一：摄像头已配置，录像状态未知')
    expect(html).not.toContain('教室二：摄像头已配置')
    expect(html.match(/class="room-camera-indicator/g)).toHaveLength(1)
  })
})
