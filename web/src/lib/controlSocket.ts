// 实时通道连接状态：与原有连接状态取值一致，界面状态栏直接复用。
export type ControlSocketState = 'connecting' | 'connected' | 'disconnected'

// 可注入的 WebSocket 工厂，便于测试替换；默认使用浏览器原生 WebSocket。
export type WebSocketFactory = (url: string) => WebSocket

// 实时通道配置项，缺省值与 docs/realtime-protocol.md 保持一致。
export interface ControlSocketOptions {
  createSocket?: WebSocketFactory
  reconnectDelayMs?: number
  maxReconnectDelayMs?: number
  heartbeatCheckMs?: number
  serverTimeoutMs?: number
  requestTimeoutMs?: number
}

// 进行中的客户端请求：服务端以 ack 或 error 回应对应 requestId。
interface PendingRequest {
  resolve: () => void
  reject: (error: Error) => void
  timer: ReturnType<typeof setTimeout>
}

// 重连退避的初始延迟与上限（毫秒）；上限与旧版固定重试间隔一致。
const DEFAULT_RECONNECT_DELAY_MS = 1_000
const DEFAULT_MAX_RECONNECT_DELAY_MS = 5_000
// 心跳检查间隔与服务端失联判定（毫秒）；服务端每 15 秒发送 ping。
const DEFAULT_HEARTBEAT_CHECK_MS = 5_000
const DEFAULT_SERVER_TIMEOUT_MS = 30_000
// 单次订阅请求等待 ack/error 的超时时间（毫秒）。
const DEFAULT_REQUEST_TIMEOUT_MS = 10_000

// 拼接当前站点同源的实时 WebSocket 地址；Cookie 随同源握手自动携带。
export function defaultControlSocketUrl(): string {
  const scheme = window.location.protocol === 'https:' ? 'wss' : 'ws'
  return `${scheme}://${window.location.host}/ws/control`
}

// 纯 WebSocket 实时通道客户端：自动重连、心跳检测、请求确认与事件分发。
export class ControlSocket {
  // 连接状态变化回调；界面据此切换“平台已连接/连接中/已断开”。
  onStateChange?: (state: ControlSocketState) => void
  // 服务端事件回调：event 为事件名，payload 为原样载荷。
  onEvent?: (event: string, payload: unknown) => void
  // 首次连接及每次重连成功后触发；调用方在此重新订阅房间并校准快照。
  onConnected?: () => void | Promise<void>

  private readonly url: string
  private readonly createSocket: WebSocketFactory
  private readonly reconnectDelayMs: number
  private readonly maxReconnectDelayMs: number
  private readonly heartbeatCheckMs: number
  private readonly serverTimeoutMs: number
  private readonly requestTimeoutMs: number

  private socket: WebSocket | null = null
  private state: ControlSocketState = 'disconnected'
  private closed = false
  private reconnectAttempt = 0
  private reconnectTimer: ReturnType<typeof setTimeout> | undefined
  private heartbeatTimer: ReturnType<typeof setInterval> | undefined
  private lastMessageAt = 0
  private requestSeq = 0
  private readonly pending = new Map<string, PendingRequest>()

  constructor(url: string, options: ControlSocketOptions = {}) {
    this.url = url
    this.createSocket = options.createSocket ?? ((target) => new WebSocket(target))
    this.reconnectDelayMs = options.reconnectDelayMs ?? DEFAULT_RECONNECT_DELAY_MS
    this.maxReconnectDelayMs = options.maxReconnectDelayMs ?? DEFAULT_MAX_RECONNECT_DELAY_MS
    this.heartbeatCheckMs = options.heartbeatCheckMs ?? DEFAULT_HEARTBEAT_CHECK_MS
    this.serverTimeoutMs = options.serverTimeoutMs ?? DEFAULT_SERVER_TIMEOUT_MS
    this.requestTimeoutMs = options.requestTimeoutMs ?? DEFAULT_REQUEST_TIMEOUT_MS
  }

  // 当前连接状态；只读快照供调用方判断是否需要补拉快照。
  get currentState(): ControlSocketState {
    return this.state
  }

