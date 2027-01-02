import { describe, expect, it, vi } from 'vitest'
import { formatBytes, formatClockMs, formatRelative, formatUptime, isOverdue, localDayBounds } from '../src/lib/format'

// now 常量：保存now的当前状态或计算值。
const now = new Date('2026-12-11T08:00:00Z').getTime()

describe('localDayBounds', () => {
  it('uses local calendar midnights across daylight saving transitions', () => {
    vi.stubEnv('TZ', 'America/New_York')
    try {
      expect(localDayBounds('2026-03-08')).toEqual({
        // startUtc 字段：存放start Utc对应的状态、配置或业务数据。
        startUtc: '2026-03-08T05:00:00.000Z',
        // endUtc 字段：存放end Utc对应的状态、配置或业务数据。
        endUtc: '2026-03-09T04:00:00.000Z',
      })
      expect(localDayBounds('2026-11-01')).toEqual({
        // startUtc 字段：存放start Utc对应的状态、配置或业务数据。
        startUtc: '2026-11-01T04:00:00.000Z',
        // endUtc 字段：存放end Utc对应的状态、配置或业务数据。
        endUtc: '2026-11-02T05:00:00.000Z',
      })
    } finally {
      vi.unstubAllEnvs()
    }
  })
})

describe('formatRelative', () => {
  it('formats future and past durations', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative(new Date(now + 5_000), now)).toBe('刚刚')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative(new Date(now + 30_000), now)).toBe('30 秒后')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative(new Date(now - 30_000), now)).toBe('30 秒前')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative(new Date(now + 2 * 60_000), now)).toBe('2 分钟后')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative(new Date(now - 3 * 3_600_000), now)).toBe('3 小时前')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative(new Date(now + 2 * 86_400_000), now)).toBe('2 天后')
  })

  it('returns a placeholder for missing or invalid values', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative(null, now)).toBe('—')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatRelative('not-a-date', now)).toBe('—')
  })
})

describe('isOverdue', () => {
  it('keeps a one-minute tolerance and ignores missing values', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isOverdue(new Date(now - 30_000), now)).toBe(false)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isOverdue(new Date(now - 61_000), now)).toBe(true)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isOverdue(null, now)).toBe(false)
  })
})

describe('service status formatting', () => {
  it('formats byte sizes and uptime durations', () => {
    expect(formatBytes(512)).toBe('512 B')
    expect(formatBytes(1536)).toBe('1.5 KB')
    expect(formatBytes(2 * 1024 * 1024)).toBe('2.0 MB')
    expect(formatBytes(null)).toBe('—')
    expect(formatUptime(42)).toBe('42 秒')
    expect(formatUptime(3 * 3600 + 5 * 60)).toBe('3 小时 5 分钟')
    expect(formatUptime(2 * 86_400 + 3600)).toBe('2 天 1 小时')
    expect(formatUptime(null)).toBe('—')
  })

  it('formats clock values with millisecond precision', () => {
    expect(formatClockMs(null)).toBe('—')
    expect(formatClockMs('not-a-date')).toBe('—')
    expect(formatClockMs('2026-12-11T08:00:00.123Z')).toMatch(/^\d{2}:\d{2}:\d{2}\.123$/)
  })
})
