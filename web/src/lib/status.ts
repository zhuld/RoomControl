import type { SystemStatus } from '../types'

// 模块可执行的启停操作类型：启动、停止或重启。
export type ModuleAction = 'start' | 'stop' | 'restart'

// 某个服务模块在当前运行模式下允许执行的控制操作及不可用原因。
export interface ModuleControlState {
  controllable: boolean
  canStart: boolean
  canStop: boolean
  canRestart: boolean
  // 当前不可操作或限制说明，用于按钮提示。
  hint: string
}

// 渲染“启动/停止”切换按钮所需的展示数据。
export interface ModuleToggleButton {
  action: ModuleAction
  label: string
  icon: 'play' | 'stop'
  enabled: boolean
  title: string
}

// 启动与停止合并为一个按钮：运行中显示停止，未运行显示启动。
export function moduleToggleButton(
  moduleId: string,
  label: string,
  control: ModuleControlState,
): ModuleToggleButton {
  if (control.canStop) {
    return { action: 'stop', label: '停止', icon: 'stop', enabled: true, title: `停止${label}` }
  }
  if (control.canStart) {
    return { action: 'start', label: '启动', icon: 'play', enabled: true, title: `启动${label}` }
  }
  return {
    action: 'stop',
    label: '停止',
    icon: 'stop',
    enabled: false,
    title: control.hint || (moduleId === 'api' ? 'API 服务停止后请从托盘管理器或 Windows 服务启动' : `${label}当前不可控制`),
  }
}

// 进程内模块或外部托管实例不可由设置页启停，只能展示原因。
function lockedControl(hint: string): ModuleControlState {
  return { controllable: false, canStart: false, canStop: false, canRestart: false, hint }
}

// 独立进程模块可按运行状态启动或停止，并始终允许重启。
function availableControl(running: boolean): ModuleControlState {
  return {
    controllable: true,
    canStart: !running,
    canStop: running,
    canRestart: true,
    hint: '',
  }
}

// 按模块运行方式判定状态页可用的启停与重启操作。
export function moduleControls(
  moduleId: string,
  running: boolean,
  status: Pick<SystemStatus, 'media' | 'controllerGateway' | 'realtime' | 'scheduler' | 'mediaMtx'>,
): ModuleControlState {
  switch (moduleId) {
    case 'api':
      return {
        controllable: true,
        canStart: false,
        canStop: running,
        canRestart: true,
        hint: 'API 服务停止后无法从网页启动，请使用托盘管理器或 Windows 服务。',
      }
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

// 返回操作前的二次确认文案；启动或对已停止模块执行重启时无需确认。
export function moduleActionConfirmation(
  moduleId: string,
  label: string,
  action: ModuleAction,
  running: boolean,
): string | null {
  if (action === 'start' || (action === 'restart' && !running)) return null
  const verb = action === 'stop' ? '停止' : '重启'
  switch (moduleId) {
    case 'api':
      return action === 'stop'
        ? '停止 API 服务后本页面将无法访问，需要从托盘管理器或 Windows 服务重新启动。确定停止吗？'
        : '重启 API 服务期间本页面会短暂断开，完成后会自动恢复。确定重启吗？'
    case 'media':
      return `${verb}媒体服务会中断正在进行的录像，并使录像、预览与回收站功能暂时不可用。确定${verb}吗？`
    case 'controller-gateway':
      return `${verb}CIP 网关会断开全部中控设备连接，并在${verb}期间无法下发控制指令。确定${verb}吗？`
    case 'mediamtx':
      return `${verb}MediaMTX 会中断正在进行的录像和摄像头预览。确定${verb}吗？`
    default:
      return `确定${verb}${label}吗？`
  }
}
