<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import UiIcon from './UiIcon.vue'

// 统一日期选择：对外仍是 yyyy-MM-dd 字符串，日历按本地日期计算，避免时区偏移。
// modelValue 为 yyyy-MM-dd 字符串；min/max 为可选的日期边界（含当天）；markedDates 用于标记有数据的日期。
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

// 严格解析 yyyy-MM-dd 并按本地时区构造 Date，非法格式返回 null，避免 new Date('yyyy-MM-dd') 的 UTC 偏移。
function parseIso(value: string): Date | null {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value)
  if (!match) return null
  const date = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]))
  return Number.isNaN(date.getTime()) ? null : date
}

// 将本地日期格式化为 yyyy-MM-dd，月、日补零。
function toIso(date: Date) {
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  return `${date.getFullYear()}-${month}-${day}`
}

// 抹去时分秒，只比较日期。边界判断和「今天」高亮都以此为准。
function startOfDay(date: Date) {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate())
}

const selectedDate = computed(() => parseIso(props.modelValue))
const minDate = computed(() => parseIso(props.min))
const maxDate = computed(() => parseIso(props.max))
// 触发器展示为 yyyy/MM/dd；markedSet 提供 O(1) 的标记日期查询。
const displayText = computed(() => props.modelValue.replaceAll('-', '/'))
const markedSet = computed(() => new Set(props.markedDates))

// today 固定为打开组件当天的零点；viewMonth 指向当前日历展示月份的第一天。
const today = startOfDay(new Date())
const viewMonth = ref(new Date(today.getFullYear(), today.getMonth(), 1))

// 日历标题（如「2026年12月」）。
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

// 按年月日比较两个日期是否同一天（忽略时间与空值）。
function isSameDay(left: Date | null, right: Date | null) {
  if (!left || !right) return false
  return (
    left.getFullYear() === right.getFullYear() &&
    left.getMonth() === right.getMonth() &&
    left.getDate() === right.getDate()
  )
}

// 超出 min/max 范围的日期禁用；边界当天仍可选。
function isDateDisabled(date: Date) {
  if (minDate.value && date < startOfDay(minDate.value)) return true
  if (maxDate.value && date > startOfDay(maxDate.value)) return true
  return false
}

// 按触发器位置与日历浮层尺寸做视口夹取：下方空间不足时翻到触发器上方。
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

// 打开时定位到已选日期所在月份（未选则今天），完成视口夹取后聚焦对应日期按钮。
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

// 通过 data-date 找到日期格并聚焦，供键盘导航与打开定位复用。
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

// 选择可用日期后回写 yyyy-MM-dd 并关闭日历、恢复触发器焦点。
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

// 日期网格键盘导航：方向键按天/周移动，PageUp/PageDown 切月，Home/End 跳月初/月末，
// 跨月时先切换展示月份并等待 DOM 更新再聚焦，Esc 关闭、Tab 关闭且不抢焦点。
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

// 打开期间监听全局指针按下、滚动与窗口缩放，点击日历或触发器之外时收起浮层。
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

// 卸载时兜底移除全局监听；disabled 变为 true 时也立即收起日历。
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