  // 发起连接；断线后自动按指数退避重连，直到显式调用 close()。
  start(): void {
    this.closed = false
    this.connect()
  }

  // 主动关闭连接并停止重连；重复调用安全。
  close(): void {
    this.closed = true
    this.clearReconnect()
    this.stopHeartbeat()
    this.rejectPending(new Error('实时连接已关闭。'))
    const socket = this.socket
    this.socket = null
    if (socket) {
      this.detach(socket)
      try {
        socket.close(1000)
      } catch {
        // 连接尚未建立或已关闭，忽略关闭异常。
      }
    }
    this.setState('disconnected')
  }

  // 订阅指定教室的状态推送。
  subscribeRoom(roomId: string): Promise<void> {
    return this.request('subscribe.room', { roomId })
  }

  // 批量订阅教室状态推送：按每批 500 个分片发送，避免逐条订阅耗尽入站消息配额。
  async subscribeRooms(roomIds: string[]): Promise<void> {
    const chunks: string[][] = []
    for (let index = 0; index < roomIds.length; index += 500) {
      chunks.push(roomIds.slice(index, index + 500))
    }
    await Promise.all(chunks.map((chunk) => this.request('subscribe.rooms', { roomIds: chunk })))
  }

  // 取消订阅指定教室。
  unsubscribeRoom(roomId: string): Promise<void> {
    return this.request('unsubscribe.room', { roomId })
  }

  // 订阅指定中控的原始通讯；仅管理员会收到 ack，其余账号收到 forbidden 错误。
  subscribeTraffic(controllerId: string): Promise<void> {
    return this.request('subscribe.traffic', { controllerId })
  }

  // 取消订阅指定中控的原始通讯。
  unsubscribeTraffic(controllerId: string): Promise<void> {
    return this.request('unsubscribe.traffic', { controllerId })
  }

  // 建立一次 WebSocket 连接并挂载事件处理；构造失败时按退避重试。
  private connect(): void {
    if (this.closed) return
    this.setState('connecting')
    let socket: WebSocket
    try {
      socket = this.createSocket(this.url)
    } catch {
      this.scheduleReconnect()
      return
    }
    this.socket = socket
    socket.onopen = () => {
      if (this.socket !== socket) return
      this.reconnectAttempt = 0
      this.lastMessageAt = Date.now()
      this.setState('connected')
      this.startHeartbeat()
      // onConnected 内部负责订阅与快照校准；失败不产生未处理的 Promise 拒绝。
      void Promise.resolve(this.onConnected?.()).catch(() => undefined)
    }
    socket.onmessage = (message) => {
      if (this.socket !== socket) return
      // 任意服务端消息（含 ping）都证明连接存活。
      this.lastMessageAt = Date.now()
      this.handleMessage(message.data)
    }
    socket.onclose = (event) => {
      if (this.socket !== socket) return
      this.handleSocketClosed(event.code)
    }
    // 浏览器在 onerror 后紧跟 onclose；断线统一由 onclose 处理，这里只避免未处理错误。
    socket.onerror = () => undefined
  }

  // 连接关闭后的统一清理：拒绝未完成请求、切到断开状态并安排重连。
  // 服务端以 4401 表示会话已失效，继续重连只会重复被拒，因此停止自动重试，等待重新登录后新建连接。
  private handleSocketClosed(closeCode?: number): void {
    this.stopHeartbeat()
    this.socket = null
    this.rejectPending(new Error('实时连接已断开。'))
    this.setState('disconnected')
    if (this.closed) return
    if (closeCode === 4401) {
      this.closed = true
      return
    }
    this.scheduleReconnect()
  }

