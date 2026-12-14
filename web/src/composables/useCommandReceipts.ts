import { ref, watch } from 'vue'
import type { CommandReceipt } from '../types'

const RECEIPT_STORAGE_KEY = 'roomcontrol.receipts'
const MAX_RECEIPTS = 50

function isValidReceipt(receipt: CommandReceipt | null | undefined): receipt is CommandReceipt {
  if (!receipt) return false
  return receipt.status === 'sent' || receipt.status === 'failed'
}

// 发送回执只保留当前浏览器会话，刷新后仍可核对最近的指令结果。
export function useCommandReceipts() {
  const receipts = ref<CommandReceipt[]>([])

  watch(receipts, (value) => {
    try {
      sessionStorage.setItem(RECEIPT_STORAGE_KEY, JSON.stringify(value))
    } catch {
      // 忽略存储失败，回执仍保留在内存中。
    }
  })

  function loadStoredReceipts() {
    try {
      const parsed = JSON.parse(sessionStorage.getItem(RECEIPT_STORAGE_KEY) ?? '[]') as CommandReceipt[]
      receipts.value = parsed.filter(isValidReceipt).slice(0, MAX_RECEIPTS)
    } catch {
      receipts.value = []
    }
  }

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

  function addReceipt(receipt: CommandReceipt) {
    receipts.value = [receipt, ...receipts.value].slice(0, MAX_RECEIPTS)
  }

  function updateReceipt(id: string, patch: Partial<CommandReceipt>) {
    receipts.value = receipts.value.map((receipt) =>
      receipt.id === id ? { ...receipt, ...patch } : receipt,
    )
  }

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
