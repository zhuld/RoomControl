import type { Schedule, ScheduleKind } from '../types'

// 同一任务在多间教室各生成一个目标；界面按 GroupId 合并成一行。
export interface ScheduleGroup {
  // key 字段：存放key对应的状态、配置或业务数据。
  key: string
  // groupId 字段：存放关联对象的唯一标识。
  groupId: string | null
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
  // kind 字段：存放kind对应的状态、配置或业务数据。
  kind: ScheduleKind
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: string
  // roomNames 字段：存放供界面展示或处理的集合。
  roomNames: string[]
  // targets 字段：存放targets对应的状态、配置或业务数据。
  targets: Schedule[]
  // enabled 字段：表示对应条件是否成立或功能是否启用。
  enabled: boolean
  // nextRunAtUtc 字段：存放next Run At Utc对应的状态、配置或业务数据。
  nextRunAtUtc: string | null
  // weekdayMask 字段：存放weekday Mask对应的状态、配置或业务数据。
  weekdayMask: number
  // localTime 字段：存放相关事件或状态的时间。
  localTime: string
  // runAtUtc 字段：存放run At Utc对应的状态、配置或业务数据。
  runAtUtc: string | null
}

// groupSchedules：处理与group Schedules相关的输入并更新或返回调用方所需状态。
export function groupSchedules(schedules: Schedule[]): ScheduleGroup[] {
  // groups 常量：保存groups的当前状态或计算值。
  const groups = new Map<string, ScheduleGroup>()
  for (const schedule of schedules) {
    // key 常量：保存key的当前状态或计算值。
    const key = schedule.groupId ?? schedule.id
    // existing 常量：保存existing的当前状态或计算值。
    const existing = groups.get(key)
    if (!existing) {
      groups.set(key, {
        key,
        // groupId 字段：存放关联对象的唯一标识。
        groupId: schedule.groupId,
        // name 字段：存放name对应的状态、配置或业务数据。
        name: schedule.name,
        // kind 字段：存放kind对应的状态、配置或业务数据。
        kind: schedule.kind,
        // joinName 字段：存放join Name对应的状态、配置或业务数据。
        joinName: schedule.joinName,
        // roomNames 字段：存放供界面展示或处理的集合。
        roomNames: [schedule.roomName],
        // targets 字段：存放targets对应的状态、配置或业务数据。
        targets: [schedule],
        // enabled 字段：表示对应条件是否成立或功能是否启用。
        enabled: schedule.enabled,
        // nextRunAtUtc 字段：存放next Run At Utc对应的状态、配置或业务数据。
        nextRunAtUtc: schedule.nextRunAtUtc,
        // weekdayMask 字段：存放weekday Mask对应的状态、配置或业务数据。
        weekdayMask: schedule.weekdayMask,
        // localTime 字段：存放相关事件或状态的时间。
        localTime: schedule.localTime,
        // runAtUtc 字段：存放run At Utc对应的状态、配置或业务数据。
        runAtUtc: schedule.runAtUtc,
      })
      continue
    }

    if (!existing.roomNames.includes(schedule.roomName)) existing.roomNames.push(schedule.roomName)
    existing.targets.push(schedule)
    // 组内任一目标启用即视为启用；下次执行时间取最早的一个。
    existing.enabled = existing.enabled || schedule.enabled
    if (
      schedule.nextRunAtUtc &&
      (!existing.nextRunAtUtc ||
        new Date(schedule.nextRunAtUtc).getTime() < new Date(existing.nextRunAtUtc).getTime())
    ) {
      existing.nextRunAtUtc = schedule.nextRunAtUtc
    }
    if (schedule.kind === 'Once' && schedule.runAtUtc) existing.runAtUtc = schedule.runAtUtc
    existing.weekdayMask |= schedule.weekdayMask
  }

  return [...groups.values()]
}
