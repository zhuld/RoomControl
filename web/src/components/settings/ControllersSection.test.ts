import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it } from 'vitest'
import type { Room } from '../../types'
import ControllersSection from './ControllersSection.vue'

const room: Room = {
  id: 'room-1',
  name: '教室',
  building: '楼栋',
  buildingSortOrder: 0,
  floor: '1',
  version: 1,
  camera: null,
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
    joins: [],
  },
}

function renderSection(rooms: Room[], selectedRoomId: string) {
  return renderToString(createSSRApp({
    render: () => h(ControllersSection, {
      rooms,
      modelValue: selectedRoomId,
      controllerTypes: [],
    }),
  }))
}

describe('教室操作入口', () => {
  it.each([
    ['在线', room],
    ['离线', { ...room, controller: { ...room.controller!, isOnline: false } }],
    ['未接入', { ...room, controller: null }],
  ])('中控%s时可以跳转', async (_status, selectedRoom) => {
    const html = await renderSection([selectedRoom], selectedRoom.id)
    expect(html).toContain('转到教室操作')
  })

  it('没有选中教室时不显示跳转按钮', async () => {
    const html = await renderSection([], '')
    expect(html).not.toContain('转到教室操作')
  })
})
