import { createToastManager } from 'reka-ui'

// 模块级管理器：根组件、页面与非组件代码都通过它推送同一条提示队列。
export const toastManager = createToastManager()

const TOAST_DURATION_MS = 8_000

export function showToast(message: string, isError: boolean) {
  toastManager.add({
    title: isError ? '操作失败' : '操作完成',
    description: message,
    type: isError ? 'foreground' : 'background',
    duration: TOAST_DURATION_MS,
    data: { tone: isError ? 'error' : 'success' },
  })
}

export function dismissToasts() {
  toastManager.close()
}
