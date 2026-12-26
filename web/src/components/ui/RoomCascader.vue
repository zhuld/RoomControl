<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { buildingOf, collator, floorOf, sortBuildingNames } from '../../lib/rooms'
import type { Room } from '../../types'
import SelectField from './SelectField.vue'

// 统一的教室选择方式：楼栋 → 楼层 → 教室三级联动。
const props = withDefaults(
  defineProps<{
    // rooms 字段：存放供界面展示或处理的集合。
    rooms: Room[]
    // modelValue 字段：存放model Value对应的状态、配置或业务数据。
    modelValue: string
    // allowAll 字段：存放allow All对应的状态、配置或业务数据。
    allowAll?: boolean
    // stacked 字段：存放stacked对应的状态、配置或业务数据。
    stacked?: boolean
    // selectRoom 字段：存放select Room对应的状态、配置或业务数据。
    selectRoom?: boolean
  }>(),
  { allowAll: false, stacked: false, selectRoom: false },
)

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  'update:modelValue': [roomId: string]
  'levels-change': [levels: { building: string; floor: string }]
}>()

// selectedBuilding 常量：保存当前选中项或应用状态。
const selectedBuilding = ref('')
// selectedFloor 常量：保存当前选中项或应用状态。
const selectedFloor = ref('')

// buildingNames 常量：保存待展示或处理的对象集合。
const buildingNames = computed(() => sortBuildingNames(props.rooms))

// floorNames 常量：保存待展示或处理的对象集合。
const floorNames = computed(() =>
  selectedBuilding.value
    ? [...new Set(props.rooms.filter((room) => buildingOf(room) === selectedBuilding.value).map(floorOf))].sort(
      collator.compare,
    )
    : [],
)

// roomOptions 常量：保存界面选项及展示元数据。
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

// buildingOptions 常量：保存界面选项及展示元数据。
const buildingOptions = computed(() => [
  ...(props.allowAll ? [{ value: '', label: '全部楼栋' }] : []),
  ...buildingNames.value.map((name) => ({ value: name, label: name })),
])

// floorOptions 常量：保存界面选项及展示元数据。
const floorOptions = computed(() => [
  ...(props.allowAll ? [{ value: '', label: '全部楼层' }] : []),
  ...floorNames.value.map((name) => ({ value: name, label: name })),
])

// roomSelectOptions 常量：保存界面选项及展示元数据。
const roomSelectOptions = computed(() => [
  ...(props.allowAll ? [{ value: '', label: '全部教室' }] : []),
  ...roomOptions.value.map((room) => ({ value: room.id, label: room.name })),
])

// syncFromValue：同步相关状态与外部数据并修正偏差。
function syncFromValue() {
  if (!props.modelValue) {
    // 允许「全部」时保留用户已经选择的楼栋/楼层，便于继续筛选。
    if (props.allowAll) return
    selectedBuilding.value = ''
    selectedFloor.value = ''
    return
  }

  // room 常量：保存room的当前状态或计算值。
  const room = props.rooms.find((item) => item.id === props.modelValue)
  if (!room) return
  selectedBuilding.value = buildingOf(room)
  selectedFloor.value = floorOf(room)
}

// watch 方法：执行该对象的watch操作并更新或返回所需状态。
watch(() => props.modelValue, syncFromValue, { immediate: true })
watch(
  () => props.rooms,
  () => {
    if (props.modelValue) syncFromValue()
  },
  { immediate: true },
)

// emitLevels：处理与emit Levels相关的输入并更新或返回调用方所需状态。
function emitLevels() {
  emit('levels-change', {
    // building 字段：存放building对应的状态、配置或业务数据。
    building: selectedBuilding.value,
    // floor 字段：存放floor对应的状态、配置或业务数据。
    floor: selectedFloor.value,
  })
}

// emitRoom：处理与emit Room相关的输入并更新或返回调用方所需状态。
function emitRoom(roomId: string) {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('update:modelValue', roomId)
  // emitLevels 方法：执行该对象的emit Levels操作并更新或返回所需状态。
  emitLevels()
}

// onBuildingSelect：响应对应事件并同步应用状态。
function onBuildingSelect(value: string) {
  selectedBuilding.value = value
  selectedFloor.value = ''

  if (!selectedBuilding.value) {
    // emitRoom 方法：执行该对象的emit Room操作并更新或返回所需状态。
    emitRoom('')
    return
  }

  if (props.allowAll) {
    // 楼栋/楼层变化先扩大筛选范围，用户选择具体教室后再收敛。
    emitRoom('')
    return
  }

  selectedFloor.value = floorNames.value[0] ?? ''
  // emitRoom 方法：执行该对象的emit Room操作并更新或返回所需状态。
  emitRoom(roomOptions.value[0]?.id ?? '')
}

// onFloorSelect：响应对应事件并同步应用状态。
function onFloorSelect(value: string) {
  selectedFloor.value = value

  if (props.allowAll || !selectedFloor.value) {
    // emitRoom 方法：执行该对象的emit Room操作并更新或返回所需状态。
    emitRoom('')
    return
  }

  // emitRoom 方法：执行该对象的emit Room操作并更新或返回所需状态。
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
