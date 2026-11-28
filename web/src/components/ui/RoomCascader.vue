<script setup lang="ts">
import {
  SelectContent,
  SelectIcon,
  SelectItem,
  SelectItemText,
  SelectPortal,
  SelectRoot,
  SelectTrigger,
  SelectValue,
  SelectViewport,
} from 'reka-ui'
import { computed, ref, watch } from 'vue'
import { buildingOf, collator, floorOf } from '../../lib/rooms'
import type { Room } from '../../types'
import UiIcon from './UiIcon.vue'

// 统一的教室选择方式：楼栋 → 楼层 → 教室三级联动。
const props = withDefaults(
  defineProps<{
    rooms: Room[]
    modelValue: string
    allowAll?: boolean
    stacked?: boolean
  }>(),
  { allowAll: false, stacked: false },
)

const emit = defineEmits<{
  'update:modelValue': [roomId: string]
  'levels-change': [levels: { building: string; floor: string }]
}>()

// Reka 的选项值不能为空字符串，用哨兵值表示「全部」，对外仍映射回空字符串。
const ALL_OPTION = '\u0000all'

const selectedBuilding = ref('')
const selectedFloor = ref('')

const buildingOptions = computed(() =>
  [...new Set(props.rooms.map(buildingOf))].sort(collator.compare),
)

const floorOptions = computed(() =>
  selectedBuilding.value
    ? [...new Set(props.rooms.filter((room) => buildingOf(room) === selectedBuilding.value).map(floorOf))].sort(
      collator.compare,
    )
    : [],
)

const roomOptions = computed(() =>
  selectedBuilding.value && selectedFloor.value
    ? props.rooms
      .filter(
        (room) =>
          buildingOf(room) === selectedBuilding.value && floorOf(room) === selectedFloor.value,
      )
      .sort((left, right) => collator.compare(left.name, right.name))
    : [],
)

const buildingModel = computed(() =>
  selectedBuilding.value || !props.allowAll ? selectedBuilding.value : ALL_OPTION,
)

const floorModel = computed(() =>
  selectedFloor.value || !props.allowAll ? selectedFloor.value : ALL_OPTION,
)

function syncFromValue() {
  if (!props.modelValue) {
    // 允许「全部」时保留用户已经选择的楼栋/楼层，便于继续筛选。
    if (props.allowAll) return
    selectedBuilding.value = ''
    selectedFloor.value = ''
    return
  }

  const room = props.rooms.find((item) => item.id === props.modelValue)
  if (!room) return
  selectedBuilding.value = buildingOf(room)
  selectedFloor.value = floorOf(room)
}

watch(() => props.modelValue, syncFromValue, { immediate: true })
watch(
  () => props.rooms,
  () => {
    if (props.modelValue) syncFromValue()
  },
  { immediate: true },
)

function emitLevels() {
  emit('levels-change', {
    building: selectedBuilding.value,
    floor: selectedFloor.value,
  })
}

function emitRoom(roomId: string) {
  emit('update:modelValue', roomId)
  emitLevels()
}

function toValue(value: unknown) {
  return value === ALL_OPTION || typeof value !== 'string' ? '' : value
}

function onBuildingSelect(value: unknown) {
  selectedBuilding.value = toValue(value)
  selectedFloor.value = ''

  if (!selectedBuilding.value) {
    emitRoom('')
    return
  }

  if (props.allowAll) {
    // 楼栋/楼层变化先扩大筛选范围，用户选择具体教室后再收敛。
    emitRoom('')
    return
  }

  selectedFloor.value = floorOptions.value[0] ?? ''
  emitRoom(roomOptions.value[0]?.id ?? '')
}

function onFloorSelect(value: unknown) {
  selectedFloor.value = toValue(value)

  if (props.allowAll || !selectedFloor.value) {
    emitRoom('')
    return
  }

  emitRoom(roomOptions.value[0]?.id ?? '')
}
</script>

<template>
  <div class="room-cascader" :class="{ 'is-stacked': stacked }" role="group" aria-label="教室选择">
    <SelectRoot :model-value="buildingModel" @update:model-value="onBuildingSelect">
      <SelectTrigger as-child>
        <button type="button" class="select select-trigger" aria-label="楼栋">
          <SelectValue as-child>
            <span class="select-label" :class="{ 'is-placeholder': !selectedBuilding }">
              {{ selectedBuilding || (allowAll ? '全部楼栋' : '选择楼栋') }}
            </span>
          </SelectValue>
          <SelectIcon as-child>
            <UiIcon class="select-chevron" name="chevron-right" :size="12" />
          </SelectIcon>
        </button>
      </SelectTrigger>
      <SelectPortal>
        <SelectContent class="select-popover" position="popper" :side-offset="4" align="start">
          <SelectViewport>
            <SelectItem v-if="allowAll" :value="ALL_OPTION" class="select-option">
              <SelectItemText>全部楼栋</SelectItemText>
            </SelectItem>
            <SelectItem v-for="building in buildingOptions" :key="building" :value="building" class="select-option">
              <SelectItemText>{{ building }}</SelectItemText>
            </SelectItem>
          </SelectViewport>
        </SelectContent>
      </SelectPortal>
    </SelectRoot>

    <SelectRoot :model-value="floorModel" :disabled="!selectedBuilding" @update:model-value="onFloorSelect">
      <SelectTrigger as-child>
        <button type="button" class="select select-trigger" aria-label="楼层" :disabled="!selectedBuilding">
          <SelectValue as-child>
            <span class="select-label" :class="{ 'is-placeholder': !selectedFloor }">
              {{ selectedFloor || (allowAll ? '全部楼层' : '选择楼层') }}
            </span>
          </SelectValue>
          <SelectIcon as-child>
            <UiIcon class="select-chevron" name="chevron-right" :size="12" />
          </SelectIcon>
        </button>
      </SelectTrigger>
      <SelectPortal>
        <SelectContent class="select-popover" position="popper" :side-offset="4" align="start">
          <SelectViewport>
            <SelectItem v-if="allowAll" :value="ALL_OPTION" class="select-option">
              <SelectItemText>全部楼层</SelectItemText>
            </SelectItem>
            <SelectItem v-for="floor in floorOptions" :key="floor" :value="floor" class="select-option">
              <SelectItemText>{{ floor }}</SelectItemText>
            </SelectItem>
          </SelectViewport>
        </SelectContent>
      </SelectPortal>
    </SelectRoot>
  </div>
</template>
