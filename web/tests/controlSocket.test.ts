import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ControlSocket } from '../src/lib/controlSocket'

// 可手动驱动的假 WebSocket，用于验证协议编解码、确认与重连逻辑。
class FakeWebSocket {
  readyState = 0
  sent: string[] = []
  closed = false
  onopen: ((event: Event) => void) | null = null
  onmessage: ((event: MessageEvent) => void) | null = null
  onclose: ((event: CloseEvent) => void) | null = null
  onerror: ((event: Event) => void) | null = null

  readonly url: string

  constructor(url: string) {
    this.url = url
  }

  send(data: string): void {
    this.sent.push(data)
  }

  close(): void {
    this.closed = true
    this.readyState = 3
  }

  // 模拟服务端完成握手。
  open(): void {
    this.readyState = 1
    this.onopen?.(new Event('open'))
  }

  // 模拟服务端推送一条 JSON 消息。
  receive(message: Record<string, unknown>): void {
    this.onmessage?.(new MessageEvent('message', { data: JSON.stringify(message) }))
  }

  // 模拟连接被服务端或网络关闭；默认 1006 表示异常断开。
  drop(code = 1006): void {
    this.readyState = 3
    this.onclose?.(new CloseEvent('close', { code }))
  }

  // 读取最后一条发送的 JSON 消息。
  lastSent(): Record<string, unknown> {
    return JSON.parse(this.sent[this.sent.length - 1]) as Record<string, unknown>
  }
}

// 创建使用假 WebSocket 的客户端，并记录每次创建的连接实例。
function createClient() {
  const sockets: FakeWebSocket[] = []
  const states: string[] = []
  const events: Array<{ event: string; payload: unknown }> = []
  const onConnected = vi.fn()
  const client = new ControlSocket('ws://localhost/ws/control', {
    createSocket: (url) => {
      const socket = new FakeWebSocket(url)
      sockets.push(socket)
      return socket as unknown as WebSocket
    },
  })
  client.onStateChange = (state) => states.push(state)
  client.onEvent = (event, payload) => events.push({ event, payload })
  client.onConnected = onConnected
  return { client, sockets, states, events, onConnected }
}

