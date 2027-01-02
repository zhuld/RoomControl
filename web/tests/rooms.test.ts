import { describe, expect, it } from 'vitest'
import type { Room } from '../src/types'
import {
  groupRoomsByBuilding,
  roomLocationLabel,
  roomNameListLabel,
  roomStatus,
  sortBuildingNames,
} from '../src/lib/rooms'

// makeRoom：处理与make Room相关的输入并更新或返回调用方所需状态。
function makeRoom(overrides: Partial<Room> = {}): Room {
  return {
    // id 字段：存放关联对象的唯一标识。
    id: 'room-1',
    // name 字段：存放name对应的状态、配置或业务数据。
    name: 'A101',
    // building 字段：存放building对应的状态、配置或业务数据。
    building: 'A 栋',
    // buildingSortOrder 字段：存放building Sort Order对应的状态、配置或业务数据。
    buildingSortOrder: 0,
    // floor 字段：存放floor对应的状态、配置或业务数据。
    floor: '1F',
    // version 字段：存放version对应的状态、配置或业务数据。
    version: 0,
    // camera 字段：存放camera对应的状态、配置或业务数据。
    camera: null,
    // controller 字段：存放controller对应的状态、配置或业务数据。
    controller: null,
    ...overrides,
  }
}

// controller 常量：保存controller的当前状态或计算值。
const controller = {
  // id 字段：存放关联对象的唯一标识。
  id: 'controller-1',
  // name 字段：存放name对应的状态、配置或业务数据。
  name: 'Crestron',
  // adapterType 字段：存放adapter Type对应的状态、配置或业务数据。
  adapterType: 'crestron-cip',
  // host 字段：存放host对应的状态、配置或业务数据。
  host: '10.0.0.10',
  // port 字段：存放port对应的状态、配置或业务数据。
  port: 41794,
  // ipid 字段：存放关联对象的唯一标识。
  ipid: 1,
  // enabled 字段：表示对应条件是否成立或功能是否启用。
  enabled: true,
  // isOnline 字段：表示对应条件是否成立或功能是否启用。
  isOnline: true,
  // lastError 字段：存放操作失败信息或提示文本。
  lastError: null,
  // joins 字段：存放joins对应的状态、配置或业务数据。
  joins: [],
}

describe('room helpers', () => {
  it('derives status from the controller connection', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(roomStatus(makeRoom())).toBe('unconfigured')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(roomStatus(makeRoom({ controller: { ...controller, isOnline: true } }))).toBe('online')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(roomStatus(makeRoom({ controller: { ...controller, isOnline: false } }))).toBe('offline')
  })

  it('formats location and compact name lists', () => {
    expect(roomLocationLabel(makeRoom({ building: '', floor: '' }))).toBe(
      '未分配楼栋 · 未分配楼层 · A101',
    )
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(roomNameListLabel(['A101', 'A102', 'A103', 'A104'])).toBe('A101、A102、A103 等')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(roomNameListLabel(['A101', 'A102'])).toBe('A101、A102')
  })

  it('sorts building names numerically', () => {
    // rooms 常量：保存待展示或处理的对象集合。
    const rooms = [
      makeRoom({ building: '10F', buildingSortOrder: 0 }),
      makeRoom({ building: '2F', buildingSortOrder: 0 }),
    ]

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(sortBuildingNames(rooms)).toEqual(['2F', '10F'])
  })

  it('groups rooms by building and floor', () => {
    // groups 常量：保存groups的当前状态或计算值。
    const groups = groupRoomsByBuilding([
      makeRoom({ id: '1', building: 'A 栋', floor: '1F' }),
      makeRoom({ id: '2', building: 'A 栋', floor: '2F' }),
      makeRoom({ id: '3', building: 'B 栋', floor: '1F' }),
    ])

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups.map((group) => group.building)).toEqual(['A 栋', 'B 栋'])
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups[0].floors.map((floor) => floor.floor)).toEqual(['1F', '2F'])
  })
})
