import { ref } from 'vue'

// ConfirmTone 类型：限定Confirm Tone可用的数据形状或取值。
type ConfirmTone = 'default' | 'danger'

// ConfirmOptions 接口：约束Confirm Options所需的数据结构及字段类型。
interface ConfirmOptions {
  // title 字段：存放title对应的状态、配置或业务数据。
  title?: string
  // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
  actionLabel?: string
  // tone 字段：存放tone对应的状态、配置或业务数据。
  tone?: ConfirmTone
  // 前置条件不满足时禁用确认按钮，只允许取消；message 中说明原因。
  confirmDisabled?: boolean
}

// ConfirmState 接口：约束Confirm State所需的数据结构及字段类型。
export interface ConfirmState extends Required<ConfirmOptions> {
  // message 字段：存放操作失败信息或提示文本。
  message: string
}

// 整个应用共用同一个确认框：同一时间只允许一个确认框，重复调用直接视为取消。
export const confirmation = ref<ConfirmState | null>(null)
// resolver 变量：保存resolver的当前状态或计算值。
let resolver: ((confirmed: boolean) => void) | null = null

// confirmAction：处理与confirm Action相关的输入并更新或返回调用方所需状态。
export function confirmAction(message: string, options: ConfirmOptions = {}): Promise<boolean> {
  if (resolver) return Promise.resolve(false)
  confirmation.value = {
    message,
    // title 字段：存放title对应的状态、配置或业务数据。
    title: options.title ?? '确认操作',
    // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
    actionLabel: options.actionLabel ?? '确认',
    // tone 字段：存放tone对应的状态、配置或业务数据。
    tone: options.tone ?? 'default',
    // confirmDisabled 字段：存放confirm Disabled对应的状态、配置或业务数据。
    confirmDisabled: options.confirmDisabled ?? false,
  }
  return new Promise((resolve) => {
    resolver = resolve
  })
}

// resolveConfirmation：处理与resolve Confirmation相关的输入并更新或返回调用方所需状态。
export function resolveConfirmation(confirmed: boolean) {
  // resolve 常量：保存resolve的当前状态或计算值。
  const resolve = resolver
  resolver = null
  confirmation.value = null
  resolve?.(confirmed)
}

// 组件内绑定常用的文案与色调，调用处只给出具体提示。
export function useConfirm(defaults: ConfirmOptions = {}) {
  return (message: string, options: ConfirmOptions = {}) =>
    // confirmAction 方法：执行该对象的confirm Action操作并更新或返回所需状态。
    confirmAction(message, { ...defaults, ...options })
}
