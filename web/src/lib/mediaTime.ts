// 录像预览使用的时间格式化与解析：统一用 秒 作为内部单位，展示时按小时决定是否带小时位。

// 将秒数格式化为 mm:ss 或 h:mm:ss；非法值按 0 处理，便于视频元数据未就绪时安全展示。
export function formatMediaTime(seconds: number): string {
  const safe = Number.isFinite(seconds) && seconds > 0 ? Math.floor(seconds) : 0
  const hours = Math.floor(safe / 3600)
  const minutes = Math.floor((safe % 3600) / 60)
  const secs = safe % 60
  const paddedSeconds = String(secs).padStart(2, '0')
  if (hours > 0) {
    return `${hours}:${String(minutes).padStart(2, '0')}:${paddedSeconds}`
  }
  return `${String(minutes).padStart(2, '0')}:${paddedSeconds}`
}

// 解析用户输入的时间：支持纯秒数、"分:秒" 与 "时:分:秒"，兼容中文全角冒号；无效返回 null。
export function parseMediaTime(input: string): number | null {
  const normalized = input.trim().replace(/：/g, ':').replace(/\s+/g, '')
  if (!normalized) return null
  const parts = normalized.split(':')
  if (parts.length > 3 || parts.some((part) => !/^\d+$/.test(part))) return null
  const numbers = parts.map(Number)
  if (numbers.some((value) => !Number.isSafeInteger(value))) return null
  if (parts.length === 1) return numbers[0]
  const seconds = numbers[numbers.length - 1]
  const minutes = numbers[numbers.length - 2]
  if (seconds >= 60 || minutes >= 60) return null
  if (parts.length === 2) return minutes * 60 + seconds
  return numbers[0] * 3600 + minutes * 60 + seconds
}
