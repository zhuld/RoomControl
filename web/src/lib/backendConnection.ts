// 后端健康检查连接状态。
export type BackendStatus = 'connecting' | 'connected' | 'disconnected'

// 两次健康检查之间的间隔（毫秒）。
const RETRY_MS = 5_000
// 单次健康检查请求的超时时间（毫秒）。
const TIMEOUT_MS = 5_000

// 持续轮询 /health 监控后端连通性；状态变化时回调 onChange，返回停止监控的清理函数。
export function monitorBackend(onChange: (status: BackendStatus) => void) {
  // 最近一次已通知给调用方的状态。
  let status: BackendStatus = 'connecting'
  // 是否已调用清理函数，停止后续轮询。
  let stopped = false
  // 下一次健康检查的定时器句柄。
  let timer: ReturnType<typeof setTimeout> | undefined
  // 用于在卸载时中断进行中的健康检查请求。
  const controller = new AbortController()

  // 发起一次健康检查，并按固定间隔安排下一次检查。
  async function check() {
    let next: BackendStatus = 'disconnected'
    try {
      const response = await fetch('/health', {
        // 禁用缓存，确保拿到实时健康状态。
        cache: 'no-store',
        // 同时响应组件卸载中止与单次请求超时。
        signal: AbortSignal.any([controller.signal, AbortSignal.timeout(TIMEOUT_MS)]),
      })
      if (response.ok) {
        const body: { status?: unknown } = await response.json()
        if (body.status === 'ok') next = 'connected'
      }
    } catch {
      // 健康检查失败时继续轮询，直到服务恢复。
    }
    if (stopped) return
    if (status !== next) {
      status = next
      onChange(status)
    }
    timer = setTimeout(check, RETRY_MS)
  }

  void check()
  return () => {
    stopped = true
    controller.abort()
    if (timer !== undefined) clearTimeout(timer)
  }
}
