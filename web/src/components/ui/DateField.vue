<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import UiIcon from './UiIcon.vue'

// 统一日期选择：对外仍是 yyyy-MM-dd 字符串，日历按本地日期计算，避免时区偏移。
const props = withDefaults(
  defineProps<{
    // modelValue 字段：存放model Value对应的状态、配置或业务数据。
    modelValue: string
    // label 字段：存放label对应的状态、配置或业务数据。
    label: string
    // placeholder 字段：存放placeholder对应的状态、配置或业务数据。
    placeholder?: string
    // disabled 字段：存放disabled对应的状态、配置或业务数据。
    disabled?: boolean
    // min 字段：存放min对应的状态、配置或业务数据。
    min?: string
    // max 字段：存放max对应的状态、配置或业务数据。
    max?: string
    // clearable 字段：存放clearable对应的状态、配置或业务数据。
    clearable?: boolean
    // 需要额外标记的日期（yyyy-MM-dd），例如操作记录页中「有记录」的日期。
    markedDates?: string[]
  }>(),
  { placeholder: '选择日期', disabled: false, min: '', max: '', clearable: true, markedDates: () => [] },
)

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  'update:modelValue': [value: string]
  'view-month-change': [year: number, month: number]
}>()

// WEEKDAYS 常量：保存WEEKDAYS的当前状态或计算值。
const WEEKDAYS = ['一', '二', '三', '四', '五', '六', '日']

// triggerEl 常量：保存trigger El的响应式界面状态。
const triggerEl = ref<HTMLButtonElement | null>(null)
// popoverEl 常量：保存popover El的响应式界面状态。
const popoverEl = ref<HTMLElement | null>(null)
// open 常量：表示对应条件是否成立或功能是否启用。
const open = ref(false)
// position 常量：保存position的响应式界面状态。
const position = ref({ x: 0, y: 0, width: 0 })

// parseIso：处理与parse Iso相关的输入并更新或返回调用方所需状态。
function parseIso(value: string): Date | null {
  // match 常量：保存match的当前状态或计算值。
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value)
  if (!match) return null
  // date 常量：保存相关事件或状态的时间值。
  const date = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]))
  return Number.isNaN(date.getTime()) ? null : date
}

// toIso：处理与to Iso相关的输入并更新或返回调用方所需状态。
function toIso(date: Date) {
  // month 常量：保存month的当前状态或计算值。
  const month = String(date.getMonth() + 1).padStart(2, '0')
  // day 常量：保存day的当前状态或计算值。
  const day = String(date.getDate()).padStart(2, '0')
  return `${date.getFullYear()}-${month}-${day}`
}

// startOfDay：处理与start Of Day相关的输入并更新或返回调用方所需状态。
function startOfDay(date: Date) {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate())
}

// selectedDate 常量：保存相关事件或状态的时间值。
const selectedDate = computed(() => parseIso(props.modelValue))
// minDate 常量：保存相关事件或状态的时间值。
const minDate = computed(() => parseIso(props.min))
// maxDate 常量：保存相关事件或状态的时间值。
const maxDate = computed(() => parseIso(props.max))
// displayText 常量：根据依赖状态实时派生display Text。
const displayText = computed(() => props.modelValue.replaceAll('-', '/'))
// markedSet 常量：保存去重后的值集合。
const markedSet = computed(() => new Set(props.markedDates))

// today 常量：保存today的当前状态或计算值。
const today = startOfDay(new Date())
// viewMonth 常量：保存view Month的响应式界面状态。
const viewMonth = ref(new Date(today.getFullYear(), today.getMonth(), 1))

// heading 常量：根据依赖状态实时派生heading。
const heading = computed(() => `${viewMonth.value.getFullYear()}年${viewMonth.value.getMonth() + 1}月`)

// 当前显示的月份变化后由父级按需加载标记数据。
watch(viewMonth, (value) => emit('view-month-change', value.getFullYear(), value.getMonth()))

// cellLabel：处理与cell Label相关的输入并更新或返回调用方所需状态。
function cellLabel(date: Date) {
  // text 常量：保存text的当前状态或计算值。
  const text = `${date.getFullYear()}年${date.getMonth() + 1}月${date.getDate()}日`
  return markedSet.value.has(toIso(date)) ? `${text}，有记录` : text
}

