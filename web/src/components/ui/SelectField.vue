<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import UiIcon from './UiIcon.vue'

// 轻量下拉选择：触发器沿用 .select 外观，浮层按触发器定位并按视口收回。
// 选项可携带可选的 swatch，用于在下拉项与触发器中渲染颜色块预览（如主题选择）。
const props = withDefaults(
  defineProps<{
    modelValue: string
    options: { value: string; label: string; swatch?: string }[]
    label: string
    placeholder?: string
    disabled?: boolean
  }>(),
  { placeholder: '请选择', disabled: false },
)

const emit = defineEmits<{
  'update:modelValue': [value: string]
}>()

// triggerEl/popoverEl 用于定位与判断点击是否在浮层内；position 为浮层在视口内的坐标与宽度。
const triggerEl = ref<HTMLButtonElement | null>(null)
const popoverEl = ref<HTMLElement | null>(null)
const open = ref(false)
const position = ref({ x: 0, y: 0, width: 160 })

// 由受控的 modelValue 反查当前选项的下标、显示文字与色块预览。
const selectedIndex = computed(() => props.options.findIndex((option) => option.value === props.modelValue))
const selectedLabel = computed(() => props.options.find((option) => option.value === props.modelValue)?.label ?? '')
const selectedSwatch = computed(() => props.options.find((option) => option.value === props.modelValue)?.swatch)
const positionStyle = computed(() => ({
  left: `${position.value.x}px`,
  top: `${position.value.y}px`,
  minWidth: `${position.value.width}px`,
}))

function optionButtons() {
  return popoverEl.value ? [...popoverEl.value.querySelectorAll<HTMLButtonElement>('.select-option')] : []
}

// 按触发器位置与浮层实际尺寸做视口夹取：横向左右留 8px，下方空间不足时翻到触发器上方。
function clampPosition() {
  const trigger = triggerEl.value
  const popover = popoverEl.value
  if (!trigger || !popover) return
  const rect = trigger.getBoundingClientRect()
  const size = popover.getBoundingClientRect()
  const margin = 8
  const x = Math.max(margin, Math.min(rect.left, window.innerWidth - size.width - margin))
  const maxY = window.innerHeight - size.height - margin
  const y = rect.bottom + 4 > maxY ? Math.max(margin, rect.top - size.height - 4) : rect.bottom + 4
  position.value = { x, y, width: rect.width }
}

// 打开时先按触发器下方估算定位，渲染后夹取到视口内，并聚焦当前选中项（否则聚焦第一项）。
async function openPopover() {
  if (props.disabled || open.value) return
  const rect = triggerEl.value?.getBoundingClientRect()
  position.value = { x: rect?.left ?? 0, y: (rect?.bottom ?? 0) + 4, width: rect?.width ?? 160 }
  open.value = true
  attachListeners()
  await nextTick()
  clampPosition()
  optionButtons()[Math.max(0, selectedIndex.value)]?.focus()
}

// 关闭浮层并删除全局监听；默认把焦点还给触发器。
function closePopover(restoreFocus = true) {
  if (!open.value) return
  open.value = false
  detachListeners()
  if (restoreFocus) triggerEl.value?.focus()
}

function choose(value: string) {
  closePopover()
  if (value !== props.modelValue) emit('update:modelValue', value)
}

function toggle() {
  if (open.value) closePopover()
  else void openPopover()
}

function handleTriggerKeydown(event: KeyboardEvent) {
  if (event.key === 'ArrowDown' || event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    void openPopover()
  } else if (event.key === 'Escape' && open.value) {
    event.preventDefault()
    closePopover()
  }
}

// 浮层内键盘导航：方向键循环移动、Home/End 跳首尾、Esc 关闭并阻止冒泡、Tab 关闭不抢焦点。
function handleListKeydown(event: KeyboardEvent) {
  const buttons = optionButtons()
  if (!buttons.length) return
  const index = buttons.indexOf(document.activeElement as HTMLButtonElement)
  if (event.key === 'ArrowDown') {
    event.preventDefault()
    buttons[(index + 1) % buttons.length]?.focus()
  } else if (event.key === 'ArrowUp') {
    event.preventDefault()
    buttons[(index - 1 + buttons.length) % buttons.length]?.focus()
  } else if (event.key === 'Home') {
    event.preventDefault()
    buttons[0]?.focus()
  } else if (event.key === 'End') {
    event.preventDefault()
    buttons[buttons.length - 1]?.focus()
  } else if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    closePopover()
  } else if (event.key === 'Tab') {
    closePopover(false)
  }
}

function handlePointerDown(event: PointerEvent) {
  const target = event.target as Node | null
  if (!target) return
  if (popoverEl.value?.contains(target) || triggerEl.value?.contains(target)) return
  closePopover(false)
}

// 滚动与缩放只关闭“浮层之外”引起的位移；浮层自身滚动（长列表）必须保留。
function handleGlobalClose(event: Event) {
  const target = event.target
  if (target instanceof Node && popoverEl.value?.contains(target)) return
  closePopover(false)
}

// 打开期间监听全局指针按下、滚动与窗口缩放，任一外部交互都会收起浮层。
function attachListeners() {
  window.addEventListener('pointerdown', handlePointerDown, true)
  window.addEventListener('scroll', handleGlobalClose, true)
  window.addEventListener('resize', handleGlobalClose)
}

function detachListeners() {
  window.removeEventListener('pointerdown', handlePointerDown, true)
  window.removeEventListener('scroll', handleGlobalClose, true)
  window.removeEventListener('resize', handleGlobalClose)
}

watch(
  () => props.disabled,
  (disabled) => {
    if (disabled) closePopover(false)
  },
)

// 卸载时兜底删除全局监听；disabled 变为 true 时也立即收起浮层。
onBeforeUnmount(() => {
  detachListeners()
})
</script>

<template>
  <span class="select-field">
    <button ref="triggerEl" type="button" class="select select-trigger" :class="{ 'is-open': open }"
      :disabled="disabled" :aria-label="label" aria-haspopup="listbox" :aria-expanded="open" @click="toggle"
      @keydown="handleTriggerKeydown">
      <span v-if="selectedSwatch" class="select-swatch" :style="{ background: selectedSwatch }"></span>
      <span class="select-label" :class="{ 'is-placeholder': !selectedLabel }">
        {{ selectedLabel || placeholder }}
      </span>
      <UiIcon class="select-chevron" name="chevron-right" :size="12" />
    </button>

    <Teleport to="body">
      <Transition name="select-popover" appear>
        <div v-if="open" ref="popoverEl" class="select-popover is-floating" role="listbox" :aria-label="label"
          :style="positionStyle" @keydown="handleListKeydown">
          <button v-for="option in options" :key="option.value" type="button" class="select-option"
            :class="{ 'is-selected': option.value === modelValue }" role="option"
            :aria-selected="option.value === modelValue" @click="choose(option.value)">
            <span v-if="option.swatch" class="select-swatch" :style="{ background: option.swatch }"></span>
            {{ option.label }}
          </button>
        </div>
      </Transition>
    </Teleport>

  </span>
</template>