import type { ControllerInfo, FeedbackTone, Room } from '../types'

// 教室状态、位置名称与分组排序在总览、操作和配置页共用同一套口径。
export type RoomStatus = Exclude<StatusFilter, 'all'>
// 教室状态筛选值：包含「全部」。
export type StatusFilter = (typeof roomStatusFilters)[number]['value']

// 状态筛选的唯一定义来源：筛选按钮、状态标签与色调都从这里取。
export const roomStatusFilters = [
  { value: 'all', label: '全部' },
  { value: 'online', label: '在线', tone: 'success' },
  { value: 'offline', label: '离线', tone: 'danger' },
  { value: 'unconfigured', label: '未接入', tone: 'warning' },
] as const satisfies readonly { value: string; label: string; tone?: FeedbackTone }[]

// 教室未填写楼栋时显示的占位名称。
const UNASSIGNED_BUILDING = '未分配楼栋'
// 教室未填写楼层时显示的占位名称。
const UNASSIGNED_FLOOR = '未分配楼层'
/** 未设置排序的楼栋排在最后，与后端 int.MaxValue 语义一致。 */
const MAX_SORT_ORDER = 2_147_483_647

// 带数字感知的中文排序，保证「2F」排在「10F」之前。
export const collator = new Intl.Collator('zh-CN', { numeric: true, sensitivity: 'base' })

// 返回教室所在楼栋名称，未填写时使用占位文案。
export function buildingOf(room: Room): string {
  return room.building?.trim() || UNASSIGNED_BUILDING
}

// 返回教室所在楼层名称，未填写时使用占位文案。
export function floorOf(room: Room): string {
  return room.floor?.trim() || UNASSIGNED_FLOOR
}

// 根据是否配置中控及其在线状态得出教室状态。
export function roomStatus(room: Room): RoomStatus {
  if (!room.controller) return 'unconfigured'
  return room.controller.isOnline ? 'online' : 'offline'
}

// 统计符合状态筛选条件的教室数量；all 返回总数。
export function countRooms(rooms: Room[], status: StatusFilter): number {
  return status === 'all' ? rooms.length : rooms.filter((room) => roomStatus(room) === status).length
}

// 查找教室状态对应的筛选定义（含文案与色调）。
function statusFilterOf(room: Room) {
  const status = roomStatus(room)
  return roomStatusFilters.find((filter) => filter.value === status)
}

// 返回教室状态的中文标签。
export function roomStatusLabel(room: Room): string {
  return statusFilterOf(room)?.label ?? roomStatus(room)
}

// 返回教室状态对应的提示色调。
export function roomStatusTone(room: Room): FeedbackTone {
  const filter = statusFilterOf(room)
  return filter && 'tone' in filter ? filter.tone : 'neutral'
}

/** 教室完整位置，例如「A楼 · 3F · A301」；未分配的楼栋/楼层显示占位文案。 */
export function roomLocationLabel(room: Room, separator = ' · '): string {
  return [buildingOf(room), floorOf(room), room.name].join(separator)
}

/** 中控地址摘要：host:port 与 IPID，供总览、操作台与配置页共用。 */
export function controllerAddress(
  controller: Pick<ControllerInfo, 'host' | 'port' | 'ipid'>,
): string {
  return `${controller.host}:${controller.port} · IPID ${controller.ipid}`
}

/** 教室名称的紧凑列表，超过上限时以「等」收尾。 */
export function roomNameListLabel(names: string[], limit = 3): string {
  return names.length <= limit
    ? names.join('、')
    : `${names.slice(0, limit).join('、')} 等`
}

/** 按楼栋排序号聚合并排序楼栋名称，楼栋选择器与分组共用。 */
export function sortBuildingNames(rooms: Room[]): string[] {
  // 每个楼栋取首次出现教室的排序号，避免同一楼栋不同教室排序号不一致。
  const sortOrders = new Map<string, number>()
  for (const room of rooms) {
    const building = buildingOf(room)
    if (!sortOrders.has(building)) {
      sortOrders.set(building, room.buildingSortOrder ?? MAX_SORT_ORDER)
    }
  }
  // 先按楼栋排序号，再按中文数字感知名称排序。
  return [...sortOrders.keys()].sort(
    (left, right) =>
      (sortOrders.get(left) ?? MAX_SORT_ORDER) - (sortOrders.get(right) ?? MAX_SORT_ORDER) ||
      collator.compare(left, right),
  )
}

// 按楼栋排序号、楼栋、楼层、教室名称依次排序，返回新数组而不修改原数组。
export function sortRoomsByLocation(rooms: Room[]): Room[] {
  return [...rooms].sort(
    (left, right) =>
      (left.buildingSortOrder ?? MAX_SORT_ORDER) - (right.buildingSortOrder ?? MAX_SORT_ORDER) ||
      collator.compare(buildingOf(left), buildingOf(right)) ||
      collator.compare(floorOf(left), floorOf(right)) ||
      collator.compare(left.name, right.name),
  )
}

// 同一楼层下的教室集合。
export interface RoomFloorGroup {
  // 楼层名称（未分配时使用占位文案）。
  floor: string
  // 该楼层的教室列表。
  rooms: Room[]
}

// 同一楼栋及其楼层分组。
export interface RoomBuildingGroup {
  // 楼栋名称（未分配时使用占位文案）。
  building: string
  // 该楼栋下的楼层分组。
  floors: RoomFloorGroup[]
}

// 按楼栋 → 楼层分组；组内教室保持调用方传入的顺序。
export function groupRoomsByBuilding(rooms: Room[]): RoomBuildingGroup[] {
  // 两级映射：楼栋 → 楼层 → 教室列表，保持插入顺序。
  const grouped = new Map<string, Map<string, Room[]>>()
  // 记录每个楼栋的排序号，用于最终排序。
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

  // 楼栋按排序号再按名称排序，楼层按名称排序。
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
