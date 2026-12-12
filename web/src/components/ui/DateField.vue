<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import UiIcon from './UiIcon.vue'

// 统一日期选择：对外仍是 yyyy-MM-dd 字符串，日历按本地日期计算，避免时区偏移。
const props = withDefaults(
  defineProps<{
    modelValue: string
    label: string
    placeholder?: string
    disabled?: boolean
    min?: string
    max?: string
    clearable?: boolean
    // 需要额外标记的日期（yyyy-MM-dd），例如操作记录页中「有记录」的日期。
    markedDates?: string[]
  }>(),
  { placeholder: '选择日期', disabled: false, min: '', max: '', clearable: true, markedDates: () => [] },
)

const emit = defineEmits<{
  'update:modelValue': [value: string]
  'view-month-change': [year: number, month: number]
}>()

const WEEKDAYS = ['一', '二', '三', '四', '五', '六', '日']

const triggerEl = ref<HTMLButtonElement | null>(null)
const popoverEl = ref<HTMLElement | null>(null)
const open = ref(false)
const position = ref({ x: 0, y: 0, width: 0 })

function parseIso(value: string): Date | null {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value)
  if (!match) return null
  const date = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]))
  return Number.isNaN(date.getTime()) ? null : date
}

function toIso(date: Date) {
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  return `${date.getFullYear()}-${month}-${day}`
}

function startOfDay(date: Date) {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate())
}

const selectedDate = computed(() => parseIso(props.modelValue))
const minDate = computed(() => parseIso(props.min))
const maxDate = computed(() => parseIso(props.max))
const displayText = computed(() => props.modelValue.replaceAll('-', '/'))
const markedSet = computed(() => new Set(props.markedDates))

const today = startOfDay(new Date())
const viewMonth = ref(new Date(today.getFullYear(), today.getMonth(), 1))

const heading = computed(() => `${viewMonth.value.getFullYear()}年${viewMonth.value.getMonth() + 1}月`)

// 当前显示的月份变化后由父级按需加载标记数据。
watch(viewMonth, (value) => emit('view-month-change', value.getFullYear(), value.getMonth()))

function cellLabel(date: Date) {
  const text = `${date.getFullYear()}年${date.getMonth() + 1}月${date.getDate()}日`
  return markedSet.value.has(toIso(date)) ? `${text}，有记录` : text
}

// 以周一为首列生成整月网格，月外位置留空，避免跨月按钮干扰读屏与键盘顺序。
const weeks = computed(() => {
  const year = viewMonth.value.getFullYear()
  const month = viewMonth.value.getMonth()
  const offset = (new Date(year, month, 1).getDay() + 6) % 7
  const dayCount = new Date(year, month + 1, 0).getDate()
  const cells: (Date | null)[] = Array.from({ length: offset }, () => null)
  for (let day = 1; day <= dayCount; day += 1) cells.push(new Date(year, month, day))
  while (cells.length % 7 !== 0) cells.push(null)
  const result: (Date | null)[][] = []
  for (let index = 0; index < cells.length; index += 7) result.push(cells.slice(index, index + 7))
  return result
})

function isSameDay(left: Date | null, right: Date | null) {
  if (!left || !right) return false
  return (
    left.getFullYear() === right.getFullYear() &&
    left.getMonth() === right.getMonth() &&
    left.getDate() === right.getDate()
  )
}

function isDateDisabled(date: Date) {
  if (minDate.value && date < startOfDay(minDate.value)) return true
  if (maxDate.value && date > startOfDay(maxDate.value)) return true
  return false
}

function clampPosition() {
  const trigger = triggerEl.value
  const popover = popoverEl.value
  if (!trigger || !popover) return
  const rect = trigger.getBoundingClientRect()
  const size = popover.getBoundingClientRect()
  const margin = 8
  const x = Math.max(margin, Math.min(rect.left, window.innerWidth - size.width - margin))
  const maxY = window.innerHeight - size.height - margin
  const y = rect.bottom + 6 > maxY ? Math.max(margin, rect.top - size.height - 6) : rect.bottom + 6
  position.value = { x, y, width: rect.width }
}

const positionStyle = computed(() => ({
  left: `${position.value.x}px`,
  top: `${position.value.y}px`,
  minWidth: `${Math.max(position.value.width, 240)}px`,
}))

function dayButtons() {
  return popoverEl.value ? [...popoverEl.value.querySelectorAll<HTMLButtonElement>('.date-cell')] : []
}

async function openPopover() {
  if (props.disabled || open.value) return
  const anchor = selectedDate.value ?? today
  viewMonth.value = new Date(anchor.getFullYear(), anchor.getMonth(), 1)
  const rect = triggerEl.value?.getBoundingClientRect()
  position.value = { x: rect?.left ?? 0, y: (rect?.bottom ?? 0) + 6, width: rect?.width ?? 0 }
  open.value = true
  attachListeners()
  await nextTick()
  clampPosition()
  focusDate(anchor)
}

function closePopover(restoreFocus = true) {
  if (!open.value) return
  open.value = false
  detachListeners()
  if (restoreFocus) triggerEl.value?.focus()
}

function focusDate(date: Date) {
  const target = dayButtons().find((button) => button.dataset.date === toIso(date))
  target?.focus()
}

function shiftMonth(delta: number) {
  viewMonth.value = new Date(viewMonth.value.getFullYear(), viewMonth.value.getMonth() + delta, 1)
}

async function moveWithinMonth(target: Date) {
  if (target.getMonth() !== viewMonth.value.getMonth() || target.getFullYear() !== viewMonth.value.getFullYear()) {
    viewMonth.value = new Date(target.getFullYear(), target.getMonth(), 1)
    await nextTick()
    clampPosition()
  }
  focusDate(target)
}

function selectDate(date: Date) {
  if (isDateDisabled(date)) return
  emit('update:modelValue', toIso(date))
  closePopover()
}

function togglePopover() {
  if (open.value) closePopover()
  else void openPopover()
}

function clearDate() {
  emit('update:modelValue', '')
  closePopover()
}

function handleGridKeydown(event: KeyboardEvent) {
  const active = document.activeElement
  if (!(active instanceof HTMLElement) || !active.dataset.date) return
  const current = parseIso(active.dataset.date)
  if (!current) return
  const offsetBy: Record<string, number> = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 }
  if (event.key in offsetBy) {
    event.preventDefault()
    const next = new Date(current)
    next.setDate(current.getDate() + offsetBy[event.key])
    void moveWithinMonth(next)
    return
  }
  if (event.key === 'PageUp' || event.key === 'PageDown') {
    event.preventDefault()
    const next = new Date(current)
    next.setMonth(current.getMonth() + (event.key === 'PageUp' ? -1 : 1))
    void moveWithinMonth(next)
    return
  }
  if (event.key === 'Home' || event.key === 'End') {
    event.preventDefault()
    const next = new Date(current)
    next.setDate(event.key === 'Home' ? 1 : new Date(current.getFullYear(), current.getMonth() + 1, 0).getDate())
    void moveWithinMonth(next)
    return
  }
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    closePopover()
    return
  }
  if (event.key === 'Tab') closePopover(false)
}

function handlePointerDown(event: PointerEvent) {
  const target = event.target as Node | null
  if (!target) return
  if (popoverEl.value?.contains(target) || triggerEl.value?.contains(target)) return
  closePopover(false)
}

function handleGlobalClose() {
  closePopover(false)
}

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

onBeforeUnmount(() => {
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