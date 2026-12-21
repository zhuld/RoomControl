export type BackendStatus = 'connecting' | 'connected' | 'disconnected'

const RETRY_MS = 5_000
const TIMEOUT_MS = 5_000

export function monitorBackend(onChange: (status: BackendStatus) => void) {
  let status: BackendStatus = 'connecting'
  let stopped = false
  let timer: ReturnType<typeof setTimeout> | undefined
  const controller = new AbortController()

  async function check() {
    let next: BackendStatus = 'disconnected'
    try {
      const response = await fetch('/health', {
        cache: 'no-store',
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
