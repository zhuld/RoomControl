import { createSSRApp, h, ref } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import * as ptzCapability from '../src/composables/useCameraPtzCapability'
import type { MediaMtxState, Room } from '../src/types'
import OperateWorkspace from '../src/components/pages/OperateWorkspace.vue'

// room 常量：保存room的当前状态或计算值。
const room: Room = {
  // id 字段：存放关联对象的唯一标识。
  id: 'room-1',
  // name 字段：存放name对应的状态、配置或业务数据。
  name: '教室',
  // building 字段：存放building对应的状态、配置或业务数据。
  building: '楼栋',
  // buildingSortOrder 字段：存放building Sort Order对应的状态、配置或业务数据。
  buildingSortOrder: 0,
  // floor 字段：存放floor对应的状态、配置或业务数据。
  floor: '1',
  // version 字段：存放version对应的状态、配置或业务数据。
  version: 1,
  // camera 字段：存放camera对应的状态、配置或业务数据。
  camera: {
    // cameraRtspUrl 字段：存放camera Rtsp Url对应的状态、配置或业务数据。
    cameraRtspUrl: 'rtsp://camera/live',
    // cameraUsername 字段：存放camera Username对应的状态、配置或业务数据。
    cameraUsername: '',
    // cameraWebRtcUrl 字段：存放camera Web Rtc Url对应的状态、配置或业务数据。
    cameraWebRtcUrl: '/api/rooms/room-1/camera/webrtc',
  },
  // controller 字段：存放controller对应的状态、配置或业务数据。
  controller: {
    // id 字段：存放关联对象的唯一标识。
    id: 'controller-1',
    // name 字段：存放name对应的状态、配置或业务数据。
    name: '中控',
    // adapterType 字段：存放adapter Type对应的状态、配置或业务数据。
    adapterType: 'cip',
    // host 字段：存放host对应的状态、配置或业务数据。
    host: '127.0.0.1',
    // port 字段：存放port对应的状态、配置或业务数据。
    port: 41794,
    // ipid 字段：存放关联对象的唯一标识。
    ipid: 3,
    // enabled 字段：表示对应条件是否成立或功能是否启用。
    enabled: true,
    // isOnline 字段：表示对应条件是否成立或功能是否启用。
    isOnline: true,
    // lastError 字段：存放操作失败信息或提示文本。
    lastError: null,
    // joins 字段：存放joins对应的状态、配置或业务数据。
    joins: [{
      // id 字段：存放关联对象的唯一标识。
      id: 'join-1',
      // name 字段：存放name对应的状态、配置或业务数据。
      name: '开关',
      // sendJoinNumber 字段：存放send Join Number对应的状态、配置或业务数据。
      sendJoinNumber: 1,
      // stateJoinNumber 字段：存放state Join Number对应的状态、配置或业务数据。
      stateJoinNumber: 1,
      // enableJoinNumber 字段：存放enable Join Number对应的状态、配置或业务数据。
      enableJoinNumber: 0,
      // stateSnapshot 字段：存放state Snapshot对应的状态、配置或业务数据。
      stateSnapshot: { digitalValue: false, lastReportedAtUtc: null },
      // enableSnapshot 字段：存放enable Snapshot对应的状态、配置或业务数据。
      enableSnapshot: null,
      // showConfirmationPopup 字段：存放show Confirmation Popup对应的状态、配置或业务数据。
      showConfirmationPopup: false,
      // version 字段：存放version对应的状态、配置或业务数据。
      version: 1,
    }],
  },
}

// renderWorkspace：处理与render Workspace相关的输入并更新或返回调用方所需状态。
function renderWorkspace(mediaMtxState: MediaMtxState, selectedRoom: Room = room) {
  return renderToString(createSSRApp({
    // render 字段：存放render对应的状态、配置或业务数据。
    render: () => h(OperateWorkspace, {
      // rooms 字段：存放供界面展示或处理的集合。
      rooms: [selectedRoom],
      // selectedRoomId 字段：存放关联对象的唯一标识。
      selectedRoomId: selectedRoom.id,
      // currentUser 字段：存放current User对应的状态、配置或业务数据。
      currentUser: { username: 'operator', role: 'operator' },
      // hubState 字段：存放hub State对应的状态、配置或业务数据。
      hubState: 'connected',
      mediaMtxState,
      // lastHubEventAt 字段：存放相关事件或状态的时间。
      lastHubEventAt: null,
      // receipts 字段：存放receipts对应的状态、配置或业务数据。
      receipts: [],
      // schedules 字段：存放schedules对应的状态、配置或业务数据。
      schedules: [],
      // now 字段：存放now对应的状态、配置或业务数据。
      now: new Date('2026-01-01T00:00:00Z'),
      // trafficEntries 字段：存放供界面展示或处理的集合。
      trafficEntries: [],
      // trafficLoading 字段：表示对应条件是否成立或功能是否启用。
      trafficLoading: false,
      // trafficError 字段：存放操作失败信息或提示文本。
      trafficError: '',
    }),
  }))
}

describe('视频服务状态', () => {
  it.each([true, false])('仅在支持云台时显示控制按钮：%s', async (supported) => {
    const spy = vi.spyOn(ptzCapability, 'useCameraPtzCapability').mockReturnValue({
      supported: ref(supported),
      probe: vi.fn().mockResolvedValue(false),
      reset: vi.fn(),
    })
    try {
      const html = await renderWorkspace('available')
      expect(html.includes('aria-label="云台控制"')).toBe(supported)
      expect(html).not.toContain('云台检测失败')
    } finally {
      spy.mockRestore()
    }
  })

  it.each([
    ['unavailable', '视频服务暂不可用'],
    ['unknown', '无法确认视频服务状态'],
  ] as const)('服务状态为 %s 时显示提示而不是播放器', async (state, message) => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderWorkspace(state)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain(message)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('<iframe')
    expect(html).not.toContain('<video')
  })

  it('服务可用时显示播放器', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderWorkspace('available')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('<video')
    expect(html).toContain('control-video-stream')
    expect(html).toMatch(/<video[^>]*\smuted(?:\s|>)/)
    expect(html).toContain('aria-label="教室 摄像头画面"')
    expect(html).not.toContain('<iframe')
    expect(html).not.toContain('aria-label="录像列表"')
  })

  it('PTZ 能力未检测到时不显示云台控件', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderWorkspace('available')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('aria-label="摄像头 PTZ 控制"')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('aria-label="云台控制"')
  })

  it('未配置摄像头时不显示视频窗口并正常显示设备控制', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderWorkspace('unavailable', { ...room, camera: null })
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('aria-label="教室视频画面"')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('视频服务暂不可用')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('<iframe')
    expect(html).not.toContain('<video')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('开关')
  })
})
