<script setup lang="ts">
import { nextTick, ref, useId, watch } from 'vue'
import { confirmation, resolveConfirmation } from '../../lib/confirm'
import UiIcon from './UiIcon.vue'

// 所有需要二次确认的操作共用同一对话框，避免各页面出现不同的确认行为。
// titleId/descriptionId 关联 ARIA 标题与说明；dialogEl 用于 Tab 焦点循环；
// cancelButton 作为默认焦点；lastFocused 记录打开前的焦点元素，关闭后归还。
const titleId = useId()
const descriptionId = useId()
const dialogEl = ref<HTMLElement | null>(null)
const cancelButton = ref<HTMLButtonElement | null>(null)
let lastFocused: HTMLElement | null = null
// 同一次打开只发出一次 cancel：Esc、点击遮罩与取消按钮可能同时触发。
let cancelled = false

// 全局确认状态变化时管理焦点：打开前记录当前焦点并默认聚焦「取消」，关闭后恢复原焦点。
watch(
  confirmation,
  async (state) => {
    if (!state) {
      lastFocused?.focus()
      lastFocused = null
      return
    }
    cancelled = false
    lastFocused = document.activeElement instanceof HTMLElement ? document.activeElement : null
    await nextTick()
    // 默认聚焦"取消"，误触回车不会直接执行危险操作。
    cancelButton.value?.focus()
  },
  { immediate: true },
)

// 取消只解析一次，防止 Esc、遮罩点击和取消按钮重复回调 Promise。
function handleCancel() {
  if (cancelled) return
  cancelled = true
  resolveConfirmation(false)
}

// 业务禁止确认（如仍有教室引用）时忽略点击；与服务端校验一致。
function handleConfirm() {
  if (confirmation.value?.confirmDisabled) return
  resolveConfirmation(true)
}

// 收集对话框内可聚焦且可见的元素，供 Tab/Shift+Tab 首尾循环。
function focusableElements() {
  const root = dialogEl.value
  if (!root) return []
  const selector = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'
  return [...root.querySelectorAll<HTMLElement>(selector)].filter(
    (el) => el.offsetWidth > 0 || el.offsetHeight > 0 || el === document.activeElement,
  )
}

// 对话框渲染在 body 末尾，Tab 需要在对话框内部循环，不能跑回底层页面。
function handleKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    handleCancel()
    return
  }
  if (event.key !== 'Tab') return
  const items = focusableElements()
  if (!items.length) return
  const first = items[0]
  const last = items[items.length - 1]
  const active = document.activeElement
  const inside = active instanceof Node && dialogEl.value?.contains(active)
  if (event.shiftKey) {
    if (!inside || active === first) {
      event.preventDefault()
      last.focus()
    }
    return
  }
  if (!inside || active === last) {
    event.preventDefault()
    first.focus()
  }
}
</script>

<template>
  <Teleport to="body">
    <Transition name="modal">
      <div v-if="confirmation" class="dialog-overlay" @click.self="handleCancel">
        <section ref="dialogEl" class="dialog" role="alertdialog" aria-modal="true" :aria-labelledby="titleId"
          :aria-describedby="descriptionId" :class="{ 'is-danger': confirmation.tone === 'danger' }" @keydown="handleKeydown">
          <div class="dialog-head">
            <span class="dialog-icon"><UiIcon name="alert" :size="34" /></span>
            <div class="dialog-head-copy">
              <h2 :id="titleId">{{ confirmation.title }}</h2>
              <span :id="descriptionId" :class="{ 'sr-only': !confirmation.message }">
                {{ confirmation.message || '请确认是否继续操作。' }}
              </span>
            </div>
          </div>
          <div class="dialog-actions">
            <button ref="cancelButton" type="button" class="btn btn-quiet" @click="handleCancel">取消</button>
            <button type="button" class="btn" :class="confirmation.tone === 'danger' ? 'btn-danger-quiet' : 'btn-primary'"
              :disabled="confirmation.confirmDisabled" @click="handleConfirm">
              {{ confirmation.actionLabel }}
            </button>
          </div>
        </section>
      </div>
    </Transition>
  </Teleport>
</template>