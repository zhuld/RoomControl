<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import { request } from '../../api'
import { useAsyncAction } from '../../lib/action'
import { useConfirm } from '../../lib/confirm'
import {
  MAX_AUTO_FLOORS,
  MAX_LOCATION_NAME_LENGTH,
  // BuildingOption 类型：限定Building Option可用的数据形状或取值。
  type BuildingOption,
  // FloorOption 类型：限定Floor Option可用的数据形状或取值。
  type FloorOption,
  // Room 类型：限定Room可用的数据形状或取值。
  type Room,
} from '../../types'
import EmptyState from '../ui/EmptyState.vue'
import UiIcon from '../ui/UiIcon.vue'
import ContextMenu from '../ui/ContextMenu.vue'
import { menuSeparator, type MenuItem } from '../../lib/menu.ts'
import { copyTextNotice } from '../../lib/clipboard.ts'

// props 常量：保存props的当前状态或计算值。
const props = defineProps<{
  // buildings 字段：存放buildings对应的状态、配置或业务数据。
  buildings: BuildingOption[]
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // reloadBuildings 字段：存放reload Buildings对应的状态、配置或业务数据。
  reloadBuildings: () => Promise<void>
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // roomsChanged 字段：存放rooms Changed对应的状态、配置或业务数据。
  roomsChanged: []
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
}>()

// busy、run 常量：分别保存解构或声明所得的字段或状态。
const { busy, run } = useAsyncAction((payload) => emit('notify', payload))
// confirmAction 常量：保存confirm Action的当前状态或计算值。
const confirmAction = useConfirm({ actionLabel: '确认删除', tone: 'danger' })

// buildingForm 常量：保存building Form的当前状态或计算值。
const buildingForm = reactive({ name: '', floorCount: 0 })
// editingBuildingId 常量：保存关联对象的唯一标识。
const editingBuildingId = ref('')
// buildingEditName 常量：保存building Edit Name的响应式界面状态。
const buildingEditName = ref('')
// floorDrafts 常量：保存floor Drafts的当前状态或计算值。
const floorDrafts = reactive<Record<string, string>>({})
// editingFloorId 常量：保存关联对象的唯一标识。
const editingFloorId = ref('')
// floorEditName 常量：保存floor Edit Name的响应式界面状态。
const floorEditName = ref('')
// draggingBuildingId 常量：保存关联对象的唯一标识。
const draggingBuildingId = ref('')
// dragOverBuildingId 常量：保存关联对象的唯一标识。
const dragOverBuildingId = ref('')

// 新增楼栋、楼层时先本地判重，避免提交后才收到 409。
const duplicateBuildingName = computed(() => {
  // name 常量：保存name的当前状态或计算值。
  const name = buildingForm.name.trim()
  return Boolean(name) && props.buildings.some((building) => building.name === name)
})

// floorCountInvalid 常量：保存关联对象的唯一标识。
const floorCountInvalid = computed(() => {
  // count 常量：保存筛选或汇总后的数量。
  const count = Number(buildingForm.floorCount)
  return !Number.isInteger(count) || count < 0 || count > MAX_AUTO_FLOORS
})

// hasDuplicateFloor：判断输入是否满足相应条件并返回布尔结果。
function hasDuplicateFloor(building: BuildingOption) {
  // name 常量：保存name的当前状态或计算值。
  const name = (floorDrafts[building.id] ?? '').trim()
  return Boolean(name) && building.floors.some((floor) => floor.name === name)
}

// 楼栋、楼层使用名称快照与教室关联；删除前按名称统计教室，避免误删仍被引用的位置。
function buildingRoomCount(building: BuildingOption) {
  return props.rooms.filter((room) => room.building === building.name).length
}

// floorRoomCount：处理与floor Room Count相关的输入并更新或返回调用方所需状态。
function floorRoomCount(building: BuildingOption, floor: FloorOption) {
  return props.rooms.filter((room) => room.building === building.name && room.floor === floor.name).length
}

// createBuilding：创建或添加相应数据并返回结果。
async function createBuilding() {
  // name 常量：保存name的当前状态或计算值。
  const name = buildingForm.name.trim()
  if (!name) return
  if (duplicateBuildingName.value) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `楼栋「${name}」已存在，请使用其他名称。`, isError: true })
    return
  }
  if (floorCountInvalid.value) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `楼层数需为 0–${MAX_AUTO_FLOORS} 的整数。`, isError: true })
    return
  }

  // floorCount 常量：保存筛选或汇总后的数量。
  const floorCount = Number(buildingForm.floorCount)
  await run(async () => {
    await request('/api/buildings', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ name, floorCount }),
    })
    buildingForm.name = ''
    buildingForm.floorCount = 0
    await props.reloadBuildings()
  }, floorCount > 0
    ? `楼栋「${name}」已添加，并自动创建 ${floorCount} 个楼层`
    : `楼栋「${name}」已添加`)
}

// startEditBuilding：处理与start Edit Building相关的输入并更新或返回调用方所需状态。
function startEditBuilding(building: BuildingOption) {
  editingBuildingId.value = building.id
  buildingEditName.value = building.name
}

