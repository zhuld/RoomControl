<script setup lang="ts">
import { nextTick, ref, useId, watch } from 'vue'
import UiIcon from './UiIcon.vue'

// 所有需要二次确认的操作共用同一对话框，避免各页面出现不同的确认行为。
const props = withDefaults(
  defineProps<{
    open: boolean
    title: string
    message?: string
    confirmLabel?: string
    cancelLabel?: string
    tone?: 'default' | 'danger'
    icon?: string
    confirmDisabled?: boolean
  }>(),
  {
    message: '',
    confirmLabel: '确认',
    cancelLabel: '取消',
    tone: 'default',
    icon: 'alert',
    confirmDisabled: false,
  },
)

const emit = defineEmits<{
  confirm: []
  cancel: []
}>()

const titleId = useId()
const descriptionId = useId()
const dialogEl = ref<HTMLElement | null>(null)
const cancelButton = ref<HTMLButtonElement | null>(null)
let lastFocused: HTMLElement | null = null
// 同一次打开只发出一次 cancel：Esc、点击遮罩与取消按钮可能同时触发。
let cancelled = false

watch(
  () => props.open,
  async (open) => {
    if (!open) {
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

function handleCancel() {
  if (cancelled) return
  cancelled = true
  emit('cancel')
}

function handleConfirm() {
  if (props.confirmDisabled) return
  emit('confirm')
}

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
      <div v-if="open" class="dialog-overlay" @click.self="handleCancel">
        <section ref="dialogEl" class="dialog" role="alertdialog" aria-modal="true" :aria-labelledby="titleId"
          :aria-describedby="descriptionId" :class="{ 'is-danger': tone === 'danger' }" @keydown="handleKeydown">
          <div class="dialog-head">
            <span class="dialog-icon"><UiIcon :name="icon" :size="34" /></span>
            <div class="dialog-head-copy">
              <h2 :id="titleId">{{ title }}</h2>
              <span :id="descriptionId" :class="{ 'sr-only': !message }">
                {{ message || '请确认是否继续操作。' }}
              </span>
            </div>
          </div>
          <div v-if="$slots.default" class="dialog-body">
            <slot />
          </div>
          <div class="dialog-actions">
            <button ref="cancelButton" type="button" class="btn btn-quiet" @click="handleCancel">{{ cancelLabel }}</button>
            <button type="button" class="btn" :class="tone === 'danger' ? 'btn-danger-quiet' : 'btn-primary'"
              :disabled="confirmDisabled" @click="handleConfirm">
              {{ confirmLabel }}
            </button>
          </div>
        </section>
      </div>
    </Transition>
  </Teleport>
</template>