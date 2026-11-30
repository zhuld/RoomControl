import { ref } from 'vue'
import { toErrorMessage } from '../api'

export interface NotifyPayload {
  message: string
  isError: boolean
}

// 配置页各分区共用的提交状态：统一处理 busy、成功提示与错误消息。
export function useAsyncAction(notify: (payload: NotifyPayload) => void) {
  const busy = ref(false)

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
