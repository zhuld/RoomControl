import { describe, expect, it } from 'vitest'
import { formatRelative, isOverdue } from './format'

const now = new Date('2026-12-11T08:00:00Z').getTime()

describe('formatRelative', () => {
  it('formats future and past durations', () => {
    expect(formatRelative(new Date(now + 5_000), now)).toBe('刚刚')
    expect(formatRelative(new Date(now + 30_000), now)).toBe('30 秒后')
    expect(formatRelative(new Date(now - 30_000), now)).toBe('30 秒前')
    expect(formatRelative(new Date(now + 2 * 60_000), now)).toBe('2 分钟后')
    expect(formatRelative(new Date(now - 3 * 3_600_000), now)).toBe('3 小时前')
    expect(formatRelative(new Date(now + 2 * 86_400_000), now)).toBe('2 天后')
  })

  it('returns a placeholder for missing or invalid values', () => {
    expect(formatRelative(null, now)).toBe('—')
    expect(formatRelative('not-a-date', now)).toBe('—')
  })
})

describe('isOverdue', () => {
  it('keeps a one-minute tolerance and ignores missing values', () => {
    expect(isOverdue(new Date(now - 30_000), now)).toBe(false)
    expect(isOverdue(new Date(now - 61_000), now)).toBe(true)
    expect(isOverdue(null, now)).toBe(false)
  })
})
