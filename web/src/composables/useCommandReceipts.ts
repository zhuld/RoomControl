import { ref, watch } from 'vue'
import type { CommandReceipt } from '../types'

// sessionStorage 中保存回执列表的键名。
const RECEIPT_STORAGE_KEY = 'roomcontrol.receipts'
// 最多保留的回执条数，超出时丢弃最早的记录。
const MAX_RECEIPTS = 50

// 只接受已结束（已发送或失败）的回执；发送中的状态不参与持久化校验。
function isValidReceipt(receipt: CommandReceipt | null | undefined): receipt is CommandReceipt {
  if (!receipt) return false
  return receipt.status === 'sent' || receipt.status === 'failed'
}

// 发送回执只保留当前浏览器会话，刷新后仍可核对最近的指令结果。
export function useCommandReceipts() {
  // 当前会话的命令回执列表，新记录在前。
  const receipts = ref<CommandReceipt[]>([])

  // 任意变更后同步写入 sessionStorage；存储不可用时静默降级为仅内存保存。
  watch(receipts, (value) => {
    try {
      sessionStorage.setItem(RECEIPT_STORAGE_KEY, JSON.stringify(value))
    } catch {
      // 忽略存储失败，回执仍保留在内存中。
    }
  })

  // 从 sessionStorage 恢复回执，并过滤非法数据与超出上限的旧记录。
  function loadStoredReceipts() {
    try {
      const parsed = JSON.parse(sessionStorage.getItem(RECEIPT_STORAGE_KEY) ?? '[]') as CommandReceipt[]
      receipts.value = parsed.filter(isValidReceipt).slice(0, MAX_RECEIPTS)
    } catch {
      // 解析失败时视为没有历史回执。
      receipts.value = []
    }
  }

  // 清除指定教室的回执；不传 roomId 时清空全部并删除存储键。
  function clearReceipts(roomId?: string) {
    if (roomId) {
      receipts.value = receipts.value.filter((receipt) => receipt.roomId !== roomId)
      try {
        sessionStorage.setItem(RECEIPT_STORAGE_KEY, JSON.stringify(receipts.value))
      } catch {
        // 忽略存储失败，回执仍保留在内存中。
      }
    } else {
      receipts.value = []
      try {
        sessionStorage.removeItem(RECEIPT_STORAGE_KEY)
      } catch {
        // 忽略存储失败。
      }
    }
  }

  // 新增一条回执并置顶，超过上限时截断旧记录。
  function addReceipt(receipt: CommandReceipt) {
    receipts.value = [receipt, ...receipts.value].slice(0, MAX_RECEIPTS)
  }

  // 按 id 合并更新回执字段（如发送中 → 已发送/失败）。
  function updateReceipt(id: string, patch: Partial<CommandReceipt>) {
    receipts.value = receipts.value.map((receipt) =>
      receipt.id === id ? { ...receipt, ...patch } : receipt,
    )
  }

  // 生成回执 id：优先使用 crypto.randomUUID，不可用时降级为时间戳+随机数。
  function createReceiptId() {
    return typeof crypto !== 'undefined' && 'randomUUID' in crypto
      ? crypto.randomUUID()
      : `${Date.now()}-${Math.random().toString(16).slice(2)}`
  }

  return {
    receipts,
    loadStoredReceipts,
    clearReceipts,
    addReceipt,
    updateReceipt,
    createReceiptId,
  }
}