describe('ControlSocket', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('connects, subscribes a room and resolves on ack', async () => {
    const { client, sockets, states, onConnected } = createClient()
    client.start()
    expect(states).toEqual(['connecting'])
    expect(sockets).toHaveLength(1)

    sockets[0].open()
    expect(states).toEqual(['connecting', 'connected'])
    expect(onConnected).toHaveBeenCalledTimes(1)

    const pending = client.subscribeRoom('room-1')
    const subscribe = sockets[0].lastSent()
    expect(subscribe).toMatchObject({ type: 'subscribe.room', roomId: 'room-1' })
    expect(typeof subscribe.requestId).toBe('string')

    sockets[0].receive({ type: 'ack', requestId: subscribe.requestId })
    await expect(pending).resolves.toBeUndefined()
  })

  it('sends batch room subscriptions in chunks and resolves on ack', async () => {
    const { client, sockets } = createClient()
    client.start()
    sockets[0].open()

    const roomIds = Array.from({ length: 501 }, (_, index) => `room-${index}`)
    const pending = client.subscribeRooms(roomIds)
    expect(sockets[0].sent).toHaveLength(2)
    const first = JSON.parse(sockets[0].sent[0]) as Record<string, unknown>
    const second = JSON.parse(sockets[0].sent[1]) as Record<string, unknown>
    expect(first).toMatchObject({ type: 'subscribe.rooms' })
    expect((first.roomIds as string[]).length).toBe(500)
    expect((second.roomIds as string[]).length).toBe(1)

    sockets[0].receive({ type: 'ack', requestId: first.requestId })
    sockets[0].receive({ type: 'ack', requestId: second.requestId })
    await expect(pending).resolves.toBeUndefined()
  })

  it('dispatches room events and replies to server ping with pong', () => {
    const { client, sockets, events } = createClient()
    client.start()
    sockets[0].open()

    sockets[0].receive({
      type: 'event',
      event: 'joinStateChanged',
      payload: { joinNumber: 6, value: true },
    })
    expect(events).toEqual([
      { event: 'joinStateChanged', payload: { joinNumber: 6, value: true } },
    ])

    sockets[0].receive({ type: 'ping' })
    expect(sockets[0].lastSent()).toEqual({ type: 'pong' })
  })

  it('rejects a request when the server returns an error', async () => {
    const { client, sockets } = createClient()
    client.start()
    sockets[0].open()

    const pending = client.subscribeTraffic('controller-1')
    const request = sockets[0].lastSent()
    expect(request).toMatchObject({ type: 'subscribe.traffic', controllerId: 'controller-1' })

    sockets[0].receive({
      type: 'error',
      requestId: request.requestId,
      code: 'forbidden',
      message: '只有管理员可以查看通讯数据。',
    })
    await expect(pending).rejects.toThrow('只有管理员可以查看通讯数据。')
  })

  it('rejects pending requests when the connection drops', async () => {
    const { client, sockets } = createClient()
    client.start()
    sockets[0].open()

    const pending = client.subscribeRoom('room-1')
    sockets[0].drop()
    await expect(pending).rejects.toThrow('实时连接已断开。')
  })

  it('reconnects with backoff and notifies onConnected again after reopen', async () => {
    const { client, sockets, states, onConnected } = createClient()
    client.start()
    sockets[0].open()
    expect(onConnected).toHaveBeenCalledTimes(1)

    sockets[0].drop()
    expect(states).toEqual(['connecting', 'connected', 'disconnected'])

    vi.advanceTimersByTime(999)
    expect(sockets).toHaveLength(1)
    vi.advanceTimersByTime(1)
    expect(sockets).toHaveLength(2)
    expect(states).toEqual(['connecting', 'connected', 'disconnected', 'connecting'])

    sockets[1].open()
    expect(onConnected).toHaveBeenCalledTimes(2)
    expect(client.currentState).toBe('connected')
  })

  it('treats a silent server as disconnected and reconnects', () => {
    const { client, sockets, states } = createClient()
    client.start()
    sockets[0].open()

    // 服务端每 15 秒应有 ping；超过 30 秒没有任何消息即判定失联并关闭重连。
    vi.advanceTimersByTime(30_000)
    expect(sockets[0].closed).toBe(false)
    vi.advanceTimersByTime(5_000)
    expect(sockets[0].closed).toBe(true)
    expect(states).toContain('disconnected')

    vi.advanceTimersByTime(1_000)
    expect(sockets).toHaveLength(2)
  })

  it('keeps the connection alive while server pings arrive', () => {
    const { client, sockets } = createClient()
    client.start()
    sockets[0].open()

    for (let elapsed = 0; elapsed < 60_000; elapsed += 15_000) {
      vi.advanceTimersByTime(15_000)
      sockets[0].receive({ type: 'ping' })
    }
    expect(sockets[0].closed).toBe(false)
    expect(sockets).toHaveLength(1)
  })

  it('stops reconnecting after close', () => {
    const { client, sockets, states } = createClient()
    client.start()
    sockets[0].open()

    client.close()
    expect(sockets[0].closed).toBe(true)
    expect(states[states.length - 1]).toBe('disconnected')

    vi.advanceTimersByTime(60_000)
    expect(sockets).toHaveLength(1)
  })

  it('stops reconnecting when the server closes with 4401 session expired', () => {
    const { client, sockets, states } = createClient()
    client.start()
    sockets[0].open()

    sockets[0].drop(4401)
    expect(states[states.length - 1]).toBe('disconnected')

    vi.advanceTimersByTime(60_000)
    expect(sockets).toHaveLength(1)
  })
})
