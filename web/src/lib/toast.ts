import { reactive } from 'vue'

// 提示条目的最小字段集合；标题与颜色由 showToast 依据成败决定。
interface ToastItem {
  // id 字段：存放关联对象的唯一标识。
  id: number
  // title 字段：存放title对应的状态、配置或业务数据。
  title: string
  // description 字段：存放description对应的状态、配置或业务数据。
  description: string
  // tone 字段：存放tone对应的状态、配置或业务数据。
  tone: 'success' | 'error'
}

// TOAST_DURATION_MS 常量：保存TOAST DURATION MS的当前状态或计算值。
const TOAST_DURATION_MS = 8_000
// TOAST_LIMIT 常量：保存TOAST LIMIT的当前状态或计算值。
const TOAST_LIMIT = 3

// 模块级队列：根组件、页面与非组件代码都通过它推送同一条提示。
export const toastQueue = reactive<ToastItem[]>([])
// timers 常量：保存timers的当前状态或计算值。
const timers = new Map<number, ReturnType<typeof setTimeout>>()
// nextId 变量：保存关联对象的唯一标识。
let nextId = 1

// remove：处理与remove相关的输入并更新或返回调用方所需状态。
function remove(id: number) {
  // index 常量：保存index的当前状态或计算值。
  const index = toastQueue.findIndex((item) => item.id === id)
  if (index >= 0) toastQueue.splice(index, 1)
  // timer 常量：保存定时器句柄，用于启动或清理。
  const timer = timers.get(id)
  if (timer !== undefined) {
    // clearTimeout 方法：执行该对象的clear Timeout操作并更新或返回所需状态。
    clearTimeout(timer)
    timers.delete(id)
  }
}

// dismissToast：清空相应状态、选择或提示。
export function dismissToast(id: number) {
  // remove 方法：执行该对象的remove操作并更新或返回所需状态。
  remove(id)
}

// showToast：处理与show Toast相关的输入并更新或返回调用方所需状态。
export function showToast(message: string, isError: boolean) {
  // id 常量：保存关联对象的唯一标识。
  const id = nextId++
  toastQueue.push({
    id,
    // title 字段：存放title对应的状态、配置或业务数据。
    title: isError ? '操作失败' : '操作完成',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: message,
    // tone 字段：存放tone对应的状态、配置或业务数据。
    tone: isError ? 'error' : 'success',
  })
  while (toastQueue.length > TOAST_LIMIT) remove(toastQueue[0].id)
  timers.set(id, setTimeout(() => remove(id), TOAST_DURATION_MS))
}

// dismissToasts：清空相应状态、选择或提示。
export function dismissToasts() {
  for (const item of [...toastQueue]) remove(item.id)
}