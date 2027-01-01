import { reactive } from 'vue'

// 提示条目的最小字段集合；标题与颜色由 showToast 依据成败决定。
interface ToastItem {
  // 条目标识，用于关闭时定位与清理定时器。
  id: number
  // 标题文案（操作完成 / 操作失败）。
  title: string
  // 提示正文。
  description: string
  // 语义色调。
  tone: 'success' | 'error'
}

// 单条提示自动消失的时间（毫秒）。
const TOAST_DURATION_MS = 8_000
// 同时展示的最大提示条数，超出时删除最早的一条。
const TOAST_LIMIT = 3

// 模块级队列：根组件、页面与非组件代码都通过它推送同一条提示。
export const toastQueue = reactive<ToastItem[]>([])
// 每条提示对应的自动关闭定时器，按提示 id 索引。
const timers = new Map<number, ReturnType<typeof setTimeout>>()
// 下一条提示的递增 id。
let nextId = 1

// 从队列删除指定提示并清理其定时器。
function remove(id: number) {
  const index = toastQueue.findIndex((item) => item.id === id)
  if (index >= 0) toastQueue.splice(index, 1)
  const timer = timers.get(id)
  if (timer !== undefined) {
    clearTimeout(timer)
    timers.delete(id)
  }
}

// 手动关闭指定提示。
export function dismissToast(id: number) {
  remove(id)
}

// 推送一条成功/失败提示，自动在超时后关闭，并限制队列长度。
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

// 关闭全部提示并清理所有定时器（例如切换账号或页面重置时）。
export function dismissToasts() {
  for (const item of [...toastQueue]) remove(item.id)
}