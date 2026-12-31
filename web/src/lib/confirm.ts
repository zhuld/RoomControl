import { ref } from 'vue'

// 确认按钮的视觉色调：危险操作使用 danger。
type ConfirmTone = 'default' | 'danger'

// 打开确认弹窗时可覆盖的文案与行为选项。
interface ConfirmOptions {
  // 弹窗标题，默认「确认操作」。
  title?: string
  // 确认按钮文案，默认「确认」。
  actionLabel?: string
  // 确认按钮色调，默认 default。
  tone?: ConfirmTone
  // 前置条件不满足时禁用确认按钮，只允许取消；message 中说明原因。
  confirmDisabled?: boolean
}

// 当前确认框的完整状态，供确认弹窗组件渲染。
export interface ConfirmState extends Required<ConfirmOptions> {
  // 弹窗正文说明。
  message: string
}

// 整个应用共用同一个确认框：同一时间只允许一个确认框，重复调用直接视为取消。
export const confirmation = ref<ConfirmState | null>(null)
// 等待用户选择的 Promise resolve 回调；弹窗关闭时调用并清空。
let resolver: ((confirmed: boolean) => void) | null = null

// 打开全局确认框，返回用户是否确认；已有确认框未关闭时直接返回 false。
export function confirmAction(message: string, options: ConfirmOptions = {}): Promise<boolean> {
  if (resolver) return Promise.resolve(false)
  confirmation.value = {
    message,
    title: options.title ?? '确认操作',
    actionLabel: options.actionLabel ?? '确认',
    tone: options.tone ?? 'default',
    confirmDisabled: options.confirmDisabled ?? false,
  }
  return new Promise((resolve) => {
    resolver = resolve
  })
}

// 关闭确认框并通知等待中的调用方用户的选择。
export function resolveConfirmation(confirmed: boolean) {
  const resolve = resolver
  resolver = null
  confirmation.value = null
  resolve?.(confirmed)
}

// 组件内绑定常用的文案与色调，调用处只给出具体提示。
export function useConfirm(defaults: ConfirmOptions = {}) {
  return (message: string, options: ConfirmOptions = {}) =>
    // 调用处选项覆盖默认值。
    confirmAction(message, { ...defaults, ...options })
}
