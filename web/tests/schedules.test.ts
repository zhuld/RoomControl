import { describe, expect, it } from 'vitest'
import type { Schedule } from '../src/types'
import { groupSchedules } from '../src/lib/schedules'

// makeSchedule：处理与make Schedule相关的输入并更新或返回调用方所需状态。
function makeSchedule(overrides: Partial<Schedule> = {}): Schedule {
  return {
    // id 字段：存放关联对象的唯一标识。
    id: 'schedule-1',
    // groupId 字段：存放关联对象的唯一标识。
    groupId: 'group-1',
    // joinMappingId 字段：存放关联对象的唯一标识。
    joinMappingId: 'join-1',
    // roomId 字段：存放关联对象的唯一标识。
    roomId: 'room-1',
    // name 字段：存放name对应的状态、配置或业务数据。
    name: '工作日开机',
    // kind 字段：存放kind对应的状态、配置或业务数据。
    kind: 'Weekly',
    // enabled 字段：表示对应条件是否成立或功能是否启用。
    enabled: true,
    // roomName 字段：存放room Name对应的状态、配置或业务数据。
    roomName: 'A101',
    // joinName 字段：存放join Name对应的状态、配置或业务数据。
    joinName: '开机',
    // runAtUtc 字段：存放run At Utc对应的状态、配置或业务数据。
    runAtUtc: null,
    // weekdayMask 字段：存放weekday Mask对应的状态、配置或业务数据。
    weekdayMask: 1,
    // localTime 字段：存放相关事件或状态的时间。
    localTime: '08:00:00',
    // nextRunAtUtc 字段：存放next Run At Utc对应的状态、配置或业务数据。
    nextRunAtUtc: '2026-12-12T00:00:00+00:00',
    // joinMapping 字段：存放join Mapping对应的状态、配置或业务数据。
    joinMapping: { id: 'join-1', name: '开机' },
    ...overrides,
  }
}

describe('groupSchedules', () => {
  it('merges targets sharing a group and keeps the earliest next run', () => {
    // groups 常量：保存groups的当前状态或计算值。
    const groups = groupSchedules([
      makeSchedule({ id: 's1', enabled: false, weekdayMask: 1 }),
      makeSchedule({
        // id 字段：存放关联对象的唯一标识。
        id: 's2',
        // roomName 字段：存放room Name对应的状态、配置或业务数据。
        roomName: 'A102',
        // enabled 字段：表示对应条件是否成立或功能是否启用。
        enabled: true,
        // weekdayMask 字段：存放weekday Mask对应的状态、配置或业务数据。
        weekdayMask: 2,
        // nextRunAtUtc 字段：存放next Run At Utc对应的状态、配置或业务数据。
        nextRunAtUtc: '2026-12-11T23:00:00+00:00',
      }),
    ])

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups).toHaveLength(1)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups[0].roomNames).toEqual(['A101', 'A102'])
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups[0].targets).toHaveLength(2)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups[0].enabled).toBe(true)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups[0].nextRunAtUtc).toBe('2026-12-11T23:00:00+00:00')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups[0].weekdayMask).toBe(3)
  })

  it('keeps schedules without a group separate', () => {
    // groups 常量：保存groups的当前状态或计算值。
    const groups = groupSchedules([
      makeSchedule({ id: 's1', groupId: null }),
      makeSchedule({ id: 's2', groupId: null }),
    ])

    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(groups).toHaveLength(2)
  })
})
