// 统一的时间与状态文本格式，避免各页面出现不同的相对时间口径。

// 将字符串或 Date 转为合法 Date；空值或无法解析时返回 null。
function toDate(value: string | Date | null | undefined): Date | null {
  if (!value) return null
  const date = value instanceof Date ? value : new Date(value)
  return Number.isNaN(date.getTime()) ? null : date
}

// 格式化为本地日期时间文本（24 小时制）；无效值显示「—」。
export function formatDateTime(value: string | Date | null | undefined): string {
  const date = toDate(value)
  return date ? date.toLocaleString('zh-CN', { hour12: false }) : '—'
}

// 计算某个本地日期（YYYY-MM-DD）当天 00:00 至次日 00:00 对应的 UTC 时间范围。
export function localDayBounds(value: string): { startUtc: string; endUtc: string } {
  // 不带时区后缀的日期时间字符串按浏览器本地时区解释。
  const start = new Date(`${value}T00:00:00`)
  // 用 setDate 加一天，自动处理跨月、跨年与夏令时。
  const end = new Date(start)
  end.setDate(end.getDate() + 1)
  return { startUtc: start.toISOString(), endUtc: end.toISOString() }
}

// 格式化为本地时刻文本（24 小时制）；无效值显示「—」。
export function formatClock(value: string | Date | null | undefined): string {
  const date = toDate(value)
  return date ? date.toLocaleTimeString('zh-CN', { hour12: false }) : '—'
}

// 格式化为带毫秒的本地时刻文本；通讯监视等需要毫秒精度时使用。
export function formatClockMs(value: string | Date | null | undefined): string {
  const date = toDate(value)
  if (!date) return '—'
  const clock = date.toLocaleTimeString('zh-CN', { hour12: false })
  return `${clock}.${String(date.getMilliseconds()).padStart(3, '0')}`
}

// formatBytes：把字节数格式化为易读的大小文本。
export function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) return '—'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(1)} GB`
}

// formatUptime：把运行时长秒数格式化为天/小时/分钟。
export function formatUptime(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds < 0) return '—'
  const totalSeconds = Math.floor(seconds)
  if (totalSeconds < 60) return `${totalSeconds} 秒`
  const totalMinutes = Math.floor(totalSeconds / 60)
  if (totalMinutes < 60) return `${totalMinutes} 分钟`
  const totalHours = Math.floor(totalMinutes / 60)
  if (totalHours < 24) return `${totalHours} 小时 ${totalMinutes % 60} 分钟`
  return `${Math.floor(totalHours / 24)} 天 ${totalHours % 24} 小时`
}

// 相对时间同时支持过去与未来，用于计划执行时间与回执。
export function formatRelative(value: string | Date | null | undefined, now = Date.now()): string {
  const date = toDate(value)
  if (!date) return '—'
  // 目标时间与当前时间的差值（秒，四舍五入）：正数表示未来。
  const deltaSeconds = Math.round((date.getTime() - now) / 1000)
  const future = deltaSeconds > 0
  const abs = Math.abs(deltaSeconds)

  if (abs < 10) return '刚刚'
  if (abs < 60) return future ? `${abs} 秒后` : `${abs} 秒前`
  if (abs < 3600) {
    const minutes = Math.round(abs / 60)
    return future ? `${minutes} 分钟后` : `${minutes} 分钟前`
  }
  if (abs < 86_400) {
    const hours = Math.round(abs / 3600)
    return future ? `${hours} 小时后` : `${hours} 小时前`
  }
  if (abs < 604_800) {
    const days = Math.round(abs / 86_400)
    return future ? `${days} 天后` : `${days} 天前`
  }
  // 超过一周时直接显示绝对日期时间。
  return formatDateTime(date)
}

/** 计划时间超过 1 分钟仍未推进即视为逾期，避免时钟抖动造成误报。 */
const OVERDUE_TOLERANCE_MS = 60_000

// 计划时间早于当前时间超过容忍窗口时视为逾期；无效值返回 false。
export function isOverdue(value: string | Date | null | undefined, now = Date.now()): boolean {
  const date = toDate(value)
  return date !== null && date.getTime() < now - OVERDUE_TOLERANCE_MS
}

