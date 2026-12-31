// 摄像头 WebRTC 播放状态机：通过同源 WHEP 代理建立 RTCPeerConnection，
// 把 HTTP/SDP/ICE/播放失败统一转换为中文错误，供操作台直接展示。

export type CameraPlaybackPhase = 'idle' | 'connecting' | 'playing' | 'blocked' | 'error'

export interface CameraPlaybackError {
  // 稳定错误代码，便于排查与前端分支判断。
  code: string
  // 面向操作人员的中文说明与排查建议。
  message: string
  // 是否建议点击重新连接后重试。
  retryable: boolean
}

export interface CameraPlaybackCallbacks {
  onState: (phase: CameraPlaybackPhase, error?: CameraPlaybackError) => void
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

// 解析 WHEP 代理返回的错误：优先使用后端中文 message，任何情况下都不直接展示英文原文。
export function parseWhepError(status: number, body: string): CameraPlaybackError {
  let parsed: unknown
  try {
    parsed = JSON.parse(body)
  } catch {
    parsed = null
  }

  if (isRecord(parsed) && typeof parsed.message === 'string' && parsed.message.trim()) {
    return {
      code: typeof parsed.code === 'string' && parsed.code ? parsed.code : 'camera_playback_failed',
      message: parsed.message,
      retryable: typeof parsed.retryable === 'boolean' ? parsed.retryable : true,
    }
  }

  if (status === 401) {
    return { code: 'auth_expired', message: '登录状态已失效，请刷新页面后重新登录。', retryable: false }
  }
  if (status === 403) {
    return { code: 'forbidden', message: '没有权限查看该教室的摄像头画面，请联系管理员确认账号权限。', retryable: false }
  }
  if (status === 404) {
    return { code: 'camera_not_found', message: '摄像头画面不可用，请确认教室摄像头配置后重试。', retryable: true }
  }
  if (status === 429) {
    return { code: 'rate_limited', message: '操作过于频繁，请稍后重试。', retryable: true }
  }
  if (status >= 500) {
    return {
      code: 'camera_playback_failed',
      message: '视频服务暂时无法提供画面，请稍后重试；若持续失败请联系管理员。',
      retryable: true,
    }
  }
  return { code: 'camera_playback_failed', message: '摄像头画面无法显示，请重新连接。', retryable: true }
}

export class CameraWhepPlayer {
  private readonly video: HTMLVideoElement
  private readonly callbacks: CameraPlaybackCallbacks
  private pc: RTCPeerConnection | null = null
  private abort: AbortController | null = null
  private sessionUrl: string | null = null
  private generation = 0
  private requestTimedOut = false
  private requestTimer: number | null = null
  private disconnectTimer: number | null = null
  private playing = false

  constructor(video: HTMLVideoElement, callbacks: CameraPlaybackCallbacks) {
    this.video = video
    this.callbacks = callbacks
  }

  // 建立新播放会话；会先关闭旧连接并按需清理旧会话。
  start(url: string): void {
    void this.startInternal(url)
  }

  // 主动停止播放并通知服务端关闭 WHEP 会话。
  stop(): void {
    this.generation += 1
    this.cleanup(true)
  }

  // 浏览器阻止自动播放时，由用户点击触发恢复播放。
  async resume(): Promise<void> {
    await this.tryPlay(this.generation)
  }

  private emit(phase: CameraPlaybackPhase, error?: CameraPlaybackError): void {
    this.callbacks.onState(phase, error)
  }

