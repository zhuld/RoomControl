import { beforeEach, describe, expect, it, vi } from 'vitest'
import { readJson } from '../src/api'
import { useCameraPtzCapability } from '../src/composables/useCameraPtzCapability'

vi.mock('../src/api', async (importOriginal) => ({
  ...await importOriginal<typeof import('../src/api')>(),
  readJson: vi.fn(),
}))

describe('摄像头云台能力检测', () => {
  beforeEach(() => vi.mocked(readJson).mockReset())

  it('检测失败时不显示云台并记录原因', async () => {
    const reason = new Error('无法连接摄像头')
    vi.mocked(readJson).mockRejectedValueOnce(reason)
    const warning = vi.spyOn(console, 'warn').mockImplementation(() => {})
    const capability = useCameraPtzCapability()
    try {
      await capability.probe('/camera/ptz-capability')
      expect(capability.supported.value).toBe(false)
      expect(warning).toHaveBeenCalledWith('摄像头云台能力检测失败', reason)
    } finally {
      warning.mockRestore()
    }
  })

  it('设备不支持云台时隐藏控制按钮', async () => {
    vi.mocked(readJson).mockResolvedValueOnce({ supportsPtz: false })
    const capability = useCameraPtzCapability()

    await capability.probe('/camera/ptz-capability')
    expect(capability.supported.value).toBe(false)
  })

  it('忽略切换摄像头前的过期响应', async () => {
    let rejectOld!: (reason: Error) => void
    vi.mocked(readJson)
      .mockImplementationOnce(() => new Promise((_, reject) => { rejectOld = reject }))
      .mockResolvedValueOnce({ supportsPtz: true })
    const capability = useCameraPtzCapability()

    const oldProbe = capability.probe('/old/ptz-capability')
    await capability.probe('/new/ptz-capability')
    rejectOld(new Error('旧摄像头不可用'))
    expect(await oldProbe).toBe(false)
    expect(capability.supported.value).toBe(true)
  })
})