  // 按指数退避安排下一次连接尝试。
  private scheduleReconnect(): void {
    if (this.closed || this.reconnectTimer !== undefined) return
    const delay = Math.min(
      this.reconnectDelayMs * 2 ** this.reconnectAttempt,
      this.maxReconnectDelayMs,
    )
    this.reconnectAttempt += 1
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = undefined
      this.connect()
    }, delay)
  }

  // 清理待执行的重连定时器。
  private clearReconnect(): void {
    if (this.reconnectTimer !== undefined) {
      clearTimeout(this.reconnectTimer)
      this.reconnectTimer = undefined
    }
  }

  // 启动服务端心跳失联检测：超过窗口未收到任何消息即关闭连接触发重连。
  private startHeartbeat(): void {
    this.stopHeartbeat()
    this.heartbeatTimer = setInterval(() => {
      if (this.state !== 'connected') return
      if (Date.now() - this.lastMessageAt <= this.serverTimeoutMs) return
      const socket = this.socket
      if (!socket) return
      this.detach(socket)
      try {
        socket.close()
      } catch {
        // 忽略关闭异常，后续仍按连接关闭处理。
      }
      this.handleSocketClosed()
    }, this.heartbeatCheckMs)
  }

  // 停止心跳检测定时器。
  private stopHeartbeat(): void {
    if (this.heartbeatTimer !== undefined) {
      clearInterval(this.heartbeatTimer)
      this.heartbeatTimer = undefined
    }
  }

  // 移除事件处理，避免主动关闭时触发重连逻辑。
  private detach(socket: WebSocket): void {
    socket.onopen = null
    socket.onmessage = null
    socket.onclose = null
    socket.onerror = null
  }

  // 解析一条服务端 JSON 消息并分发；非文本或非法 JSON 直接忽略。
  private handleMessage(data: unknown): void {
    if (typeof data !== 'string') return
    let message: unknown
    try {
      message = JSON.parse(data)
    } catch {
      return
    }
    if (!message || typeof message !== 'object') return
    const record = message as Record<string, unknown>
    switch (record.type) {
      case 'event':
        if (typeof record.event === 'string') this.onEvent?.(record.event, record.payload)
        break
      case 'ping':
        this.sendRaw({ type: 'pong' })
        break
      case 'pong':
        break
      case 'ack':
        this.settleRequest(record.requestId, null)
        break
      case 'error':
        if (typeof record.message === 'string') {
          this.settleRequest(record.requestId, new Error(record.message))
        }
        break
      default:
        break
    }
  }

  // 以 requestId 结束等待中的请求：error 为空表示成功确认。
  private settleRequest(requestId: unknown, error: Error | null): void {
    if (typeof requestId !== 'string') return
    const pending = this.pending.get(requestId)
    if (!pending) return
    this.pending.delete(requestId)
    clearTimeout(pending.timer)
    if (error) pending.reject(error)
    else pending.resolve()
  }

  // 发送带 requestId 的请求并等待服务端 ack/error。
  private request(type: string, fields: Record<string, unknown>): Promise<void> {
    if (!this.socket || this.socket.readyState !== 1 || this.state !== 'connected') {
      return Promise.reject(new Error('实时连接未建立。'))
    }
    const requestId = `req-${++this.requestSeq}`
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(requestId)
        reject(new Error('实时请求超时。'))
      }, this.requestTimeoutMs)
      this.pending.set(requestId, { resolve, reject, timer })
      if (!this.sendRaw({ type, requestId, ...fields })) {
        this.pending.delete(requestId)
        clearTimeout(timer)
        reject(new Error('实时连接已断开。'))
      }
    })
  }

  // 直接写出 JSON 文本消息；连接未打开时返回 false。
  private sendRaw(message: Record<string, unknown>): boolean {
    const socket = this.socket
    if (!socket || socket.readyState !== 1) return false
    try {
      socket.send(JSON.stringify(message))
      return true
    } catch {
      return false
    }
  }

  // 拒绝全部等待中的请求并清理超时定时器。
  private rejectPending(error: Error): void {
    for (const pending of this.pending.values()) {
      clearTimeout(pending.timer)
      pending.reject(error)
    }
    this.pending.clear()
  }

  // 更新状态并在变化时通知调用方。
  private setState(state: ControlSocketState): void {
    if (this.state === state) return
    this.state = state
    this.onStateChange?.(state)
  }
}
