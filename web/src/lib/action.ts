import { ref } from 'vue'
import { toErrorMessage } from '../api'

// 异步操作结束后交给界面通知的提示内容。
interface NotifyPayload {
  // 成功提示或失败原因。
  message: string
  // 是否为错误提示。
  isError: boolean
}

// 配置页各分区共用的提交状态：统一处理 busy、成功提示与错误消息。
export function useAsyncAction(notify: (payload: NotifyPayload) => void) {
  // 是否有提交操作正在进行，用于禁用重复提交。
  const busy = ref(false)

  // 执行异步操作并统一发出成功/失败通知；执行期间 busy 为 true。
  async function run(action: () => Promise<void>, successMessage: string) {
    busy.value = true
    try {
      await action()
      notify({ message: successMessage, isError: false })
    } catch (error) {
      notify({ message: toErrorMessage(error), isError: true })
    } finally {
      busy.value = false
    }
  }

  return { busy, run }
}
