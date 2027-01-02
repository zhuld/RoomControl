import { describe, expect, it, vi } from 'vitest'
import { useCameraAudio } from '../src/composables/useCameraAudio'

describe('摄像头声音', () => {
  it('默认静音，点击后同步切换视频的声音状态', async () => {
    const video = { muted: true, play: vi.fn().mockResolvedValue(undefined) }
    const onError = vi.fn()
    const audio = useCameraAudio(() => video, onError)

    expect(audio.muted.value).toBe(true)
    await audio.toggle()
    expect(audio.muted.value).toBe(false)
    expect(video.muted).toBe(false)
    expect(video.play).toHaveBeenCalledOnce()

    await audio.toggle()
    expect(audio.muted.value).toBe(true)
    expect(video.muted).toBe(true)
    expect(onError).not.toHaveBeenCalled()
  })

  it('浏览器拒绝播放时恢复静音并提示错误', async () => {
    const error = new Error('播放被阻止')
    const video = { muted: true, play: vi.fn().mockRejectedValue(error) }
    const onError = vi.fn()
    const audio = useCameraAudio(() => video, onError)

    await audio.toggle()
    expect(audio.muted.value).toBe(true)
    expect(video.muted).toBe(true)
    expect(onError).toHaveBeenCalledWith(error)
  })

  it('切换摄像头后忽略旧播放请求的失败', async () => {
    let rejectPlay!: (reason: Error) => void
    const oldVideo = { muted: true, play: vi.fn(() => new Promise<void>((_, reject) => { rejectPlay = reject })) }
    const newVideo = { muted: true, play: vi.fn().mockResolvedValue(undefined) }
    let video = oldVideo
    const onError = vi.fn()
    const audio = useCameraAudio(() => video, onError)

    const oldRequest = audio.toggle()
    audio.reset()
    video = newVideo
    await audio.toggle()
    rejectPlay(new Error('旧播放请求已中止'))
    await oldRequest

    expect(oldVideo.muted).toBe(true)
    expect(newVideo.muted).toBe(false)
    expect(audio.muted.value).toBe(false)
    expect(onError).not.toHaveBeenCalled()
  })
})
