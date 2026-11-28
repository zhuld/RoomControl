<script setup lang="ts">
import { parseDate, type DateValue } from '@internationalized/date'
import {
  DatePickerCalendar,
  DatePickerCell,
  DatePickerCellTrigger,
  DatePickerContent,
  DatePickerGrid,
  DatePickerGridBody,
  DatePickerGridHead,
  DatePickerGridRow,
  DatePickerHeadCell,
  DatePickerHeading,
  DatePickerNext,
  DatePickerPrev,
  DatePickerRoot,
  DatePickerTrigger,
} from 'reka-ui'
import { computed } from 'vue'
import UiIcon from './UiIcon.vue'

// 统一日期选择：对外仍使用 yyyy-MM-dd 字符串，内部转换为 Reka 需要的 CalendarDate。
const props = withDefaults(
  defineProps<{
    modelValue: string
    label: string
    placeholder?: string
    disabled?: boolean
    min?: string
    max?: string
    clearable?: boolean
  }>(),
  { placeholder: '选择日期', disabled: false, min: '', max: '', clearable: true },
)

const emit = defineEmits<{
  'update:modelValue': [value: string]
}>()

function toDateValue(value: string) {
  if (!value) return undefined
  try {
    return parseDate(value)
  } catch {
    return undefined
  }
}

const value = computed(() => toDateValue(props.modelValue))
const minValue = computed(() => toDateValue(props.min))
const maxValue = computed(() => toDateValue(props.max))
const displayText = computed(() => props.modelValue.replaceAll('-', '/'))

function handleChange(next: DateValue | undefined) {
  emit('update:modelValue', next ? next.toString() : '')
}

function clearDate() {
  emit('update:modelValue', '')
}
</script>

<template>
  <span class="date-field">
    <DatePickerRoot :model-value="value" :min-value="minValue" :max-value="maxValue" :disabled="disabled" locale="zh-CN"
      @update:model-value="handleChange">
      <DatePickerTrigger as-child>
        <button type="button" class="input date-trigger" :disabled="disabled" :aria-label="label">
          <UiIcon name="calendar" :size="15" />
          <span class="date-trigger-text" :class="{ 'is-placeholder': !displayText }">
            {{ displayText || placeholder }}
          </span>
        </button>
      </DatePickerTrigger>

      <DatePickerContent class="date-popover" :side-offset="6" align="start">
        <DatePickerCalendar v-slot="{ weekDays, grid }" class="date-calendar">
          <div class="date-calendar-head">
            <DatePickerPrev class="btn btn-quiet btn-icon btn-sm" aria-label="上个月">
              <UiIcon name="chevrons-left" :size="14" />
            </DatePickerPrev>
            <DatePickerHeading class="date-heading" />
            <DatePickerNext class="btn btn-quiet btn-icon btn-sm" aria-label="下个月">
              <UiIcon name="chevrons-right" :size="14" />
            </DatePickerNext>
          </div>

          <DatePickerGrid class="date-grid">
            <DatePickerGridHead>
              <DatePickerGridRow>
                <DatePickerHeadCell v-for="day in weekDays" :key="day" class="date-weekday">
                  {{ day }}
                </DatePickerHeadCell>
              </DatePickerGridRow>
            </DatePickerGridHead>
            <DatePickerGridBody v-for="(month, monthIndex) in grid" :key="monthIndex">
              <DatePickerGridRow v-for="(week, weekIndex) in month.rows" :key="weekIndex">
                <DatePickerCell v-for="(date, dayIndex) in week" :key="dayIndex" :date="date">
                  <DatePickerCellTrigger :day="date" :month="month.value" class="date-cell" />
                </DatePickerCell>
              </DatePickerGridRow>
            </DatePickerGridBody>
          </DatePickerGrid>

          <div v-if="clearable" class="date-actions">
            <button type="button" class="btn btn-quiet btn-sm" @click="clearDate">清除</button>
          </div>
        </DatePickerCalendar>
      </DatePickerContent>
    </DatePickerRoot>
  </span>
</template>
