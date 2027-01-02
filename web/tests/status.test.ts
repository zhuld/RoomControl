import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { describe, expect, it, vi } from 'vitest'
import type { SystemStatus } from '../src/types'
import { moduleControls } from '../src/lib/status'
import StatusSection from '../src/components/settings/StatusSection.vue'

const initialStatus = vi.hoisted(() => ({ value: null as unknown, pending: false }))
vi.mock('vue', async (importOriginal) => {
  const vue = await importOriginal<typeof import('vue')>()
  return {
    ...vue,
    ref(value: unknown) {
      if (value === null && initialStatus.pending) {
        initialStatus.pending = false
        return vue.ref(initialStatus.value)
      }
      return vue.ref(value)
    },
  }
})

function createStatus(
  options: { mediaMode?: 'Remote' | 'InProcess'; gatewayMode?: 'Remote' | 'InProcess'; realtimeMode?: 'Remote' | 'InProcess'; schedulerMode?: 'Remote' | 'InProcess'; mediaMtxManaged?: boolean } = {},
): Pick<SystemStatus, 'media' | 'controllerGateway' | 'realtime' | 'scheduler' | 'mediaMtx'> {
  return {
    media: {
      mode: options.mediaMode ?? 'Remote',
      status: 'ok',
      version: '1.0.0',
      uptimeSeconds: 10,
      detail: null,
    },
    controllerGateway: {
      mode: options.gatewayMode ?? 'Remote',
      status: 'ok',
      version: '1.0.0',
      uptimeSeconds: 10,
      detail: null,
    },
    realtime: {
      mode: options.realtimeMode ?? 'Remote',
      status: 'ok',
      version: '1.0.0',
      uptimeSeconds: 10,
      detail: null,
    },
    scheduler: {
      mode: options.schedulerMode ?? 'Remote',
      status: 'ok',
      version: '1.0.0',
      uptimeSeconds: 10,
      detail: null,
    },
    mediaMtx: {
      status: 'available',
      version: 'v1.23.0',
      managed: options.mediaMtxManaged ?? true,
    },
  }
}

describe('moduleControls', () => {
  it('allows starting stopped remote modules only', () => {
    const status = createStatus()
    expect(moduleControls('media', true, status).canStart).toBe(false)
    expect(moduleControls('controller-gateway', false, status).canStart).toBe(true)
    expect(moduleControls('mediamtx', true, status).canStart).toBe(false)
  })

  it('disables controls for in-process modules and external MediaMTX', () => {
    const status = createStatus({ mediaMode: 'InProcess', gatewayMode: 'InProcess', mediaMtxManaged: false })
    for (const moduleId of ['media', 'controller-gateway', 'mediamtx']) {
      expect(moduleControls(moduleId, true, status)).toMatchObject({
        canStart: false,
      })
    }
  })

  it('does not offer API start from the status page', () => {
    expect(moduleControls('api', true, createStatus())).toMatchObject({
      canStart: false,
    })
  })

  describe('服务状态卡片', () => {
    it('保留不可用模块的启动按钮，不显示停止或重启按钮', async () => {
      const services = createStatus()
      services.media.status = 'unavailable'
      initialStatus.value = {
        ...services,
        api: { version: '1.0', uptimeSeconds: 10, logDirectory: '' },
        database: { status: 'ok', sizeBytes: 1, freeDiskBytes: 2 },
        mediaDatabase: { status: 'ok', sizeBytes: 1, freeDiskBytes: 2 },
        controllers: { online: 0, total: 0 },
      } satisfies SystemStatus
      initialStatus.pending = true
      vi.stubGlobal('__APP_VERSION__', '1.0.0')
      try {
        const html = await renderToString(createSSRApp({ render: () => h(StatusSection) }))
        const buttons = html.match(/<button\b[\s\S]*?<\/button>/g) ?? []
        expect(buttons.some((button) => button.includes('启动媒体服务'))).toBe(true)
        expect(buttons.some((button) => button.includes('启动CIP 网关'))).toBe(false)
        expect(buttons.some((button) => /停止|重启/.test(button))).toBe(false)
        expect(html).toContain('CIP 网关')
        expect(html).toContain('刷新')
      } finally {
        vi.unstubAllGlobals()
        initialStatus.pending = false
      }
    })
  })

  it('displays the new hosts as read-only in either mode', () => {
    for (const id of ['realtime', 'scheduler'] as const) {
      const remote = moduleControls(id, true, createStatus())
      expect(remote).toMatchObject({ canStart: false })
      expect(remote.hint).toContain('暂不支持')
      const local = moduleControls(id, true, createStatus({ realtimeMode: 'InProcess', schedulerMode: 'InProcess' }))
      expect(local).toMatchObject({ canStart: false })
      expect(local.hint).toContain('进程内')
      const oldApi = createStatus()
      delete oldApi[id]
      expect(moduleControls(id, false, oldApi).hint).toContain('未获取')
    }
  })
})
