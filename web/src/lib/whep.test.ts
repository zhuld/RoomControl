import { describe, expect, it } from 'vitest'
import { parseWhepError } from './whep'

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