// copyValue：处理与copy Value相关的输入并更新或返回调用方所需状态。
async function copyValue(value: string, label: string) {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('notify', await copyTextNotice(value, label))
}
// buildingMenuItems：处理与building Menu Items相关的输入并更新或返回调用方所需状态。
function buildingMenuItems(building: BuildingOption): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'rename',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '重命名',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'edit',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => startEditBuilding(building),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copyName',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制楼栋名称',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(building.name, '楼栋名称'),
    },
    menuSeparator('sep-delete'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'delete',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '删除',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'x',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => deleteBuilding(building),
    },
  ]
}

// saveBuilding：处理与save Building相关的输入并更新或返回调用方所需状态。
async function saveBuilding(building: BuildingOption) {
  await run(async () => {
    await request(`/api/buildings/${building.id}`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ name: buildingEditName.value }),
    })
    editingBuildingId.value = ''
    await props.reloadBuildings()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `楼栋「${building.name}」已重命名`)
}

// deleteBuilding：移除相应数据或状态。
async function deleteBuilding(building: BuildingOption) {
  // 楼栋下仍有教室时不允许删除；提示原因并禁用确认，后端也会做同样校验。
  const roomCount = buildingRoomCount(building)
  // confirmed 常量：保存confirmed的当前状态或计算值。
  const confirmed = await confirmAction(
    roomCount > 0
      ? `楼栋「${building.name}」下仍有 ${roomCount} 间教室，无法删除。请先在「教室」中调整这些教室的所在楼栋。`
      : `删除楼栋「${building.name}」及其 ${building.floors.length} 个楼层？`,
    { confirmDisabled: roomCount > 0 },
  )
  if (!confirmed) return
  await run(async () => {
    await request(`/api/buildings/${building.id}`, { method: 'DELETE' })
    await props.reloadBuildings()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `楼栋「${building.name}」已删除`)
}

// startBuildingDrag：处理与start Building Drag相关的输入并更新或返回调用方所需状态。
function startBuildingDrag(buildingId: string) {
  draggingBuildingId.value = buildingId
}

// endBuildingDrag：处理与end Building Drag相关的输入并更新或返回调用方所需状态。
function endBuildingDrag() {
  draggingBuildingId.value = ''
  dragOverBuildingId.value = ''
}

// dropBuilding：处理与drop Building相关的输入并更新或返回调用方所需状态。
async function dropBuilding(targetBuildingId: string) {
  // sourceId 常量：保存关联对象的唯一标识。
  const sourceId = draggingBuildingId.value
  if (!sourceId || sourceId === targetBuildingId) {
    // endBuildingDrag 方法：执行该对象的end Building Drag操作并更新或返回所需状态。
    endBuildingDrag()
    return
  }

  // orderedIds 常量：保存关联对象标识的集合。
  const orderedIds = props.buildings.map((item) => item.id)
  // sourceIndex 常量：保存source Index的当前状态或计算值。
  const sourceIndex = orderedIds.indexOf(sourceId)
  // targetIndex 常量：保存target Index的当前状态或计算值。
  const targetIndex = orderedIds.indexOf(targetBuildingId)
  if (sourceIndex < 0 || targetIndex < 0) {
    // endBuildingDrag 方法：执行该对象的end Building Drag操作并更新或返回所需状态。
    endBuildingDrag()
    return
  }
  orderedIds.splice(sourceIndex, 1)
  orderedIds.splice(targetIndex, 0, sourceId)

  await run(async () => {
    await request('/api/buildings/order', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ buildingIds: orderedIds }),
    })
    await props.reloadBuildings()
  }, `楼栋顺序已调整`)
  // endBuildingDrag 方法：执行该对象的end Building Drag操作并更新或返回所需状态。
  endBuildingDrag()
}

// createFloor：创建或添加相应数据并返回结果。
async function createFloor(building: BuildingOption) {
  // name 常量：保存name的当前状态或计算值。
  const name = (floorDrafts[building.id] ?? '').trim()
  if (!name) return
  if (hasDuplicateFloor(building)) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `楼层「${name}」已存在，请使用其他名称。`, isError: true })
    return
  }
  await run(async () => {
    await request(`/api/buildings/${building.id}/floors`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ name }),
    })
    floorDrafts[building.id] = ''
    await props.reloadBuildings()
  }, `楼层「${name}」已添加`)
}

// startEditFloor：处理与start Edit Floor相关的输入并更新或返回调用方所需状态。
function startEditFloor(floor: FloorOption) {
  editingFloorId.value = floor.id
  floorEditName.value = floor.name
}

// saveFloor：处理与save Floor相关的输入并更新或返回调用方所需状态。
async function saveFloor(floor: FloorOption) {
  await run(async () => {
    await request(`/api/floors/${floor.id}`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ name: floorEditName.value }),
    })
    editingFloorId.value = ''
    await props.reloadBuildings()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `楼层「${floor.name}」已重命名`)
}

