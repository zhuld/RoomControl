import { describe, expect, it } from 'vitest'
import type { Schedule } from '../types'
import { groupSchedules } from './schedules'

function makeSchedule(overrides: Partial<Schedule> = {}): Schedule {
  return {
    id: 'schedule-1',
    groupId: 'group-1',
    joinMappingId: 'join-1',
    roomId: 'room-1',
    name: '工作日开机',
    kind: 'Weekly',
    enabled: true,
    roomName: 'A101',
    joinName: '开机',
    runAtUtc: null,
    weekdayMask: 1,
    localTime: '08:00:00',
    nextRunAtUtc: '2026-12-12T00:00:00+00:00',
    joinMapping: { id: 'join-1', name: '开机' },
    ...overrides,
  }
}

describe('groupSchedules', () => {
  it('merges targets sharing a group and keeps the earliest next run', () => {
    const groups = groupSchedules([
      makeSchedule({ id: 's1', enabled: false, weekdayMask: 1 }),
      makeSchedule({
        id: 's2',
        roomName: 'A102',
        enabled: true,
        weekdayMask: 2,
        nextRunAtUtc: '2026-12-11T23:00:00+00:00',
      }),
    ])

    expect(groups).toHaveLength(1)
    expect(groups[0].roomNames).toEqual(['A101', 'A102'])
    expect(groups[0].targets).toHaveLength(2)
    expect(groups[0].enabled).toBe(true)
    expect(groups[0].nextRunAtUtc).toBe('2026-12-11T23:00:00+00:00')
    expect(groups[0].weekdayMask).toBe(3)
  })

  it('keeps schedules without a group separate', () => {
    const groups = groupSchedules([
      makeSchedule({ id: 's1', groupId: null }),
      makeSchedule({ id: 's2', groupId: null }),
    ])

    expect(groups).toHaveLength(2)
  })
})
