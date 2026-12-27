// 统一的时间与状态文本格式，避免各页面出现不同的相对时间口径。

// toDate：处理与to Date相关的输入并更新或返回调用方所需状态。
function toDate(value: string | Date | null | undefined): Date | null {
  if (!value) return null
  // date 常量：保存相关事件或状态的时间值。
  const date = value instanceof Date ? value : new Date(value)
  return Number.isNaN(date.getTime()) ? null : date
}

// formatDateTime：将输入格式化为对应的界面文本。
export function formatDateTime(value: string | Date | null | undefined): string {
  // date 常量：保存相关事件或状态的时间值。
  const date = toDate(value)
  return date ? date.toLocaleString('zh-CN', { hour12: false }) : '—'
}

// localDayBounds：处理与local Day Bounds相关的输入并更新或返回调用方所需状态。
export function localDayBounds(value: string): { startUtc: string; endUtc: string } {
  // start 常量：保存start的当前状态或计算值。
  const start = new Date(`${value}T00:00:00`)
  // end 常量：保存end的当前状态或计算值。
  const end = new Date(start)
  end.setDate(end.getDate() + 1)
  return { startUtc: start.toISOString(), endUtc: end.toISOString() }
}

// formatClock：将输入格式化为对应的界面文本。
export function formatClock(value: string | Date | null | undefined): string {
  // date 常量：保存相关事件或状态的时间值。
  const date = toDate(value)
  return date ? date.toLocaleTimeString('zh-CN', { hour12: false }) : '—'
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
  // date 常量：保存相关事件或状态的时间值。
  const date = toDate(value)
  if (!date) return '—'
  // deltaSeconds 常量：保存delta Seconds的当前状态或计算值。
  const deltaSeconds = Math.round((date.getTime() - now) / 1000)
  // future 常量：保存future的当前状态或计算值。
  const future = deltaSeconds > 0
  // abs 常量：保存abs的当前状态或计算值。
  const abs = Math.abs(deltaSeconds)

  if (abs < 10) return '刚刚'
  if (abs < 60) return future ? `${abs} 秒后` : `${abs} 秒前`
  if (abs < 3600) {
    // minutes 常量：保存minutes的当前状态或计算值。
    const minutes = Math.round(abs / 60)
    return future ? `${minutes} 分钟后` : `${minutes} 分钟前`
  }
  if (abs < 86_400) {
    // hours 常量：保存hours的当前状态或计算值。
    const hours = Math.round(abs / 3600)
    return future ? `${hours} 小时后` : `${hours} 小时前`
  }
  if (abs < 604_800) {
    // days 常量：保存days的当前状态或计算值。
    const days = Math.round(abs / 86_400)
    return future ? `${days} 天后` : `${days} 天前`
  }
  return formatDateTime(date)
}

/** 计划时间超过 1 分钟仍未推进即视为逾期，避免时钟抖动造成误报。 */
const OVERDUE_TOLERANCE_MS = 60_000

// isOverdue：判断输入是否满足相应条件并返回布尔结果。
export function isOverdue(value: string | Date | null | undefined, now = Date.now()): boolean {
  // date 常量：保存相关事件或状态的时间值。
  const date = toDate(value)
  return date !== null && date.getTime() < now - OVERDUE_TOLERANCE_MS
}

