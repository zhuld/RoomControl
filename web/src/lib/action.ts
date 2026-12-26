import { ref } from 'vue'
import { toErrorMessage } from '../api'

// NotifyPayload 接口：约束Notify Payload所需的数据结构及字段类型。
interface NotifyPayload {
  // message 字段：存放操作失败信息或提示文本。
  message: string
  // isError 字段：表示对应条件是否成立或功能是否启用。
  isError: boolean
}

// 配置页各分区共用的提交状态：统一处理 busy、成功提示与错误消息。
export function useAsyncAction(notify: (payload: NotifyPayload) => void) {
  // busy 常量：表示对应条件是否成立或功能是否启用。
  const busy = ref(false)

  // run：处理与run相关的输入并更新或返回调用方所需状态。
  async function run(action: () => Promise<void>, successMessage: string) {
    busy.value = true
    try {
      await action()
      // notify 方法：执行该对象的notify操作并更新或返回所需状态。
      notify({ message: successMessage, isError: false })
    } catch (error) {
      // notify 方法：执行该对象的notify操作并更新或返回所需状态。
      notify({ message: toErrorMessage(error), isError: true })
    } finally {
      busy.value = false
    }
  }

  return { busy, run }
}