  private async startInternal(url: string): Promise<void> {
    this.stop()
    const run = ++this.generation
    this.requestTimedOut = false
    this.emit('connecting')

    if (typeof RTCPeerConnection === 'undefined' || typeof MediaStream === 'undefined') {
      this.fail(run, {
        code: 'browser_unsupported',
        message: '当前浏览器不支持 WebRTC 视频播放，请使用最新版 Chrome 或 Edge 打开操作台。',
        retryable: false,
      })
      return
    }

    this.abort = new AbortController()
    const pc = new RTCPeerConnection({ iceServers: [] })
    this.pc = pc
    const localStream = new MediaStream()
    this.video.srcObject = localStream

    // 摄像头画面只接收，不采集本机摄像头与麦克风。
    pc.addTransceiver('video', { direction: 'recvonly' })
    pc.addTransceiver('audio', { direction: 'recvonly' })

    pc.ontrack = (event) => {
      if (run !== this.generation) return
      const incoming = event.streams[0]
      if (incoming) {
        if (this.video.srcObject !== incoming) this.video.srcObject = incoming
        for (const track of incoming.getTracks()) this.watchTrackEnded(track, run)
      } else {
        localStream.addTrack(event.track)
        this.watchTrackEnded(event.track, run)
      }
      void this.tryPlay(run)
    }

    pc.onconnectionstatechange = () => {
      if (run !== this.generation) return
      if (pc.connectionState === 'connected') {
        this.clearDisconnectTimer()
        void this.tryPlay(run)
      } else if (pc.connectionState === 'disconnected') {
        this.scheduleDisconnectFailure(run)
      } else if (pc.connectionState === 'failed') {
        this.fail(run, {
          code: 'connection_failed',
          message: '摄像头视频连接失败，请检查摄像头网络与视频服务后重试。',
          retryable: true,
        })
      }
    }

    try {
      const offer = await pc.createOffer()
      if (run !== this.generation) return
      await pc.setLocalDescription(offer)
      if (run !== this.generation) return
      await this.waitForIceGathering(pc, this.abort.signal)
      if (run !== this.generation) return

      const offerSdp = pc.localDescription?.sdp ?? offer.sdp
      if (!offerSdp) {
        this.fail(run, {
          code: 'invalid_offer',
          message: '无法生成视频播放请求，请重新连接。',
          retryable: true,
        })
        return
      }

      this.requestTimer = window.setTimeout(() => {
        this.requestTimedOut = true
        this.abort?.abort()
      }, 20_000)

      let response: Response
      try {
        response = await fetch(url, {
          method: 'POST',
          headers: { 'Content-Type': 'application/sdp', Accept: 'application/sdp' },
          body: offerSdp,
          credentials: 'same-origin',
          signal: this.abort.signal,
        })
      } catch (error) {
        if (run !== this.generation) return
        this.clearRequestTimer()
        if (error instanceof DOMException && error.name === 'AbortError') {
          if (this.requestTimedOut) {
            this.fail(run, {
              code: 'playback_timeout',
              message: '视频连接超时，请检查摄像头与视频服务状态后重试。',
              retryable: true,
            })
          }
          return
        }
        this.fail(run, {
          code: 'network_error',
          message: '无法连接视频服务，请检查网络连接后重试。',
          retryable: true,
        })
        return
      }
      this.clearRequestTimer()
      if (run !== this.generation) return

      if (!response.ok) {
        const bodyText = await response.text().catch(() => '')
        if (run !== this.generation) return
        this.fail(run, parseWhepError(response.status, bodyText))
        return
      }

      const answerSdp = await response.text()
      if (run !== this.generation) return
      if (!answerSdp.trim()) {
        this.fail(run, {
          code: 'invalid_whep_response',
          message: '视频服务返回了无效的播放响应，请稍后重试。',
          retryable: true,
        })
        return
      }

      const location = response.headers.get('Location')
      if (location) this.sessionUrl = new URL(location, window.location.href).toString()
      await pc.setRemoteDescription({ type: 'answer', sdp: answerSdp })
    } catch (error) {
      if (run !== this.generation) return
      this.clearRequestTimer()
      const message = error instanceof DOMException && error.name === 'NotSupportedError'
        ? '当前浏览器不支持 WebRTC 视频播放，请使用最新版 Chrome 或 Edge 打开操作台。'
        : '视频服务返回了无效的播放响应，请稍后重试。'
      this.fail(run, {
        code: error instanceof DOMException && error.name === 'NotSupportedError'
          ? 'browser_unsupported'
          : 'invalid_whep_response',
        message,
        retryable: error instanceof DOMException && error.name === 'NotSupportedError' ? false : true,
      })
    }
  }

