<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import { request } from '../../api'
import { useAsyncAction } from '../../lib/action'
import { useConfirm } from '../../lib/confirm'
import {
  MAX_AUTO_FLOORS,
  MAX_LOCATION_NAME_LENGTH,
  type BuildingOption,
  type FloorOption,
  type Room,
} from '../../types'
import EmptyState from '../ui/EmptyState.vue'
import UiIcon from '../ui/UiIcon.vue'
import ContextMenu from '../ui/ContextMenu.vue'
import { menuSeparator, type MenuItem } from '../../lib/menu.ts'
import { copyTextNotice } from '../../lib/clipboard.ts'

const props = defineProps<{
  buildings: BuildingOption[]
  rooms: Room[]
  reloadBuildings: () => Promise<void>
}>()

const emit = defineEmits<{
  roomsChanged: []
  notify: [payload: { message: string; isError: boolean }]
}>()

const { busy, run } = useAsyncAction((payload) => emit('notify', payload))
const confirmAction = useConfirm({ actionLabel: '确认删除', tone: 'danger' })

const buildingForm = reactive({ name: '', floorCount: 0 })
const editingBuildingId = ref('')
const buildingEditName = ref('')
const floorDrafts = reactive<Record<string, string>>({})
const editingFloorId = ref('')
const floorEditName = ref('')
const draggingBuildingId = ref('')
const dragOverBuildingId = ref('')

// 新增楼栋、楼层时先本地判重，避免提交后才收到 409。
const duplicateBuildingName = computed(() => {
  const name = buildingForm.name.trim()
  return Boolean(name) && props.buildings.some((building) => building.name === name)
})

const floorCountInvalid = computed(() => {
  const count = Number(buildingForm.floorCount)
  return !Number.isInteger(count) || count < 0 || count > MAX_AUTO_FLOORS
})

function hasDuplicateFloor(building: BuildingOption) {
  const name = (floorDrafts[building.id] ?? '').trim()
  return Boolean(name) && building.floors.some((floor) => floor.name === name)
}

// 楼栋、楼层使用名称快照与教室关联；删除前按名称统计教室，避免误删仍被引用的位置。
function buildingRoomCount(building: BuildingOption) {
  return props.rooms.filter((room) => room.building === building.name).length
}

function floorRoomCount(building: BuildingOption, floor: FloorOption) {
  return props.rooms.filter((room) => room.building === building.name && room.floor === floor.name).length
}

async function createBuilding() {
  const name = buildingForm.name.trim()
  if (!name) return
  if (duplicateBuildingName.value) {
    emit('notify', { message: `楼栋「${name}」已存在，请使用其他名称。`, isError: true })
    return
  }
  if (floorCountInvalid.value) {
    emit('notify', { message: `楼层数需为 0–${MAX_AUTO_FLOORS} 的整数。`, isError: true })
    return
  }

  const floorCount = Number(buildingForm.floorCount)
  await run(async () => {
    await request('/api/buildings', {
      method: 'POST',
      body: JSON.stringify({ name, floorCount }),
    })
    buildingForm.name = ''
    buildingForm.floorCount = 0
    await props.reloadBuildings()
  }, floorCount > 0
    ? `楼栋「${name}」已添加，并自动创建 ${floorCount} 个楼层`
    : `楼栋「${name}」已添加`)
}

function startEditBuilding(building: BuildingOption) {
  editingBuildingId.value = building.id
  buildingEditName.value = building.name
}

async function copyValue(value: string, label: string) {
  emit('notify', await copyTextNotice(value, label))
}
function buildingMenuItems(building: BuildingOption): MenuItem[] {
  return [
    {
      key: 'rename',
      label: '重命名',
      icon: 'edit',
      onSelect: () => startEditBuilding(building),
    },
    {
      key: 'copyName',
      label: '复制楼栋名称',
      icon: 'copy',
      onSelect: () => copyValue(building.name, '楼栋名称'),
    },
    menuSeparator('sep-delete'),
    {
      key: 'delete',
      label: '删除',
      icon: 'x',
      onSelect: () => deleteBuilding(building),
    },
  ]
}

async function saveBuilding(building: BuildingOption) {
  await run(async () => {
    await request(`/api/buildings/${building.id}`, {
      method: 'PUT',
      body: JSON.stringify({ name: buildingEditName.value }),
    })
    editingBuildingId.value = ''
    await props.reloadBuildings()
    emit('roomsChanged')
  }, `楼栋「${building.name}」已重命名`)
}

async function deleteBuilding(building: BuildingOption) {
  // 楼栋下仍有教室时不允许删除；提示原因并禁用确认，后端也会做同样校验。
  const roomCount = buildingRoomCount(building)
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
    emit('roomsChanged')
  }, `楼栋「${building.name}」已删除`)
}

function startBuildingDrag(buildingId: string) {
  draggingBuildingId.value = buildingId
}

function endBuildingDrag() {
  draggingBuildingId.value = ''
  dragOverBuildingId.value = ''
}

async function dropBuilding(targetBuildingId: string) {
  const sourceId = draggingBuildingId.value
  if (!sourceId || sourceId === targetBuildingId) {
    endBuildingDrag()
    return
  }

  const orderedIds = props.buildings.map((item) => item.id)
  const sourceIndex = orderedIds.indexOf(sourceId)
  const targetIndex = orderedIds.indexOf(targetBuildingId)
  if (sourceIndex < 0 || targetIndex < 0) {
    endBuildingDrag()
    return
  }
  orderedIds.splice(sourceIndex, 1)
  orderedIds.splice(targetIndex, 0, sourceId)

  await run(async () => {
    await request('/api/buildings/order', {
      method: 'PUT',
      body: JSON.stringify({ buildingIds: orderedIds }),
    })
    await props.reloadBuildings()
  }, `楼栋顺序已调整`)
  endBuildingDrag()
}

async function createFloor(building: BuildingOption) {
  const name = (floorDrafts[building.id] ?? '').trim()
  if (!name) return
  if (hasDuplicateFloor(building)) {
    emit('notify', { message: `楼层「${name}」已存在，请使用其他名称。`, isError: true })
    return
  }
  await run(async () => {
    await request(`/api/buildings/${building.id}/floors`, {
      method: 'POST',
      body: JSON.stringify({ name }),
    })
    floorDrafts[building.id] = ''
    await props.reloadBuildings()
  }, `楼层「${name}」已添加`)
}

function startEditFloor(floor: FloorOption) {
  editingFloorId.value = floor.id
  floorEditName.value = floor.name
}

async function saveFloor(floor: FloorOption) {
  await run(async () => {
    await request(`/api/floors/${floor.id}`, {
      method: 'PUT',
      body: JSON.stringify({ name: floorEditName.value }),
    })
    editingFloorId.value = ''
    await props.reloadBuildings()
    emit('roomsChanged')
  }, `楼层「${floor.name}」已重命名`)
}

async function deleteFloor(building: BuildingOption, floor: FloorOption) {
  const roomCount = floorRoomCount(building, floor)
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
