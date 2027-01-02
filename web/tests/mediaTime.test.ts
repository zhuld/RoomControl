import { describe, expect, it } from 'vitest'
import { formatMediaTime, parseMediaTime } from '../src/lib/mediaTime'

describe('录像预览时间处理', () => {
  it('按视频时长格式化分秒与时分秒', () => {
    expect(formatMediaTime(0)).toBe('00:00')
    expect(formatMediaTime(65)).toBe('01:05')
    expect(formatMediaTime(3723)).toBe('1:02:03')
    expect(formatMediaTime(Number.NaN)).toBe('00:00')
    expect(formatMediaTime(-5)).toBe('00:00')
  })

  it('解析纯秒数、分秒与时分秒', () => {
    expect(parseMediaTime('75')).toBe(75)
    expect(parseMediaTime('12:34')).toBe(754)
    expect(parseMediaTime('1:02:03')).toBe(3723)
    expect(parseMediaTime(' 1：02：03 ')).toBe(3723)
  })

  it('拒绝非法时间格式', () => {
    expect(parseMediaTime('')).toBeNull()
    expect(parseMediaTime('abc')).toBeNull()
    expect(parseMediaTime('1:75')).toBeNull()
    expect(parseMediaTime('1:2:75')).toBeNull()
    expect(parseMediaTime('1:2:3:4')).toBeNull()
    expect(parseMediaTime('-5')).toBeNull()
  })
})
