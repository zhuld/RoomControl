import type { FeedbackTone, Room } from '../types'

// 教室状态、位置名称与分组排序在总览、操作和配置页共用同一套口径。
export type RoomStatus = Exclude<StatusFilter, 'all'>
export type StatusFilter = (typeof roomStatusFilters)[number]['value']

// 状态筛选的唯一定义来源：筛选按钮、状态标签与色调都从这里取。
export const roomStatusFilters = [
  { value: 'all', label: '全部' },
  { value: 'online', label: '在线', tone: 'success' },
  { value: 'offline', label: '离线', tone: 'danger' },
  { value: 'unconfigured', label: '未接入', tone: 'warning' },
] as const satisfies readonly { value: string; label: string; tone?: FeedbackTone }[]

const UNASSIGNED_BUILDING = '未分配楼栋'
const UNASSIGNED_FLOOR = '未分配楼层'
/** 未设置排序的楼栋排在最后，与后端 int.MaxValue 语义一致。 */
export const MAX_SORT_ORDER = 2_147_483_647

// 带数字感知的中文排序，保证「2F」排在「10F」之前。
export const collator = new Intl.Collator('zh-CN', { numeric: true, sensitivity: 'base' })

export function buildingOf(room: Room): string {
  return room.building?.trim() || UNASSIGNED_BUILDING
}

export function floorOf(room: Room): string {
  return room.floor?.trim() || UNASSIGNED_FLOOR
}

export function roomStatus(room: Room): RoomStatus {
  if (!room.controller) return 'unconfigured'
  return room.controller.isOnline ? 'online' : 'offline'
}

export function countRooms(rooms: Room[], status: StatusFilter): number {
  return status === 'all' ? rooms.length : rooms.filter((room) => roomStatus(room) === status).length
}

function statusFilterOf(room: Room) {
  const status = roomStatus(room)
  return roomStatusFilters.find((filter) => filter.value === status)
}

export function roomStatusLabel(room: Room): string {
  return statusFilterOf(room)?.label ?? roomStatus(room)
}

export function roomStatusTone(room: Room): FeedbackTone {
  const filter = statusFilterOf(room)
  return filter && 'tone' in filter ? filter.tone : 'neutral'
}

/** 教室完整位置，例如「A楼 · 3F · A301」；未分配的楼栋/楼层显示占位文案。 */
export function roomLocationLabel(room: Room, separator = ' · '): string {
  return [buildingOf(room), floorOf(room), room.name].join(separator)
}

/** 教室名称的紧凑列表，超过上限时以「等」收尾。 */
export function roomNameListLabel(names: string[], limit = 3): string {
  return names.length <= limit
    ? names.join('、')
    : `${names.slice(0, limit).join('、')} 等`
}

/** 按楼栋排序号聚合并排序楼栋名称，楼栋选择器与分组共用。 */
export function sortBuildingNames(rooms: Room[]): string[] {
  const sortOrders = new Map<string, number>()
  for (const room of rooms) {
    const building = buildingOf(room)
    if (!sortOrders.has(building)) {
      sortOrders.set(building, room.buildingSortOrder ?? MAX_SORT_ORDER)
    }
  }
  return [...sortOrders.keys()].sort(
    (left, right) =>
      (sortOrders.get(left) ?? MAX_SORT_ORDER) - (sortOrders.get(right) ?? MAX_SORT_ORDER) ||
      collator.compare(left, right),
  )
}

export function sortRoomsByLocation(rooms: Room[]): Room[] {
  return [...rooms].sort(
    (left, right) =>
      (left.buildingSortOrder ?? MAX_SORT_ORDER) - (right.buildingSortOrder ?? MAX_SORT_ORDER) ||
      collator.compare(buildingOf(left), buildingOf(right)) ||
      collator.compare(floorOf(left), floorOf(right)) ||
      collator.compare(left.name, right.name),
  )
}

export interface RoomFloorGroup {
  floor: string
  rooms: Room[]
}

export interface RoomBuildingGroup {
  building: string
  floors: RoomFloorGroup[]
}

// 按楼栋 → 楼层分组；组内教室保持调用方传入的顺序。
export function groupRoomsByBuilding(rooms: Room[]): RoomBuildingGroup[] {
  const grouped = new Map<string, Map<string, Room[]>>()
  const buildingSortOrders = new Map<string, number>()
  for (const room of rooms) {
    const building = buildingOf(room)
    const floor = floorOf(room)
    if (!buildingSortOrders.has(building)) {
      buildingSortOrders.set(building, room.buildingSortOrder ?? MAX_SORT_ORDER)
    }
    const floors = grouped.get(building) ?? new Map<string, Room[]>()
    grouped.set(building, floors)
    const floorRooms = floors.get(floor) ?? []
    floors.set(floor, floorRooms)
    floorRooms.push(room)
  }

  return [...grouped.entries()]
    .sort(([left], [right]) =>
      (buildingSortOrders.get(left) ?? MAX_SORT_ORDER) - (buildingSortOrders.get(right) ?? MAX_SORT_ORDER) ||
      collator.compare(left, right),
    )
    .map(([building, floors]) => ({
      building,
      floors: [...floors.entries()]
        .sort(([left], [right]) => collator.compare(left, right))
        .map(([floor, floorRooms]) => ({ floor, rooms: floorRooms })),
    }))
}
