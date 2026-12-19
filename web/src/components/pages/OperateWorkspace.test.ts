import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { MediaMtxState, Room } from '../../types'
import OperateWorkspace from './OperateWorkspace.vue'

const room: Room = {
  id: 'room-1',
  name: '教室',
  building: '楼栋',
  buildingSortOrder: 0,
  floor: '1',
  version: 1,
  camera: {
    cameraRtspUrl: 'rtsp://camera/live',
    cameraUsername: '',
    cameraWebRtcUrl: '/api/rooms/room-1/camera/webrtc',
  },
  controller: {
    id: 'controller-1',
    name: '中控',
    adapterType: 'cip',
    host: '127.0.0.1',
    port: 41794,
    ipid: 3,
    enabled: true,
    isOnline: true,
    lastError: null,
    joins: [{
      id: 'join-1',
      name: '开关',
      sendJoinNumber: 1,
      stateJoinNumber: 1,
      enableJoinNumber: 0,
      stateSnapshot: { digitalValue: false, lastReportedAtUtc: null },
      enableSnapshot: null,
      showConfirmationPopup: false,
      version: 1,
    }],
  },
}

function renderWorkspace(mediaMtxState: MediaMtxState, selectedRoom: Room = room) {
  return renderToString(createSSRApp({
    render: () => h(OperateWorkspace, {
      rooms: [selectedRoom],
      selectedRoomId: selectedRoom.id,
      currentUser: { username: 'operator', role: 'operator' },
      hubState: 'connected',
      mediaMtxState,
      lastHubEventAt: null,
      receipts: [],
      schedules: [],
      now: new Date('2026-01-01T00:00:00Z'),
      trafficEntries: [],
      trafficLoading: false,
      trafficError: '',
    }),
  }))
}

describe('视频服务状态', () => {
  it.each([
    ['unavailable', '视频服务暂不可用'],
    ['unknown', '无法确认视频服务状态'],
  ] as const)('服务状态为 %s 时显示提示而不是播放器', async (state, message) => {
    const html = await renderWorkspace(state)
    expect(html).toContain(message)
    expect(html).not.toContain('<iframe')
  })

  it('服务可用时显示播放器', async () => {
    const html = await renderWorkspace('available')
    expect(html).toContain('<iframe')
    expect(html).toContain('/api/rooms/room-1/camera/webrtc?controls=true&amp;t=0')
    expect(html).not.toContain('aria-label="录像列表"')
  })

  it('PTZ 能力未检测到时不显示云台控件', async () => {
    const html = await renderWorkspace('available')
    expect(html).not.toContain('aria-label="摄像头 PTZ 控制"')
    expect(html).not.toContain('aria-label="云台控制"')
  })

  it('未配置摄像头时不显示视频窗口并正常显示设备控制', async () => {
    const html = await renderWorkspace('unavailable', { ...room, camera: null })
    expect(html).not.toContain('aria-label="教室视频画面"')
    expect(html).not.toContain('视频服务暂不可用')
    expect(html).not.toContain('<iframe')
    expect(html).toContain('开关')
  })
})
