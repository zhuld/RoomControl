<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { buildingOf, collator, floorOf, sortBuildingNames } from '../../lib/rooms'
import type { Room } from '../../types'
import SelectField from './SelectField.vue'

// 统一的教室选择方式：楼栋 → 楼层 → 教室三级联动。
// allowAll 在各层追加「全部」空值选项；stacked 改为纵向排列；selectRoom 为 true 时额外渲染教室下拉。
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

// 当前选择的楼栋/楼层名称，由外部 roomId 与用户逐级选择共同维护。
const selectedBuilding = ref('')
const selectedFloor = ref('')

// 楼栋列表按站点排序；楼层只列出当前楼栋下存在的楼层并按本地化顺序排序。
const buildingNames = computed(() => sortBuildingNames(props.rooms))

const floorNames = computed(() =>
  selectedBuilding.value
    ? [...new Set(props.rooms.filter((room) => buildingOf(room) === selectedBuilding.value).map(floorOf))].sort(
      collator.compare,
    )
    : [],
)

// 只有楼栋和楼层都已确定时才列出对应教室，并按教室名称排序。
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

// 根据外部 modelValue 反推所属楼栋与楼层；允许「全部」且值为空时保留当前筛选层级。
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

// 外部选中教室或教室列表变化时同步层级，首次挂载即执行。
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

// 回写选中的教室 ID，并在同一事件中广播当前楼栋/楼层，供父级联动筛选。
function emitRoom(roomId: string) {
  emit('update:modelValue', roomId)
  emitLevels()
}

// 切换楼栋时清空楼层：非全部模式自动选首个可用楼层与教室；全部模式先清空教室筛选。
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

// 切换楼层后：全部模式或空楼层回写空教室，否则自动选中该层第一间教室。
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
