import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import { useUiPreferences } from '../../composables/useUiPreferences'
import type { CommandReceipt, Room } from '../../types'
import OverviewWorkspace from './OverviewWorkspace.vue'

describe('总览面板', () => {
  it('提供各面板的关闭按钮，并保留通过统计卡片重新展开的入口', async () => {
    // collapsed 常量：表示对应条件是否成立或功能是否启用。
    const collapsed = useUiPreferences().preferences.overviewCollapsed
    Object.assign(collapsed, { attention: true, upcoming: false, manual: false })
    try {
      // html 常量：保存html的当前状态或计算值。
      const html = await renderToString(createSSRApp({
        // render 字段：存放render对应的状态、配置或业务数据。
        render: () => h(OverviewWorkspace, {
          // rooms 字段：存放供界面展示或处理的集合。
          rooms: [],
          // schedules 字段：存放schedules对应的状态、配置或业务数据。
          schedules: [],
          // manualTasks 字段：存放manual Tasks对应的状态、配置或业务数据。
          manualTasks: [],
          // receipts 字段：存放receipts对应的状态、配置或业务数据。
          receipts: [],
          // currentUser 字段：存放current User对应的状态、配置或业务数据。
          currentUser: { username: 'admin', role: 'admin' },
          // now 字段：存放now对应的状态、配置或业务数据。
          now: new Date('2026-01-01T00:00:00Z'),
        }),
      }))
      for (const name of ['需要处理', '定时任务', '手动任务']) {
        // expect 方法：执行该对象的expect操作并更新或返回所需状态。
        expect(html).toContain(`aria-label="关闭${name}面板"`)
      }
      // expect 方法：执行该对象的expect操作并更新或返回所需状态。
      expect(html).toContain('aria-label="展开「需要处理」面板"')
      // expect 方法：执行该对象的expect操作并更新或返回所需状态。
      expect(html).toContain('aria-label="收起「定时任务」面板"')
      // expect 方法：执行该对象的expect操作并更新或返回所需状态。
      expect(html).toContain('aria-label="收起「手动任务」面板"')
    } finally {
      Object.assign(collapsed, { attention: false, upcoming: false, manual: false })
    }
  })
})

