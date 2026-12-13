import { ref } from 'vue'

type ConfirmTone = 'default' | 'danger'

interface ConfirmOptions {
  title?: string
  actionLabel?: string
  tone?: ConfirmTone
  // 前置条件不满足时禁用确认按钮，只允许取消；message 中说明原因。
  confirmDisabled?: boolean
}

export interface ConfirmState extends Required<ConfirmOptions> {
  message: string
}

// 整个应用共用同一个确认框：同一时间只允许一个确认框，重复调用直接视为取消。
export const confirmation = ref<ConfirmState | null>(null)
let resolver: ((confirmed: boolean) => void) | null = null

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

export function resolveConfirmation(confirmed: boolean) {
  const resolve = resolver
  resolver = null
  confirmation.value = null
  resolve?.(confirmed)
}

// 组件内绑定常用的文案与色调，调用处只给出具体提示。
export function useConfirm(defaults: ConfirmOptions = {}) {
  return (message: string, options: ConfirmOptions = {}) =>
    confirmAction(message, { ...defaults, ...options })
}
