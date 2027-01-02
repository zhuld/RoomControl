import { describe, expect, it } from 'vitest'
import type { SystemStatus } from '../src/types'
import { moduleActionConfirmation, moduleControls, moduleToggleButton } from '../src/lib/status'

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
  it('allows stop/restart for running remote modules and start when stopped', () => {
    const status = createStatus()
    expect(moduleControls('media', true, status)).toMatchObject({
      controllable: true,
      canStart: false,
      canStop: true,
      canRestart: true,
    })
    expect(moduleControls('controller-gateway', false, status)).toMatchObject({
      controllable: true,
      canStart: true,
      canStop: false,
      canRestart: true,
    })
    expect(moduleControls('mediamtx', true, status)).toMatchObject({ controllable: true, canStop: true })
  })

  it('disables controls for in-process modules and external MediaMTX', () => {
    const status = createStatus({ mediaMode: 'InProcess', gatewayMode: 'InProcess', mediaMtxManaged: false })
    for (const moduleId of ['media', 'controller-gateway', 'mediamtx']) {
      expect(moduleControls(moduleId, true, status)).toMatchObject({
        controllable: false,
        canStart: false,
        canStop: false,
        canRestart: false,
      })
    }
  })

  it('only offers restart and stop for the API module', () => {
    expect(moduleControls('api', true, createStatus())).toMatchObject({
      controllable: true,
      canStart: false,
      canStop: true,
      canRestart: true,
    })
  })

  it('displays the new hosts as read-only in either mode', () => {
    for (const id of ['realtime', 'scheduler'] as const) {
      const remote = moduleControls(id, true, createStatus())
      expect(remote).toMatchObject({ controllable: false, canStart: false, canStop: false, canRestart: false })
      expect(remote.hint).toContain('暂不支持')
      const local = moduleControls(id, true, createStatus({ realtimeMode: 'InProcess', schedulerMode: 'InProcess' }))
      expect(local).toMatchObject({ controllable: false, canStart: false, canStop: false, canRestart: false })
      expect(local.hint).toContain('进程内')
      const oldApi = createStatus()
      delete oldApi[id]
      expect(moduleControls(id, false, oldApi).hint).toContain('未获取')
    }
  })
})

describe('moduleToggleButton', () => {
  it('merges start and stop into one state-dependent button', () => {
    const status = createStatus()
    const running = moduleControls('media', true, status)
    const stopped = moduleControls('media', false, status)
    expect(moduleToggleButton('media', '媒体服务', running)).toEqual({
      action: 'stop',
      label: '停止',
      icon: 'stop',
      enabled: true,
      title: '停止媒体服务',
    })
    expect(moduleToggleButton('media', '媒体服务', stopped)).toEqual({
      action: 'start',
      label: '启动',
      icon: 'play',
      enabled: true,
      title: '启动媒体服务',
    })
  })

  it('disables the toggle when the module cannot be controlled', () => {
    const status = createStatus({ mediaMode: 'InProcess' })
    const control = moduleControls('media', true, status)
    expect(moduleToggleButton('media', '媒体服务', control)).toMatchObject({
      enabled: false,
      title: '媒体服务为进程内模式，随 API 服务运行。',
    })
  })
})

describe('moduleActionConfirmation', () => {
  it('skips confirmation for start and for restarting a stopped module', () => {
    expect(moduleActionConfirmation('media', '媒体服务', 'start', false)).toBeNull()
    expect(moduleActionConfirmation('media', '媒体服务', 'restart', false)).toBeNull()
  })

  it('warns about interruptions when stopping or restarting running modules', () => {
    expect(moduleActionConfirmation('media', '媒体服务', 'stop', true)).toContain('录像')
    expect(moduleActionConfirmation('api', 'API 服务', 'restart', true)).toContain('重启 API 服务')
    expect(moduleActionConfirmation('mediamtx', 'MediaMTX', 'restart', true)).toContain('MediaMTX')
  })
})
