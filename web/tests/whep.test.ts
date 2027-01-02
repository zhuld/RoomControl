import { afterEach, describe, expect, it, vi } from 'vitest'
import { CameraWhepPlayer, parseWhepError } from '../src/lib/whep'

describe('WHEP 播放错误解析', () => {
  it('优先使用后端返回的中文错误与重试标记', () => {
    const error = parseWhepError(503, JSON.stringify({
      code: 'camera_auth_failed',
      message: '视频播放鉴权失败，请刷新页面后重试；若仍失败，请核对摄像头账号和密码配置。',
      retryable: true,
    }))

    expect(error.code).toBe('camera_auth_failed')
    expect(error.message).toContain('鉴权失败')
    expect(error.retryable).toBe(true)
  })

  describe('WHEP 音视频轨道', () => {
    afterEach(() => vi.unstubAllGlobals())

    it('将来自不同媒体流的音频和视频轨道合并到播放器', () => {
      type Track = { kind: string; onended: (() => void) | null }
      const streams: FakeStream[] = []
      class FakeStream {
        private tracks: Track[]
        constructor(tracks: Track[] = []) {
          this.tracks = tracks
          streams.push(this)
        }
        addTrack(track: Track) { this.tracks.push(track) }
        getTracks() { return this.tracks }
      }
      class FakePeerConnection {
        ontrack: ((event: { track: Track; streams: FakeStream[] }) => void) | null = null
        onconnectionstatechange: (() => void) | null = null
        addTransceiver = vi.fn()
        createOffer = () => new Promise<RTCSessionDescriptionInit>(() => {})
        close = vi.fn()
      }
      const peer = new FakePeerConnection()
      vi.stubGlobal('MediaStream', FakeStream)
      vi.stubGlobal('RTCPeerConnection', class {
        constructor() { return peer }
      })
      const video = Object.assign(Object.create(null) as HTMLVideoElement, {
        srcObject: null,
        play: vi.fn().mockResolvedValue(undefined),
      })
      const player = new CameraWhepPlayer(video, { onState: vi.fn() })
      player.start('/whep')

      const videoTrack: Track = { kind: 'video', onended: null }
      const audioTrack: Track = { kind: 'audio', onended: null }
      peer.ontrack?.({ track: videoTrack, streams: [new FakeStream([videoTrack])] })
      peer.ontrack?.({ track: audioTrack, streams: [new FakeStream([audioTrack])] })

      expect(peer.addTransceiver).toHaveBeenCalledWith('audio', { direction: 'recvonly' })
      expect(video.srcObject).toBe(streams[0])
      expect(streams[0].getTracks()).toEqual([videoTrack, audioTrack])
      player.stop()
    })
  })

  it('登录失效返回中文提示而不是原始状态文本', () => {
    const error = parseWhepError(401, '')

    expect(error.code).toBe('auth_expired')
    expect(error.message).toContain('登录状态已失效')
    expect(error.retryable).toBe(false)
  })

  it('无权限与不存在的响应均返回中文提示', () => {
    expect(parseWhepError(403, '').message).toContain('没有权限')
    expect(parseWhepError(404, '').message).toContain('摄像头画面不可用')
  })

  it('上游英文错误正文不会被直接展示', () => {
    const error = parseWhepError(503, '{"status":"error","error":"authentication error"}')

    expect(error.message).not.toContain('authentication error')
    expect(error.message).toContain('视频服务暂时无法提供画面')
    expect(error.retryable).toBe(true)
  })

  it('请求参数错误返回中文兜底提示', () => {
    const error = parseWhepError(400, 'bad request')

    expect(error.code).toBe('camera_playback_failed')
    expect(error.message).toContain('摄像头画面无法显示')
    expect(error.message).not.toContain('bad request')
  })
})
