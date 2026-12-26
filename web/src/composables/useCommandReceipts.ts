import { ref, watch } from 'vue'
import type { CommandReceipt } from '../types'

// RECEIPT_STORAGE_KEY 常量：保存RECEIPT STORAGE KEY的当前状态或计算值。
const RECEIPT_STORAGE_KEY = 'roomcontrol.receipts'
// MAX_RECEIPTS 常量：保存待展示或处理的对象集合。
const MAX_RECEIPTS = 50

// isValidReceipt：判断输入是否满足相应条件并返回布尔结果。
function isValidReceipt(receipt: CommandReceipt | null | undefined): receipt is CommandReceipt {
  if (!receipt) return false
  return receipt.status === 'sent' || receipt.status === 'failed'
}

// 发送回执只保留当前浏览器会话，刷新后仍可核对最近的指令结果。
export function useCommandReceipts() {
  // receipts 常量：保存待展示或处理的对象集合。
  const receipts = ref<CommandReceipt[]>([])

  watch(receipts, (value) => {
    try {
      sessionStorage.setItem(RECEIPT_STORAGE_KEY, JSON.stringify(value))
    } catch {
      // 忽略存储失败，回执仍保留在内存中。
    }
  })

  // loadStoredReceipts：读取所需数据并返回调用方需要的结果。
  function loadStoredReceipts() {
    try {
      // parsed 常量：保存parsed的当前状态或计算值。
      const parsed = JSON.parse(sessionStorage.getItem(RECEIPT_STORAGE_KEY) ?? '[]') as CommandReceipt[]
      receipts.value = parsed.filter(isValidReceipt).slice(0, MAX_RECEIPTS)
    } catch {
      receipts.value = []
    }
  }

  // clearReceipts：清空相应状态、选择或提示。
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

  // addReceipt：创建或添加相应数据并返回结果。
  function addReceipt(receipt: CommandReceipt) {
    receipts.value = [receipt, ...receipts.value].slice(0, MAX_RECEIPTS)
  }

  // updateReceipt：处理与update Receipt相关的输入并更新或返回调用方所需状态。
  function updateReceipt(id: string, patch: Partial<CommandReceipt>) {
    receipts.value = receipts.value.map((receipt) =>
      receipt.id === id ? { ...receipt, ...patch } : receipt,
    )
  }

  // createReceiptId：创建或添加相应数据并返回结果。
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