// 以周一为首列生成整月网格，月外位置留空，避免跨月按钮干扰读屏与键盘顺序。
const weeks = computed(() => {
  // year 常量：保存year的当前状态或计算值。
  const year = viewMonth.value.getFullYear()
  // month 常量：保存month的当前状态或计算值。
  const month = viewMonth.value.getMonth()
  // offset 常量：保存去重后的值集合。
  const offset = (new Date(year, month, 1).getDay() + 6) % 7
  // dayCount 常量：保存筛选或汇总后的数量。
  const dayCount = new Date(year, month + 1, 0).getDate()
  // cells 常量：保存cells的当前状态或计算值。
  const cells: (Date | null)[] = Array.from({ length: offset }, () => null)
  for (let day = 1; day <= dayCount; day += 1) cells.push(new Date(year, month, day))
  while (cells.length % 7 !== 0) cells.push(null)
  // result 常量：保存result的当前状态或计算值。
  const result: (Date | null)[][] = []
  for (let index = 0; index < cells.length; index += 7) result.push(cells.slice(index, index + 7))
  return result
})

// isSameDay：判断输入是否满足相应条件并返回布尔结果。
function isSameDay(left: Date | null, right: Date | null) {
  if (!left || !right) return false
  return (
    left.getFullYear() === right.getFullYear() &&
    left.getMonth() === right.getMonth() &&
    left.getDate() === right.getDate()
  )
}

// isDateDisabled：判断输入是否满足相应条件并返回布尔结果。
function isDateDisabled(date: Date) {
  if (minDate.value && date < startOfDay(minDate.value)) return true
  if (maxDate.value && date > startOfDay(maxDate.value)) return true
  return false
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
  const y = rect.bottom + 6 > maxY ? Math.max(margin, rect.top - size.height - 6) : rect.bottom + 6
  position.value = { x, y, width: rect.width }
}

// positionStyle 常量：根据依赖状态实时派生position Style。
const positionStyle = computed(() => ({
  // left 字段：存放left对应的状态、配置或业务数据。
  left: `${position.value.x}px`,
  // top 字段：存放top对应的状态、配置或业务数据。
  top: `${position.value.y}px`,
  // minWidth 字段：存放min Width对应的状态、配置或业务数据。
  minWidth: `${Math.max(position.value.width, 240)}px`,
}))

// dayButtons：处理与day Buttons相关的输入并更新或返回调用方所需状态。
function dayButtons() {
  return popoverEl.value ? [...popoverEl.value.querySelectorAll<HTMLButtonElement>('.date-cell')] : []
}

// openPopover：处理与open Popover相关的输入并更新或返回调用方所需状态。
async function openPopover() {
  if (props.disabled || open.value) return
  // anchor 常量：保存anchor的当前状态或计算值。
  const anchor = selectedDate.value ?? today
  viewMonth.value = new Date(anchor.getFullYear(), anchor.getMonth(), 1)
  // rect 常量：保存rect的当前状态或计算值。
  const rect = triggerEl.value?.getBoundingClientRect()
  position.value = { x: rect?.left ?? 0, y: (rect?.bottom ?? 0) + 6, width: rect?.width ?? 0 }
  open.value = true
  // attachListeners 方法：执行该对象的attach Listeners操作并更新或返回所需状态。
  attachListeners()
  await nextTick()
  // clampPosition 方法：执行该对象的clamp Position操作并更新或返回所需状态。
  clampPosition()
  // focusDate 方法：执行该对象的focus Date操作并更新或返回所需状态。
  focusDate(anchor)
}

// closePopover：处理与close Popover相关的输入并更新或返回调用方所需状态。
function closePopover(restoreFocus = true) {
  if (!open.value) return
  open.value = false
  // detachListeners 方法：执行该对象的detach Listeners操作并更新或返回所需状态。
  detachListeners()
  if (restoreFocus) triggerEl.value?.focus()
}

// focusDate：处理与focus Date相关的输入并更新或返回调用方所需状态。
function focusDate(date: Date) {
  // target 常量：保存target的当前状态或计算值。
  const target = dayButtons().find((button) => button.dataset.date === toIso(date))
  target?.focus()
}

// shiftMonth：处理与shift Month相关的输入并更新或返回调用方所需状态。
function shiftMonth(delta: number) {
  viewMonth.value = new Date(viewMonth.value.getFullYear(), viewMonth.value.getMonth() + delta, 1)
}

// moveWithinMonth：处理与move Within Month相关的输入并更新或返回调用方所需状态。
async function moveWithinMonth(target: Date) {
  if (target.getMonth() !== viewMonth.value.getMonth() || target.getFullYear() !== viewMonth.value.getFullYear()) {
    viewMonth.value = new Date(target.getFullYear(), target.getMonth(), 1)
    await nextTick()
    // clampPosition 方法：执行该对象的clamp Position操作并更新或返回所需状态。
    clampPosition()
  }
  // focusDate 方法：执行该对象的focus Date操作并更新或返回所需状态。
  focusDate(target)
}

