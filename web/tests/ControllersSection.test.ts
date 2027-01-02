import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { ControllerTypeOption, Room } from '../src/types'
import ControllersSection from '../src/components/settings/ControllersSection.vue'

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
  camera: null,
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
    joins: [],
  },
}

// renderSection：处理与render Section相关的输入并更新或返回调用方所需状态。
function renderSection(rooms: Room[], selectedRoomId: string, controllerTypes: ControllerTypeOption[] = []) {
  return renderToString(createSSRApp({
    // render 字段：存放render对应的状态、配置或业务数据。
    render: () => h(ControllersSection, {
      rooms,
      // modelValue 字段：存放model Value对应的状态、配置或业务数据。
      modelValue: selectedRoomId,
      // controllerTypes 字段：存放controller Types对应的状态、配置或业务数据。
      controllerTypes,
    }),
  }))
}

describe('教室操作入口', () => {
  it.each([
    ['在线', room],
    ['离线', { ...room, controller: { ...room.controller!, isOnline: false } }],
    ['未接入', { ...room, controller: null }],
  ])('中控%s时可以跳转', async (_status, selectedRoom) => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderSection([selectedRoom], selectedRoom.id)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).toContain('转到教室操作')
  })

  it('没有选中教室时不显示跳转按钮', async () => {
    // html 常量：保存html的当前状态或计算值。
    const html = await renderSection([], '')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(html).not.toContain('转到教室操作')
  })

  it('新建中控时主机地址为空，编辑时保留已有地址', async () => {
    const controllerTypes: ControllerTypeOption[] = [{
      key: 'cip',
      displayName: 'Crestron',
      description: 'CIP',
      defaultHost: '',
      defaultPort: 41794,
      defaultIpid: 3,
    }]
    const newHtml = await renderSection([{ ...room, controller: null }], room.id, controllerTypes)
    const existingHtml = await renderSection([room], room.id, controllerTypes)

    expect(newHtml).toMatch(/<input name="host"[^>]*value=""[^>]*required/)
    expect(existingHtml).toMatch(/<input name="host"[^>]*value="127\.0\.0\.1"[^>]*required/)
  })
})
