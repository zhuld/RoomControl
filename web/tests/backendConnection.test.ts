import { afterEach, describe, expect, it, vi } from 'vitest'
import { monitorBackend, type BackendStatus } from '../src/lib/backendConnection'

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('平台连接监测', () => {
  it('启动失败和运行时断线后持续重试，并在健康检查恢复时通知', async () => {
    vi.useFakeTimers()
    // fetchMock 常量：保存fetch Mock的当前状态或计算值。
    const fetchMock = vi.fn()
      .mockRejectedValueOnce(new TypeError('network error'))
      .mockResolvedValueOnce(new Response(null, { status: 503 }))
      .mockResolvedValueOnce(Response.json({ status: 'ok' }))
      .mockResolvedValueOnce(new Response(null, { status: 503 }))
      .mockResolvedValueOnce(Response.json({ status: 'ok' }))
    vi.stubGlobal('fetch', fetchMock)
    // states 常量：保存states的当前状态或计算值。
    const states: BackendStatus[] = []
    // stop 常量：保存stop的当前状态或计算值。
    const stop = monitorBackend((status) => states.push(status))

    await vi.advanceTimersByTimeAsync(0)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(states).toEqual(['disconnected'])
    await vi.advanceTimersByTimeAsync(5_000)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(states).toEqual(['disconnected'])
    await vi.advanceTimersByTimeAsync(5_000)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(states).toEqual(['disconnected', 'connected'])
    await vi.advanceTimersByTimeAsync(10_000)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(states).toEqual(['disconnected', 'connected', 'disconnected', 'connected'])
    // stop 方法：执行该对象的stop操作并更新或返回所需状态。
    stop()
    await vi.advanceTimersByTimeAsync(10_000)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(fetchMock).toHaveBeenCalledTimes(5)
  })

  it('不把返回 HTML 的代理错误页面当成健康服务，停止后忽略未完成的请求', async () => {
    vi.useFakeTimers()
    // resolveFetch 变量：保存resolve Fetch的当前状态或计算值。
    let resolveFetch!: (response: Response) => void
    vi.stubGlobal('fetch', vi.fn()
      .mockResolvedValueOnce(new Response('<html></html>'))
      .mockImplementationOnce(() => new Promise<Response>((resolve) => { resolveFetch = resolve })))
    // states 常量：保存states的当前状态或计算值。
    const states: BackendStatus[] = []
    // stop 常量：保存stop的当前状态或计算值。
    const stop = monitorBackend((status) => states.push(status))

    await vi.advanceTimersByTimeAsync(0)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(states).toEqual(['disconnected'])
    await vi.advanceTimersByTimeAsync(5_000)
    // stop 方法：执行该对象的stop操作并更新或返回所需状态。
    stop()
    // resolveFetch 方法：执行该对象的resolve Fetch操作并更新或返回所需状态。
    resolveFetch(Response.json({ status: 'ok' }))
    await vi.advanceTimersByTimeAsync(0)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(states).toEqual(['disconnected'])
  })
})
