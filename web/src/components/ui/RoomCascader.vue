<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { buildingOf, collator, floorOf, sortBuildingNames } from '../../lib/rooms'
import type { Room } from '../../types'
import SelectField from './SelectField.vue'

// 统一的教室选择方式：楼栋 → 楼层 → 教室三级联动。
const props = withDefaults(
  defineProps<{
    rooms: Room[]
    modelValue: string
    allowAll?: boolean
    stacked?: boolean
    selectRoom?: boolean
  }>(),
  { allowAll: false, stacked: false, selectRoom: false },
)

const emit = defineEmits<{
  'update:modelValue': [roomId: string]
  'levels-change': [levels: { building: string; floor: string }]
}>()

const selectedBuilding = ref('')
const selectedFloor = ref('')

const buildingNames = computed(() => sortBuildingNames(props.rooms))

const floorNames = computed(() =>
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

const buildingOptions = computed(() => [
  ...(props.allowAll ? [{ value: '', label: '全部楼栋' }] : []),
  ...buildingNames.value.map((name) => ({ value: name, label: name })),
])

const floorOptions = computed(() => [
  ...(props.allowAll ? [{ value: '', label: '全部楼层' }] : []),
  ...floorNames.value.map((name) => ({ value: name, label: name })),
])

const roomSelectOptions = computed(() => [
  ...(props.allowAll ? [{ value: '', label: '全部教室' }] : []),
  ...roomOptions.value.map((room) => ({ value: room.id, label: room.name })),
])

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

function onBuildingSelect(value: string) {
  selectedBuilding.value = value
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

  selectedFloor.value = floorNames.value[0] ?? ''
  emitRoom(roomOptions.value[0]?.id ?? '')
}

function onFloorSelect(value: string) {
  selectedFloor.value = value

  if (props.allowAll || !selectedFloor.value) {
    emitRoom('')
    return
  }

  emitRoom(roomOptions.value[0]?.id ?? '')
}
</script>

<template>
  <div class="room-cascader" :class="{ 'is-stacked': stacked }" role="group" aria-label="教室选择">
    <SelectField :model-value="selectedBuilding" :options="buildingOptions" label="楼栋"
      :placeholder="allowAll ? '全部楼栋' : '选择楼栋'" @update:model-value="onBuildingSelect" />
    <SelectField :model-value="selectedFloor" :options="floorOptions" label="楼层"
      :placeholder="allowAll ? '全部楼层' : '选择楼层'" :disabled="!selectedBuilding"
      @update:model-value="onFloorSelect" />
    <SelectField v-if="selectRoom" class="room-cascader-room" :model-value="modelValue"
      :options="roomSelectOptions" label="教室"
      :placeholder="allowAll ? '全部教室' : '选择教室'" :disabled="!selectedFloor" @update:model-value="emitRoom" />
  </div>
</template>
