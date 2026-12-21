import { afterEach, describe, expect, it, vi } from 'vitest'
import { monitorBackend, type BackendStatus } from './backendConnection'

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('平台连接监测', () => {
  it('启动失败和运行时断线后持续重试，并在健康检查恢复时通知', async () => {
    vi.useFakeTimers()
    const fetchMock = vi.fn()
      .mockRejectedValueOnce(new TypeError('network error'))
      .mockResolvedValueOnce(new Response(null, { status: 503 }))
      .mockResolvedValueOnce(Response.json({ status: 'ok' }))
      .mockResolvedValueOnce(new Response(null, { status: 503 }))
      .mockResolvedValueOnce(Response.json({ status: 'ok' }))
    vi.stubGlobal('fetch', fetchMock)
    const states: BackendStatus[] = []
    const stop = monitorBackend((status) => states.push(status))

    await vi.advanceTimersByTimeAsync(0)
    expect(states).toEqual(['disconnected'])
    await vi.advanceTimersByTimeAsync(5_000)
    expect(states).toEqual(['disconnected'])
    await vi.advanceTimersByTimeAsync(5_000)
    expect(states).toEqual(['disconnected', 'connected'])
    await vi.advanceTimersByTimeAsync(10_000)
    expect(states).toEqual(['disconnected', 'connected', 'disconnected', 'connected'])
    stop()
    await vi.advanceTimersByTimeAsync(10_000)
    expect(fetchMock).toHaveBeenCalledTimes(5)
  })

  it('不把返回 HTML 的代理错误页面当成健康服务，停止后忽略未完成的请求', async () => {
    vi.useFakeTimers()
    let resolveFetch!: (response: Response) => void
    vi.stubGlobal('fetch', vi.fn()
      .mockResolvedValueOnce(new Response('<html></html>'))
      .mockImplementationOnce(() => new Promise<Response>((resolve) => { resolveFetch = resolve })))
    const states: BackendStatus[] = []
    const stop = monitorBackend((status) => states.push(status))

    await vi.advanceTimersByTimeAsync(0)
    expect(states).toEqual(['disconnected'])
    await vi.advanceTimersByTimeAsync(5_000)
    stop()
    resolveFetch(Response.json({ status: 'ok' }))
    await vi.advanceTimersByTimeAsync(0)
    expect(states).toEqual(['disconnected'])
  })
})