  // 等待本地 ICE 候选收集完成；无 STUN 时通常很快，超时后仍使用已有候选继续。
  private waitForIceGathering(pc: RTCPeerConnection, signal: AbortSignal): Promise<void> {
    if (pc.iceGatheringState === 'complete') return Promise.resolve()
    return new Promise((resolve) => {
      let settled = false
      const finish = () => {
        if (settled) return
        settled = true
        window.clearTimeout(timer)
        pc.removeEventListener('icegatheringstatechange', handleStateChange)
        pc.removeEventListener('icecandidate', handleCandidate)
        signal.removeEventListener('abort', finish)
        resolve()
      }
      const handleStateChange = () => {
        if (pc.iceGatheringState === 'complete') finish()
      }
      const handleCandidate = (event: RTCPeerConnectionIceEvent) => {
        if (event.candidate === null) finish()
      }
      const timer = window.setTimeout(finish, 2_000)
      pc.addEventListener('icegatheringstatechange', handleStateChange)
      pc.addEventListener('icecandidate', handleCandidate)
      signal.addEventListener('abort', finish, { once: true })
      if (signal.aborted) finish()
    })
  }

  private watchTrackEnded(track: MediaStreamTrack, run: number): void {
    track.onended = () => {
      if (run !== this.generation) return
      this.fail(run, {
        code: 'stream_ended',
        message: '摄像头画面已中断，请点击重新连接。',
        retryable: true,
      })
    }
  }

  private scheduleDisconnectFailure(run: number): void {
    if (this.disconnectTimer !== null) return
    this.disconnectTimer = window.setTimeout(() => {
      this.disconnectTimer = null
      if (run !== this.generation) return
      if (this.pc?.connectionState === 'disconnected') {
        this.fail(run, {
          code: 'connection_lost',
          message: '摄像头画面连接已中断，请点击重新连接。',
          retryable: true,
        })
      }
    }, 3_000)
  }

  private async tryPlay(run: number): Promise<void> {
    if (run !== this.generation || this.playing) return
    try {
      await this.video.play()
      if (run !== this.generation) return
      this.playing = true
      this.emit('playing')
    } catch (error) {
      if (run !== this.generation) return
      if (error instanceof DOMException && error.name === 'NotAllowedError') {
        this.emit('blocked')
        return
      }
      if (error instanceof DOMException && error.name === 'AbortError') return
      this.fail(run, {
        code: 'playback_failed',
        message: '摄像头画面无法播放，请点击重新连接。',
        retryable: true,
      })
    }
  }

  private fail(run: number, error: CameraPlaybackError): void {
    if (run !== this.generation) return
    this.cleanup(true)
    this.generation += 1
    this.emit('error', error)
  }

  private cleanup(sendDelete: boolean): void {
    this.clearRequestTimer()
    this.clearDisconnectTimer()
    this.abort?.abort()
    this.abort = null

    const pc = this.pc
    this.pc = null
    if (pc) {
      pc.ontrack = null
      pc.onconnectionstatechange = null
      try {
        pc.close()
      } catch {
        // 连接已处于关闭状态时忽略。
      }
    }

    const currentStream = this.video.srcObject
    if (currentStream instanceof MediaStream) {
      for (const track of currentStream.getTracks()) track.onended = null
    }
    this.video.srcObject = null
    this.playing = false

    const session = this.sessionUrl
    this.sessionUrl = null
    if (sendDelete && session) {
      void fetch(session, { method: 'DELETE', credentials: 'same-origin', keepalive: true }).catch(() => {
        // 会话清理失败不影响前端错误展示，MediaMTX 会随连接断开回收资源。
      })
    }
  }

  private clearRequestTimer(): void {
    if (this.requestTimer !== null) {
      window.clearTimeout(this.requestTimer)
      this.requestTimer = null
    }
  }

  private clearDisconnectTimer(): void {
    if (this.disconnectTimer !== null) {
      window.clearTimeout(this.disconnectTimer)
      this.disconnectTimer = null
    }
  }
}

export function createCameraWhepPlayer(
  video: HTMLVideoElement,
  callbacks: CameraPlaybackCallbacks,
): CameraWhepPlayer {
  return new CameraWhepPlayer(video, callbacks)
}
