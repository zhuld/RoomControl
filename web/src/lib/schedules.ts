import type { Schedule, ScheduleKind } from '../types'

// 同一任务在多间教室各生成一个目标；界面按 GroupId 合并成一行。
export interface ScheduleGroup {
  // 分组键：有 groupId 用 groupId，否则用单条任务 id。
  key: string
  // 批量任务共享的分组 ID；单独创建时为 null。
  groupId: string | null
  // 分组共有的任务名称。
  name: string
  // 分组共有的重复方式。
  kind: ScheduleKind
  // 分组共有的目标控制点名称。
  joinName: string
  // 分组覆盖的教室名称列表（已去重）。
  roomNames: string[]
  // 该分组下的原始任务目标。
  targets: Schedule[]
  // 组内任一目标启用即为 true。
  enabled: boolean
  // 组内所有目标中最早的下次执行时间（UTC ISO 字符串）。
  nextRunAtUtc: string | null
  // 组内目标的星期位掩码并集。
  weekdayMask: number
  // 按周任务的本地执行时刻（HH:mm）。
  localTime: string
  // 一次性任务的执行时间（UTC ISO 字符串）。
  runAtUtc: string | null
}

// 将同一批量任务的多个目标按 groupId 合并为一行；没有 groupId 的任务各自成组。
export function groupSchedules(schedules: Schedule[]): ScheduleGroup[] {
  const groups = new Map<string, ScheduleGroup>()
  for (const schedule of schedules) {
    const key = schedule.groupId ?? schedule.id
    const existing = groups.get(key)
    if (!existing) {
      groups.set(key, {
        key,
        groupId: schedule.groupId,
        name: schedule.name,
        kind: schedule.kind,
        joinName: schedule.joinName,
        roomNames: [schedule.roomName],
        targets: [schedule],
        enabled: schedule.enabled,
        nextRunAtUtc: schedule.nextRunAtUtc,
        weekdayMask: schedule.weekdayMask,
        localTime: schedule.localTime,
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
