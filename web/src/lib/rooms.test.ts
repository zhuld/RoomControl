import { describe, expect, it } from 'vitest'
import type { Room } from '../types'
import {
  groupRoomsByBuilding,
  roomLocationLabel,
  roomNameListLabel,
  roomStatus,
  sortBuildingNames,
} from './rooms'

function makeRoom(overrides: Partial<Room> = {}): Room {
  return {
    id: 'room-1',
    name: 'A101',
    building: 'A 栋',
    buildingSortOrder: 0,
    floor: '1F',
    version: 0,
    camera: null,
    controller: null,
    ...overrides,
  }
}

const controller = {
  id: 'controller-1',
  name: 'Crestron',
  adapterType: 'crestron-cip',
  host: '10.0.0.10',
  port: 41794,
  ipid: 1,
  enabled: true,
  isOnline: true,
  lastError: null,
  joins: [],
}

describe('room helpers', () => {
  it('derives status from the controller connection', () => {
    expect(roomStatus(makeRoom())).toBe('unconfigured')
    expect(roomStatus(makeRoom({ controller: { ...controller, isOnline: true } }))).toBe('online')
    expect(roomStatus(makeRoom({ controller: { ...controller, isOnline: false } }))).toBe('offline')
  })

  it('formats location and compact name lists', () => {
    expect(roomLocationLabel(makeRoom({ building: '', floor: '' }))).toBe(
      '未分配楼栋 · 未分配楼层 · A101',
    )
    expect(roomNameListLabel(['A101', 'A102', 'A103', 'A104'])).toBe('A101、A102、A103 等')
    expect(roomNameListLabel(['A101', 'A102'])).toBe('A101、A102')
  })

  it('sorts building names numerically', () => {
    const rooms = [
      makeRoom({ building: '10F', buildingSortOrder: 0 }),
      makeRoom({ building: '2F', buildingSortOrder: 0 }),
    ]

    expect(sortBuildingNames(rooms)).toEqual(['2F', '10F'])
  })

  it('groups rooms by building and floor', () => {
    const groups = groupRoomsByBuilding([
      makeRoom({ id: '1', building: 'A 栋', floor: '1F' }),
      makeRoom({ id: '2', building: 'A 栋', floor: '2F' }),
      makeRoom({ id: '3', building: 'B 栋', floor: '1F' }),
    ])

    expect(groups.map((group) => group.building)).toEqual(['A 栋', 'B 栋'])
    expect(groups[0].floors.map((floor) => floor.floor)).toEqual(['1F', '2F'])
  })
})
