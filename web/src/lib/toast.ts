import { reactive } from 'vue'

// 提示条目的最小字段集合；标题与颜色由 showToast 依据成败决定。
export interface ToastItem {
  id: number
  title: string
  description: string
  tone: 'success' | 'error'
}

const TOAST_DURATION_MS = 8_000
const TOAST_LIMIT = 3

// 模块级队列：根组件、页面与非组件代码都通过它推送同一条提示。
export const toastQueue = reactive<ToastItem[]>([])
const timers = new Map<number, ReturnType<typeof setTimeout>>()
let nextId = 1

function remove(id: number) {
  const index = toastQueue.findIndex((item) => item.id === id)
  if (index >= 0) toastQueue.splice(index, 1)
  const timer = timers.get(id)
  if (timer !== undefined) {
    clearTimeout(timer)
    timers.delete(id)
  }
}

export function dismissToast(id: number) {
  remove(id)
}

export function showToast(message: string, isError: boolean) {
  const id = nextId++
  toastQueue.push({
    id,
    title: isError ? '操作失败' : '操作完成',
    description: message,
    tone: isError ? 'error' : 'success',
  })
  while (toastQueue.length > TOAST_LIMIT) remove(toastQueue[0].id)
  timers.set(id, setTimeout(() => remove(id), TOAST_DURATION_MS))
}

export function dismissToasts() {
  for (const item of [...toastQueue]) remove(item.id)
}