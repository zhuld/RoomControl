<script setup lang="ts">
import { nextTick, ref, useId, watch } from 'vue'
import { confirmation, resolveConfirmation } from '../../lib/confirm'
import UiIcon from './UiIcon.vue'

// 所有需要二次确认的操作共用同一对话框，避免各页面出现不同的确认行为。
const titleId = useId()
// descriptionId 常量：保存关联对象的唯一标识。
const descriptionId = useId()
// dialogEl 常量：保存dialog El的响应式界面状态。
const dialogEl = ref<HTMLElement | null>(null)
// cancelButton 常量：表示对应条件是否成立或功能是否启用。
const cancelButton = ref<HTMLButtonElement | null>(null)
// lastFocused 变量：保存last Focused的当前状态或计算值。
let lastFocused: HTMLElement | null = null
// 同一次打开只发出一次 cancel：Esc、点击遮罩与取消按钮可能同时触发。
let cancelled = false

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

// handleCancel：响应对应事件并同步应用状态。
function handleCancel() {
  if (cancelled) return
  cancelled = true
  // resolveConfirmation 方法：执行该对象的resolve Confirmation操作并更新或返回所需状态。
  resolveConfirmation(false)
}

// handleConfirm：响应对应事件并同步应用状态。
function handleConfirm() {
  if (confirmation.value?.confirmDisabled) return
  // resolveConfirmation 方法：执行该对象的resolve Confirmation操作并更新或返回所需状态。
  resolveConfirmation(true)
}

// focusableElements：处理与focusable Elements相关的输入并更新或返回调用方所需状态。
function focusableElements() {
  // root 常量：保存root的当前状态或计算值。
  const root = dialogEl.value
  if (!root) return []
  // selector 常量：保存selector的当前状态或计算值。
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
    // handleCancel 方法：执行该对象的handle Cancel操作并更新或返回所需状态。
    handleCancel()
    return
  }
  if (event.key !== 'Tab') return
  // items 常量：保存待展示或处理的对象集合。
  const items = focusableElements()
  if (!items.length) return
  // first 常量：保存first的当前状态或计算值。
  const first = items[0]
  // last 常量：保存last的当前状态或计算值。
  const last = items[items.length - 1]
  // active 常量：保存当前选中项或应用状态。
  const active = document.activeElement
  // inside 常量：保存inside的当前状态或计算值。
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