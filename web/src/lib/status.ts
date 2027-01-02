import type { SystemStatus } from '../types'

// 某个服务模块是否允许从状态页启动及不可用原因。
export interface ModuleControlState {
  canStart: boolean
  hint: string
}

// 进程内模块或外部托管实例不可由设置页启动，只能展示原因。
function lockedControl(hint: string): ModuleControlState {
  return { canStart: false, hint }
}

// 独立进程模块仅允许在已停止时从状态页启动。
function availableControl(running: boolean): ModuleControlState {
  return { canStart: !running, hint: '' }
}

// 按模块运行方式判定状态页是否可启动模块。
export function moduleControls(
  moduleId: string,
  running: boolean,
  status: Pick<SystemStatus, 'media' | 'controllerGateway' | 'realtime' | 'scheduler' | 'mediaMtx'>,
): ModuleControlState {
  switch (moduleId) {
    case 'api':
      return lockedControl('API 服务由托盘管理器或 Windows 服务管理。')
    case 'media':
      return status.media.mode === 'Remote'
        ? availableControl(running)
        : lockedControl('媒体服务为进程内模式，随 API 服务运行。')
    case 'controller-gateway':
      return status.controllerGateway.mode === 'Remote'
        ? availableControl(running)
        : lockedControl('CIP 网关为进程内模式，随 API 服务运行。')
    case 'realtime':
      if (!status.realtime) return lockedControl('未获取实时状态宿主状态。')
      return lockedControl(status.realtime.mode === 'Remote'
        ? '暂不支持在页面控制实时状态宿主。'
        : '实时状态宿主为进程内模式，随 API 服务运行。')
    case 'scheduler':
      if (!status.scheduler) return lockedControl('未获取定时任务宿主状态。')
      return lockedControl(status.scheduler.mode === 'Remote'
        ? '暂不支持在页面控制定时任务宿主。'
        : '定时任务宿主为进程内模式，随 API 服务运行。')
    case 'mediamtx':
      return status.mediaMtx.managed
        ? availableControl(running)
        : lockedControl('MediaMTX 当前为外部实例，未由本服务托管。')
    default:
      return lockedControl('')
  }
}
