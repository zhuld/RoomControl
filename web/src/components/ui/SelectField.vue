<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import UiIcon from './UiIcon.vue'

// 轻量下拉选择：触发器沿用 .select 外观，浮层按触发器定位并按视口收回。
// 选项可携带可选的 swatch，用于在下拉项与触发器中渲染颜色块预览（如主题选择）。
const props = withDefaults(
  defineProps<{
    // modelValue 字段：存放model Value对应的状态、配置或业务数据。
    modelValue: string
    // options 字段：存放供界面展示或处理的集合。
    options: { value: string; label: string; swatch?: string }[]
    // label 字段：存放label对应的状态、配置或业务数据。
    label: string
    // placeholder 字段：存放placeholder对应的状态、配置或业务数据。
    placeholder?: string
    // disabled 字段：存放disabled对应的状态、配置或业务数据。
    disabled?: boolean
  }>(),
  { placeholder: '请选择', disabled: false },
)

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  'update:modelValue': [value: string]
}>()

// triggerEl 常量：保存trigger El的响应式界面状态。
const triggerEl = ref<HTMLButtonElement | null>(null)
// popoverEl 常量：保存popover El的响应式界面状态。
const popoverEl = ref<HTMLElement | null>(null)
// open 常量：表示对应条件是否成立或功能是否启用。
const open = ref(false)
// position 常量：保存position的响应式界面状态。
const position = ref({ x: 0, y: 0, width: 160 })

// selectedIndex 常量：保存当前选中项或应用状态。
const selectedIndex = computed(() => props.options.findIndex((option) => option.value === props.modelValue))
// selectedLabel 常量：保存当前选中项或应用状态。
const selectedLabel = computed(() => props.options.find((option) => option.value === props.modelValue)?.label ?? '')
// selectedSwatch 常量：保存当前选中项或应用状态。
const selectedSwatch = computed(() => props.options.find((option) => option.value === props.modelValue)?.swatch)
// positionStyle 常量：根据依赖状态实时派生position Style。
const positionStyle = computed(() => ({
  // left 字段：存放left对应的状态、配置或业务数据。
  left: `${position.value.x}px`,
  // top 字段：存放top对应的状态、配置或业务数据。
  top: `${position.value.y}px`,
  // minWidth 字段：存放min Width对应的状态、配置或业务数据。
  minWidth: `${position.value.width}px`,
}))

// optionButtons：处理与option Buttons相关的输入并更新或返回调用方所需状态。
function optionButtons() {
  return popoverEl.value ? [...popoverEl.value.querySelectorAll<HTMLButtonElement>('.select-option')] : []
}

// clampPosition：处理与clamp Position相关的输入并更新或返回调用方所需状态。
function clampPosition() {
  // trigger 常量：保存trigger的当前状态或计算值。
  const trigger = triggerEl.value
  // popover 常量：保存popover的当前状态或计算值。
  const popover = popoverEl.value
  if (!trigger || !popover) return
  // rect 常量：保存rect的当前状态或计算值。
  const rect = trigger.getBoundingClientRect()
  // size 常量：保存筛选或汇总后的数量。
  const size = popover.getBoundingClientRect()
  // margin 常量：保存margin的当前状态或计算值。
  const margin = 8
  // x 常量：保存x的当前状态或计算值。
  const x = Math.max(margin, Math.min(rect.left, window.innerWidth - size.width - margin))
  // maxY 常量：保存max Y的当前状态或计算值。
  const maxY = window.innerHeight - size.height - margin
  // y 常量：保存y的当前状态或计算值。
  const y = rect.bottom + 4 > maxY ? Math.max(margin, rect.top - size.height - 4) : rect.bottom + 4
  position.value = { x, y, width: rect.width }
}

// openPopover：处理与open Popover相关的输入并更新或返回调用方所需状态。
async function openPopover() {
  if (props.disabled || open.value) return
  // rect 常量：保存rect的当前状态或计算值。
  const rect = triggerEl.value?.getBoundingClientRect()
  position.value = { x: rect?.left ?? 0, y: (rect?.bottom ?? 0) + 4, width: rect?.width ?? 160 }
  open.value = true
  // attachListeners 方法：执行该对象的attach Listeners操作并更新或返回所需状态。
  attachListeners()
  await nextTick()
  // clampPosition 方法：执行该对象的clamp Position操作并更新或返回所需状态。
  clampPosition()
  // optionButtons 方法：执行该对象的option Buttons操作并更新或返回所需状态。
  optionButtons()[Math.max(0, selectedIndex.value)]?.focus()
}

// closePopover：处理与close Popover相关的输入并更新或返回调用方所需状态。
function closePopover(restoreFocus = true) {
  if (!open.value) return
  open.value = false
  // detachListeners 方法：执行该对象的detach Listeners操作并更新或返回所需状态。
  detachListeners()
  if (restoreFocus) triggerEl.value?.focus()
}

// choose：处理与choose相关的输入并更新或返回调用方所需状态。
function choose(value: string) {
  // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
  closePopover()
  if (value !== props.modelValue) emit('update:modelValue', value)
}

// toggle：处理与toggle相关的输入并更新或返回调用方所需状态。
function toggle() {
  if (open.value) closePopover()
  else void openPopover()
}

// handleTriggerKeydown：响应对应事件并同步应用状态。
function handleTriggerKeydown(event: KeyboardEvent) {
  if (event.key === 'ArrowDown' || event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    void openPopover()
  } else if (event.key === 'Escape' && open.value) {
    event.preventDefault()
    // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
    closePopover()
  }
}

// handleListKeydown：响应对应事件并同步应用状态。
function handleListKeydown(event: KeyboardEvent) {
  // buttons 常量：保存buttons的当前状态或计算值。
  const buttons = optionButtons()
  if (!buttons.length) return
  // index 常量：保存index的当前状态或计算值。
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
    // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
    closePopover()
  } else if (event.key === 'Tab') {
    // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
    closePopover(false)
  }
}

// handlePointerDown：响应对应事件并同步应用状态。
function handlePointerDown(event: PointerEvent) {
  // target 常量：保存target的当前状态或计算值。
  const target = event.target as Node | null
  if (!target) return
  if (popoverEl.value?.contains(target) || triggerEl.value?.contains(target)) return
  // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
  closePopover(false)
}

// 滚动与缩放只关闭“浮层之外”引起的位移；浮层自身滚动（长列表）必须保留。
function handleGlobalClose(event: Event) {
  // target 常量：保存target的当前状态或计算值。
  const target = event.target
  if (target instanceof Node && popoverEl.value?.contains(target)) return
  // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
  closePopover(false)
}

// attachListeners：处理与attach Listeners相关的输入并更新或返回调用方所需状态。
function attachListeners() {
  window.addEventListener('pointerdown', handlePointerDown, true)
  window.addEventListener('scroll', handleGlobalClose, true)
  window.addEventListener('resize', handleGlobalClose)
}

// detachListeners：处理与detach Listeners相关的输入并更新或返回调用方所需状态。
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

onBeforeUnmount(() => {
  // detachListeners 方法：执行该对象的detach Listeners操作并更新或返回所需状态。
  detachListeners()
})
</script>

<template>
  <span class="select-field">
    <button ref="triggerEl" type="button" class="select select-trigger" :class="{ 'is-open': open }"
      :disabled="disabled" :aria-label="label" aria-haspopup="listbox" :aria-expanded="open"
      @click="toggle" @keydown="handleTriggerKeydown">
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