// BackendStatus 类型：限定Backend Status可用的数据形状或取值。
export type BackendStatus = 'connecting' | 'connected' | 'disconnected'

// RETRY_MS 常量：保存RETRY MS的当前状态或计算值。
const RETRY_MS = 5_000
// TIMEOUT_MS 常量：保存TIMEOUT MS的当前状态或计算值。
const TIMEOUT_MS = 5_000

// monitorBackend：处理与monitor Backend相关的输入并更新或返回调用方所需状态。
export function monitorBackend(onChange: (status: BackendStatus) => void) {
  // status 变量：保存status的当前状态或计算值。
  let status: BackendStatus = 'connecting'
  // stopped 变量：保存stopped的当前状态或计算值。
  let stopped = false
  // timer 变量：保存定时器句柄，用于启动或清理。
  let timer: ReturnType<typeof setTimeout> | undefined
  // controller 常量：保存controller的当前状态或计算值。
  const controller = new AbortController()

  // check：处理与check相关的输入并更新或返回调用方所需状态。
  async function check() {
    // next 变量：保存next的当前状态或计算值。
    let next: BackendStatus = 'disconnected'
    try {
      // response 常量：保存response的当前状态或计算值。
      const response = await fetch('/health', {
        // cache 字段：存放cache对应的状态、配置或业务数据。
        cache: 'no-store',
        // signal 字段：存放signal对应的状态、配置或业务数据。
        signal: AbortSignal.any([controller.signal, AbortSignal.timeout(TIMEOUT_MS)]),
      })
      if (response.ok) {
        // body 常量：保存body的当前状态或计算值。
        const body: { status?: unknown } = await response.json()
        if (body.status === 'ok') next = 'connected'
      }
    } catch {
      // 健康检查失败时继续轮询，直到服务恢复。
    }
    if (stopped) return
    if (status !== next) {
      status = next
      // onChange 方法：执行该对象的on Change操作并更新或返回所需状态。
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
