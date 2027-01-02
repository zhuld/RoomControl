import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError, readCurrentUser } from '../src/api'

// afterEach 方法：执行该对象的after Each操作并更新或返回所需状态。
afterEach(() => vi.unstubAllGlobals())

describe('读取登录状态', () => {
  it('返回有效会话', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(Response.json({ username: 'operator', role: 'operator' })))
    await expect(readCurrentUser()).resolves.toEqual({ username: 'operator', role: 'operator' })
  })

  it('仅在未登录时返回空会话', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status: 401 })))
    await expect(readCurrentUser()).resolves.toBeNull()
  })

  it('将限流错误交给调用方，而不是当成退出登录', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status: 429 })))
    await expect(readCurrentUser()).rejects.toMatchObject({ status: 429, name: 'ApiError' } satisfies Partial<ApiError>)
  })
})