// deleteFloor：移除相应数据或状态。
async function deleteFloor(building: BuildingOption, floor: FloorOption) {
  // roomCount 常量：保存筛选或汇总后的数量。
  const roomCount = floorRoomCount(building, floor)
  // confirmed 常量：保存confirmed的当前状态或计算值。
  const confirmed = await confirmAction(
    roomCount > 0
      ? `楼层「${building.name} · ${floor.name}」下仍有 ${roomCount} 间教室，无法删除。请先在「教室」中调整这些教室的所在楼层。`
      : `删除「${building.name} · ${floor.name}」？`,
    { confirmDisabled: roomCount > 0 },
  )
  if (!confirmed) return
  await run(async () => {
    await request(`/api/floors/${floor.id}`, { method: 'DELETE' })
    await props.reloadBuildings()
  }, `楼层「${floor.name}」已删除`)
}
</script>

<template>
  <div class="panel-body">
    <form class="location-add" @submit.prevent="createBuilding">
      <input name="buildingName" v-model="buildingForm.name" class="input" placeholder="新增楼栋，如：A 栋"
        :maxlength="MAX_LOCATION_NAME_LENGTH" required />
      <label class="floor-count-field" title="添加楼栋时自动创建楼层，沿用站点现有命名；0 表示稍后手动添加">
        楼层数
        <input name="buildingFloorCount" v-model.number="buildingForm.floorCount" class="input floor-count-input"
          type="number" min="0" :max="MAX_AUTO_FLOORS" step="1" aria-label="自动创建的楼层数" />
      </label>
      <button class="btn btn-primary"
        :disabled="buildingForm.name.length === 0 || busy || duplicateBuildingName || floorCountInvalid">
        添加楼栋
      </button>
      <span v-if="duplicateBuildingName" class="form-note is-error">已存在同名楼栋，请换一个名称</span>
      <span v-else-if="floorCountInvalid" class="form-note is-error">楼层数需为 0–{{ MAX_AUTO_FLOORS }} 的整数</span>
    </form>

    <div v-if="buildings.length" class="location-list">
      <ContextMenu v-for="building in buildings" :key="building.id" :items="buildingMenuItems(building)" label="楼栋操作">
        <article :key="building.id" class="location-card"
          :class="{ 'is-building-dragging': draggingBuildingId === building.id, 'is-building-drag-over': dragOverBuildingId === building.id }"
          draggable="true" @dragstart="startBuildingDrag(building.id)" @dragend="endBuildingDrag"
          @dragover.prevent="dragOverBuildingId = building.id" @dragleave="dragOverBuildingId = ''"
          @drop.prevent="dropBuilding(building.id)">
          <header class="location-head">
            <template v-if="editingBuildingId === building.id">
              <input name="buildingEditName" v-model="buildingEditName" class="input location-name-input"
                :maxlength="MAX_LOCATION_NAME_LENGTH" required />
              <button class="btn btn-primary btn-sm" :disabled="busy" @click="saveBuilding(building)">保存</button>
              <button class="btn btn-quiet btn-sm" @click="editingBuildingId = ''">取消</button>
            </template>
            <template v-else>
              <UiIcon name="drag" :size="14" />
              <strong>{{ building.name }}</strong>
              <span class="location-count">{{ building.floors.length }} 层</span>
              <div class="location-actions">
                <button class="btn btn-quiet btn-sm" @click="startEditBuilding(building)">重命名</button>
                <button class="btn btn-danger-quiet btn-sm" @click="deleteBuilding(building)">删除</button>
              </div>
            </template>
          </header>

          <div class="floor-list">
            <div v-for="floor in building.floors" :key="floor.id" class="floor-chip">
              <template v-if="editingFloorId === floor.id">
                <input name="floorEditName" v-model="floorEditName" class="input floor-chip-input"
                  :maxlength="MAX_LOCATION_NAME_LENGTH" required />
                <button class="btn btn-primary btn-sm" :disabled="busy" @click="saveFloor(floor)">保存</button>
                <button class="btn btn-quiet btn-sm" @click="editingFloorId = ''">取消</button>
              </template>
              <template v-else>
                <span>{{ floor.name }}</span>
                <button type="button" class="chip-action" title="重命名楼层" @click="startEditFloor(floor)">
                  <UiIcon name="edit" :size="12" />
                </button>
                <button type="button" class="chip-action is-danger" title="删除楼层" @click="deleteFloor(building, floor)">
                  <UiIcon name="x" :size="12" />
                </button>
              </template>
            </div>
            <form class="floor-add" @submit.prevent="createFloor(building)">
              <input name="floorDraft" v-model="floorDrafts[building.id]" class="input" placeholder="新增楼层，如：5F"
                :maxlength="MAX_LOCATION_NAME_LENGTH" />
              <button class="btn btn-outline btn-sm"
                :disabled="busy || !floorDrafts[building.id] || hasDuplicateFloor(building)">添加</button>
            </form>
            <p v-if="hasDuplicateFloor(building)" class="form-note is-error floor-add-error">已存在同名楼层，请换一个名称</p>
          </div>
        </article>
      </ContextMenu>
    </div>
    <EmptyState v-else icon="room" title="尚未配置楼栋" description="添加楼栋后即可为其添加楼层，之后创建教室时选择。" />
  </div>
</template>