// selectDate：处理与select Date相关的输入并更新或返回调用方所需状态。
function selectDate(date: Date) {
  if (isDateDisabled(date)) return
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('update:modelValue', toIso(date))
  // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
  closePopover()
}

// togglePopover：切换相应状态并更新派生界面。
function togglePopover() {
  if (open.value) closePopover()
  else void openPopover()
}

// clearDate：清空相应状态、选择或提示。
function clearDate() {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('update:modelValue', '')
  // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
  closePopover()
}

// handleGridKeydown：响应对应事件并同步应用状态。
function handleGridKeydown(event: KeyboardEvent) {
  // active 常量：保存当前选中项或应用状态。
  const active = document.activeElement
  if (!(active instanceof HTMLElement) || !active.dataset.date) return
  // current 常量：保存当前选中项或应用状态。
  const current = parseIso(active.dataset.date)
  if (!current) return
  // offsetBy 常量：保存offset By的当前状态或计算值。
  const offsetBy: Record<string, number> = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 }
  if (event.key in offsetBy) {
    event.preventDefault()
    // next 常量：保存next的当前状态或计算值。
    const next = new Date(current)
    next.setDate(current.getDate() + offsetBy[event.key])
    void moveWithinMonth(next)
    return
  }
  if (event.key === 'PageUp' || event.key === 'PageDown') {
    event.preventDefault()
    // next 常量：保存next的当前状态或计算值。
    const next = new Date(current)
    next.setMonth(current.getMonth() + (event.key === 'PageUp' ? -1 : 1))
    void moveWithinMonth(next)
    return
  }
  if (event.key === 'Home' || event.key === 'End') {
    event.preventDefault()
    // next 常量：保存next的当前状态或计算值。
    const next = new Date(current)
    next.setDate(event.key === 'Home' ? 1 : new Date(current.getFullYear(), current.getMonth() + 1, 0).getDate())
    void moveWithinMonth(next)
    return
  }
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    // closePopover 方法：执行该对象的close Popover操作并更新或返回所需状态。
    closePopover()
    return
  }
  if (event.key === 'Tab') closePopover(false)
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

// handleGlobalClose：响应对应事件并同步应用状态。
function handleGlobalClose() {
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
  <span class="date-field">
    <button ref="triggerEl" type="button" class="input date-trigger" :disabled="disabled" :aria-label="label"
      aria-haspopup="dialog" :aria-expanded="open" @click="togglePopover">
      <UiIcon name="calendar" :size="15" />
      <span class="date-trigger-text" :class="{ 'is-placeholder': !displayText }">
        {{ displayText || placeholder }}
      </span>
    </button>

    <Teleport to="body">
      <Transition name="date-popover">
        <div v-if="open" ref="popoverEl" class="date-popover is-floating" role="dialog" :aria-label="label"
          :style="positionStyle" @keydown="handleGridKeydown">
          <div class="date-calendar">
            <div class="date-calendar-head">
              <button type="button" class="btn btn-quiet btn-icon btn-sm" aria-label="上个月" @click="shiftMonth(-1)">
                <UiIcon name="chevrons-left" :size="14" />
              </button>
              <span class="date-heading" aria-live="polite">{{ heading }}</span>
              <button type="button" class="btn btn-quiet btn-icon btn-sm" aria-label="下个月" @click="shiftMonth(1)">
                <UiIcon name="chevrons-right" :size="14" />
              </button>
            </div>

            <table class="date-grid">
              <thead>
                <tr>
                  <th v-for="day in WEEKDAYS" :key="day" scope="col" class="date-weekday">{{ day }}</th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="(week, weekIndex) in weeks" :key="weekIndex">
                  <td v-for="(date, dayIndex) in week" :key="dayIndex">
                    <button v-if="date" type="button" class="date-cell"
                      :class="{
                        'is-selected': isSameDay(date, selectedDate),
                        'is-today': isSameDay(date, today),
                        'has-records': markedSet.has(toIso(date)),
                      }"
                      :data-date="toIso(date)" :disabled="isDateDisabled(date)" :aria-pressed="isSameDay(date, selectedDate)"
                      :aria-label="cellLabel(date)" @click="selectDate(date)">
                      {{ date.getDate() }}
                    </button>
                  </td>
                </tr>
              </tbody>
            </table>

            <div v-if="clearable" class="date-actions">
              <button type="button" class="btn btn-quiet btn-sm" @click="clearDate">清除</button>
            </div>
          </div>
        </div>
      </Transition>
    </Teleport>
  </span>
</template>