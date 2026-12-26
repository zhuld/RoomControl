import type { FeedbackTone, Room } from '../types'

// 教室状态、位置名称与分组排序在总览、操作和配置页共用同一套口径。
export type RoomStatus = Exclude<StatusFilter, 'all'>
// StatusFilter 类型：限定Status Filter可用的数据形状或取值。
export type StatusFilter = (typeof roomStatusFilters)[number]['value']

// 状态筛选的唯一定义来源：筛选按钮、状态标签与色调都从这里取。
export const roomStatusFilters = [
  { value: 'all', label: '全部' },
  { value: 'online', label: '在线', tone: 'success' },
  { value: 'offline', label: '离线', tone: 'danger' },
  { value: 'unconfigured', label: '未接入', tone: 'warning' },
] as const satisfies readonly { value: string; label: string; tone?: FeedbackTone }[]

// UNASSIGNED_BUILDING 常量：保存UNASSIGNED BUILDING的当前状态或计算值。
const UNASSIGNED_BUILDING = '未分配楼栋'
// UNASSIGNED_FLOOR 常量：保存UNASSIGNED FLOOR的当前状态或计算值。
const UNASSIGNED_FLOOR = '未分配楼层'
/** 未设置排序的楼栋排在最后，与后端 int.MaxValue 语义一致。 */
const MAX_SORT_ORDER = 2_147_483_647

// 带数字感知的中文排序，保证「2F」排在「10F」之前。
export const collator = new Intl.Collator('zh-CN', { numeric: true, sensitivity: 'base' })

// buildingOf：处理与building Of相关的输入并更新或返回调用方所需状态。
export function buildingOf(room: Room): string {
  return room.building?.trim() || UNASSIGNED_BUILDING
}

// floorOf：处理与floor Of相关的输入并更新或返回调用方所需状态。
export function floorOf(room: Room): string {
  return room.floor?.trim() || UNASSIGNED_FLOOR
}

// roomStatus：处理与room Status相关的输入并更新或返回调用方所需状态。
export function roomStatus(room: Room): RoomStatus {
  if (!room.controller) return 'unconfigured'
  return room.controller.isOnline ? 'online' : 'offline'
}

// countRooms：处理与count Rooms相关的输入并更新或返回调用方所需状态。
export function countRooms(rooms: Room[], status: StatusFilter): number {
  return status === 'all' ? rooms.length : rooms.filter((room) => roomStatus(room) === status).length
}

// statusFilterOf：处理与status Filter Of相关的输入并更新或返回调用方所需状态。
function statusFilterOf(room: Room) {
  // status 常量：保存status的当前状态或计算值。
  const status = roomStatus(room)
  return roomStatusFilters.find((filter) => filter.value === status)
}

// roomStatusLabel：处理与room Status Label相关的输入并更新或返回调用方所需状态。
export function roomStatusLabel(room: Room): string {
  return statusFilterOf(room)?.label ?? roomStatus(room)
}

// roomStatusTone：处理与room Status Tone相关的输入并更新或返回调用方所需状态。
export function roomStatusTone(room: Room): FeedbackTone {
  // filter 常量：保存用户输入的筛选条件。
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
  // sortOrders 常量：保存sort Orders的当前状态或计算值。
  const sortOrders = new Map<string, number>()
  for (const room of rooms) {
    // building 常量：保存building的当前状态或计算值。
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

// sortRoomsByLocation：处理与sort Rooms By Location相关的输入并更新或返回调用方所需状态。
export function sortRoomsByLocation(rooms: Room[]): Room[] {
  return [...rooms].sort(
    (left, right) =>
      (left.buildingSortOrder ?? MAX_SORT_ORDER) - (right.buildingSortOrder ?? MAX_SORT_ORDER) ||
      collator.compare(buildingOf(left), buildingOf(right)) ||
      collator.compare(floorOf(left), floorOf(right)) ||
      collator.compare(left.name, right.name),
  )
}

// RoomFloorGroup 接口：约束Room Floor Group所需的数据结构及字段类型。
export interface RoomFloorGroup {
  // floor 字段：存放floor对应的状态、配置或业务数据。
  floor: string
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
}

// RoomBuildingGroup 接口：约束Room Building Group所需的数据结构及字段类型。
export interface RoomBuildingGroup {
  // building 字段：存放building对应的状态、配置或业务数据。
  building: string
  // floors 字段：存放floors对应的状态、配置或业务数据。
  floors: RoomFloorGroup[]
}

// 按楼栋 → 楼层分组；组内教室保持调用方传入的顺序。
export function groupRoomsByBuilding(rooms: Room[]): RoomBuildingGroup[] {
  // grouped 常量：保存grouped的当前状态或计算值。
  const grouped = new Map<string, Map<string, Room[]>>()
  // buildingSortOrders 常量：保存building Sort Orders的当前状态或计算值。
  const buildingSortOrders = new Map<string, number>()
  for (const room of rooms) {
    // building 常量：保存building的当前状态或计算值。
    const building = buildingOf(room)
    // floor 常量：保存floor的当前状态或计算值。
    const floor = floorOf(room)
    if (!buildingSortOrders.has(building)) {
      buildingSortOrders.set(building, room.buildingSortOrder ?? MAX_SORT_ORDER)
    }
    // floors 常量：保存floors的当前状态或计算值。
    const floors = grouped.get(building) ?? new Map<string, Room[]>()
    grouped.set(building, floors)
    // floorRooms 常量：保存待展示或处理的对象集合。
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
      // floors 字段：存放floors对应的状态、配置或业务数据。
      floors: [...floors.entries()]
        .sort(([left], [right]) => collator.compare(left, right))
        .map(([floor, floorRooms]) => ({ floor, rooms: floorRooms })),
    }))
}