describe('总览摄像头标志', () => {
  it('仅为已配置摄像头的教室显示标志', async () => {
    // room 常量：保存room的当前状态或计算值。
    const room: Room = {
      // id 字段：存放关联对象的唯一标识。
      id: 'room-1',
      // name 字段：存放name对应的状态、配置或业务数据。
      name: '教室一',
      // building 字段：存放building对应的状态、配置或业务数据。
      building: '楼栋',
      // buildingSortOrder 字段：存放building Sort Order对应的状态、配置或业务数据。
      buildingSortOrder: 0,
      // floor 字段：存放floor对应的状态、配置或业务数据。
      floor: '一层',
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
      controller: null,
    }
    // html 常量：保存html的当前状态或计算值。
    const html = await renderToString(createSSRApp({
      // render 字段：存放render对应的状态、配置或业务数据。
      render: () => h(OverviewWorkspace, {
        // rooms 字段：存放供界面展示或处理的集合。
        rooms: [room, { ...room, id: 'room-2', name: '教室二', camera: null }],
        // schedules 字段：存放schedules对应的状态、配置或业务数据。
        schedules: [],
        // manualTasks 字段：存放manual Tasks对应的状态、配置或业务数据。
        manualTasks: [],
        // receipts 字段：存放receipts对应的状态、配置或业务数据。
        receipts: [],
        // currentUser 字段：存放current User对应的状态、配置或业务数据。
        currentUser: { username: 'viewer', role: 'viewer' },
        // now 字段：存放now对应的状态、配置或业务数据。
        now: new Date('2026-01-01T00:00:00Z'),
      }),
    }))
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('教室一：摄像头已配置，录像状态未知')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('教室二：摄像头已配置')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html.match(/class="room-camera-indicator/g)).toHaveLength(1)
  })
})

describe('总览教室操作', () => {
  // makeRoom 常量：保存make Room的当前状态或计算值。
  const makeRoom = (overrides: Partial<Room> = {}): Room => ({
    // id 字段：存放关联对象的唯一标识。
    id: 'room-1',
    // name 字段：存放name对应的状态、配置或业务数据。
    name: '教室一',
    // building 字段：存放building对应的状态、配置或业务数据。
    building: '楼栋',
    // buildingSortOrder 字段：存放building Sort Order对应的状态、配置或业务数据。
    buildingSortOrder: 0,
    // floor 字段：存放floor对应的状态、配置或业务数据。
    floor: '一层',
    // version 字段：存放version对应的状态、配置或业务数据。
    version: 1,
    // camera 字段：存放camera对应的状态、配置或业务数据。
    camera: null,
    // controller 字段：存放controller对应的状态、配置或业务数据。
    controller: {
      // id 字段：存放关联对象的唯一标识。
      id: 'controller-1',
      // name 字段：存放name对应的状态、配置或业务数据。
      name: '中控一',
      // adapterType 字段：存放adapter Type对应的状态、配置或业务数据。
      adapterType: 'CrestronCip',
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
        name: '投影',
        // sendJoinNumber 字段：存放send Join Number对应的状态、配置或业务数据。
        sendJoinNumber: 1,
        // stateJoinNumber 字段：存放state Join Number对应的状态、配置或业务数据。
        stateJoinNumber: 2,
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
    ...overrides,
  })

  // renderRoom：处理与render Room相关的输入并更新或返回调用方所需状态。
  async function renderRoom(
    // room 字段：存放room对应的状态、配置或业务数据。
    room: Room,
    // role 字段：存放role对应的状态、配置或业务数据。
    role: 'admin' | 'viewer' = 'admin',
    // receipts 字段：存放receipts对应的状态、配置或业务数据。
    receipts: CommandReceipt[] = [],
  ) {
    return renderToString(createSSRApp({
      // render 字段：存放render对应的状态、配置或业务数据。
      render: () => h(OverviewWorkspace, {
        // rooms 字段：存放供界面展示或处理的集合。
        rooms: [room],
        // schedules 字段：存放schedules对应的状态、配置或业务数据。
        schedules: [],
        // manualTasks 字段：存放manual Tasks对应的状态、配置或业务数据。
        manualTasks: [],
        receipts,
        // currentUser 字段：存放current User对应的状态、配置或业务数据。
        currentUser: { username: role, role },
        // now 字段：存放now对应的状态、配置或业务数据。
        now: new Date('2026-01-01T00:00:00Z'),
      }),
    }))
  }

  it('renders room controls as actionable buttons for operators', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderRoom(makeRoom())

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('<button type="button" class="room-join"')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('aria-label="发送「投影」指令至教室「教室一」"')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('class="room-join" disabled')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('class="room-card-main" disabled')
  })

  it('keeps room navigation disabled for read-only users', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderRoom(makeRoom(), 'viewer')

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('class="room-card-main" disabled')
  })

  it('disables a room control while its command is being sent', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderRoom(makeRoom(), 'admin', [{
      // id 字段：存放关联对象的唯一标识。
      id: 'receipt-1',
      // at 字段：存放相关事件或状态的时间。
      at: '2026-01-01T00:00:00Z',
      // roomId 字段：存放关联对象的唯一标识。
      roomId: 'room-1',
      // roomName 字段：存放room Name对应的状态、配置或业务数据。
      roomName: '教室一',
      // joinId 字段：存放关联对象的唯一标识。
      joinId: 'join-1',
      // joinName 字段：存放join Name对应的状态、配置或业务数据。
      joinName: '投影',
      // status 字段：存放status对应的状态、配置或业务数据。
      status: 'sending',
      // message 字段：存放操作失败信息或提示文本。
      message: null,
    }])

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('class="room-join" disabled')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('title="指令正在下发"')
  })

  it.each([
    ['viewer', makeRoom(), '当前账号只读'],
    ['offline', makeRoom({
      // controller 字段：存放controller对应的状态、配置或业务数据。
      controller: { ...makeRoom().controller!, isOnline: false },
    }), '中控离线'],
    ['enable signal off', makeRoom({
      // controller 字段：存放controller对应的状态、配置或业务数据。
      controller: {
        ...makeRoom().controller!,
        // joins 字段：存放joins对应的状态、配置或业务数据。
        joins: [{
          ...makeRoom().controller!.joins[0],
          // enableJoinNumber 字段：存放enable Join Number对应的状态、配置或业务数据。
          enableJoinNumber: 3,
          // enableSnapshot 字段：存放enable Snapshot对应的状态、配置或业务数据。
          enableSnapshot: { digitalValue: false, lastReportedAtUtc: null },
        }],
      },
    }), '使能信号未就绪'],
  ])('disables room control when %s', async (reason, room, title) => {
    // role 常量：保存role的当前状态或计算值。
    const role = reason === 'viewer' ? 'viewer' : 'admin'
    // html 常量：保存html的当前状态或计算值。
    const html = await renderRoom(room, role)

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('class="room-join" disabled')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain(`title="${title}"`)
  })
})
