<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { request } from '../../api'
import { useAsyncAction } from '../../lib/action'
import { copyTextNotice } from '../../lib/clipboard'
import { useConfirm } from '../../lib/confirm'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import {
  buildingOf,
  floorOf,
  roomLocationLabel,
  roomStatusLabel,
  roomStatusTone,
  sortRoomsByLocation,
} from '../../lib/rooms'
import {
  MAX_NAME_LENGTH,
  type BuildingOption,
  type FloorOption,
  type Room,
  type SettingsSection,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'

// buildings 提供楼栋/楼层下拉选项；rooms 为当前教室列表；canManage 控制非管理员是否有增删改权限。
const props = defineProps<{
  buildings: BuildingOption[]
  rooms: Room[]
  canManage: boolean
}>()

const emit = defineEmits<{
  roomsChanged: []
  notify: [payload: { message: string; isError: boolean }]
  navigate: [section: SettingsSection, roomId?: string]
}>()

// busy/run 统一处理请求期间禁用按钮与成功/失败通知；删除操作走全局危险确认框。
const { busy, run } = useAsyncAction((payload) => emit('notify', payload))
const confirmAction = useConfirm({ actionLabel: '确认删除', tone: 'danger' })

// roomForm 用于顶部「添加教室」；editingRoomId 非空时对应行内展开编辑表单 roomEdit，
// roomEdit.version 随更新请求提交以做乐观并发校验。
const roomForm = reactive({ name: '', building: '', floor: '' })
const editingRoomId = ref('')
const roomEdit = reactive({ name: '', building: '', floor: '', version: 0 })

// 按楼栋、楼层、教室名称排序后展示。
const sortedRooms = computed(() => sortRoomsByLocation(props.rooms))

// 新建/编辑都要求同一「楼栋 + 楼层」下教室名称唯一；编辑时排除当前教室自身。
const duplicateRoomName = computed(() => {
  const name = roomForm.name.trim()
  return Boolean(name) && props.rooms.some((room) =>
    room.name === name && room.building === roomForm.building && room.floor === roomForm.floor)
})

const duplicateRoomEditName = computed(() => {
  const name = roomEdit.name.trim()
  return Boolean(name) && props.rooms.some((room) =>
    room.id !== editingRoomId.value &&
    room.name === name && room.building === roomEdit.building && room.floor === roomEdit.floor)
})

// 根据楼栋名称取该楼栋下的楼层列表，用于表单级联下拉。
function floorOptionsFor(buildingName: string): FloorOption[] {
  return props.buildings.find((building) => building.name === buildingName)?.floors ?? []
}

const createFloorOptions = computed(() => floorOptionsFor(roomForm.building))
const editFloorOptions = computed(() => floorOptionsFor(roomEdit.building))

const buildingSelectOptions = computed(() =>
  props.buildings.map((building) => ({ value: building.name, label: building.name })),
)
const createFloorSelectOptions = computed(() =>
  createFloorOptions.value.map((floor) => ({ value: floor.name, label: floor.name })),
)
const editFloorSelectOptions = computed(() =>
  editFloorOptions.value.map((floor) => ({ value: floor.name, label: floor.name })),
)

// 楼栋变化后保留有效楼层，否则自动选择新楼栋的首个可用楼层。
function ensureFormFloor(form: { building: string; floor: string }, options: FloorOption[]) {
  // 楼栋变化后保留有效楼层，否则自动选择新楼栋的首个可用楼层。
  if (!options.some((floor) => floor.name === form.floor)) {
    form.floor = options[0]?.name ?? ''
  }
}

// 楼栋数据异步加载或增删后，保持表单中的楼栋与楼层仍然有效。
watch(
  () => props.buildings,
  (buildings) => {
    if (!buildings.some((building) => building.name === roomForm.building)) {
      roomForm.building = buildings[0]?.name ?? ''
    }
    ensureFormFloor(roomForm, createFloorOptions.value)
    if (editingRoomId.value) ensureFormFloor(roomEdit, editFloorOptions.value)
  },
  { immediate: true },
)
watch(
  () => roomForm.building,
  () => ensureFormFloor(roomForm, createFloorOptions.value),
)
watch(
  () => roomEdit.building,
  () => ensureFormFloor(roomEdit, editFloorOptions.value),
)

// 创建教室：先本地校验名称重复，成功后清空名称并通知父级刷新列表。
async function createRoom() {
  const name = roomForm.name.trim()
  if (!name) return
  if (duplicateRoomName.value) {
    emit('notify', {
      message: `「${roomForm.building} · ${roomForm.floor}」已存在教室「${name}」，请使用其他名称。`,
      isError: true,
    })
    return
  }
  await run(async () => {
    await request('/api/rooms', { method: 'POST', body: JSON.stringify(roomForm) })
    roomForm.name = ''
    emit('roomsChanged')
  }, `教室「${name}」已创建`)
}

async function copyValue(value: string, label: string) {
  emit('notify', await copyTextNotice(value, label))
}

function roomMenuItems(room: Room): MenuItem[] {
  return [
    {
      key: 'edit',
      label: '编辑教室',
      icon: 'edit',
      disabled: !props.canManage,
      onSelect: () => startEditRoom(room),
    },
    {
      key: 'device',
      label: room.controller ? '配置教室设备' : '接入中控',
      icon: 'connection',
      disabled: !props.canManage,
      onSelect: () => emit('navigate', 'controllers', room.id),
    },
    {
      key: 'copy',
      label: '复制完整位置',
      icon: 'copy',
      onSelect: () => copyValue(roomLocationLabel(room, ' / '), '教室位置'),
    },
    menuSeparator('sep-delete'),
    {
      key: 'delete',
      label: '删除教室',
      icon: 'x',
      danger: true,
      disabled: !props.canManage,
      onSelect: () => void deleteRoom(room),
    },
  ]
}

function startEditRoom(room: Room) {
  editingRoomId.value = room.id
  roomEdit.name = room.name
  roomEdit.building = room.building
  roomEdit.floor = room.floor
  roomEdit.version = room.version
}

// 保存行内编辑：提交完整楼栋/楼层/版本信息，成功后退出编辑态。
async function saveRoom(room: Room) {
  if (duplicateRoomEditName.value) {
    emit('notify', {
      message: `「${roomEdit.building} · ${roomEdit.floor}」已存在教室「${roomEdit.name.trim()}」，请使用其他名称。`,
      isError: true,
    })
    return
  }
  await run(async () => {
    await request(`/api/rooms/${room.id}`, { method: 'PUT', body: JSON.stringify(roomEdit) })
    editingRoomId.value = ''
    emit('roomsChanged')
  }, `教室「${room.name}」信息已更新`)
}

// 删除教室及其关联中控、控制点与定时任务，删除前需二次确认。
async function deleteRoom(room: Room) {
  if (!(await confirmAction(`删除教室「${room.name}」及其中控、控制点？关联的定时任务会一并删除。`))) return
  await run(async () => {
    await request(`/api/rooms/${room.id}?version=${room.version}`, { method: 'DELETE' })
    emit('roomsChanged')
  }, `教室「${room.name}」已删除`)
}
</script>

<template>
  <div class="workspace-inner">
    <div class="automation-layout">
      <div class="panel-toolbar">
        <div class="auto-toolbar-left">
          <label class="field">
            教室名称
            <input name="roomName" v-model="roomForm.name" class="input" placeholder="例如：A101"
              :maxlength="MAX_NAME_LENGTH" required />
            <span v-if="duplicateRoomName" class="form-note is-error">该楼栋楼层已存在同名教室</span>
          </label>
          <div class="field">
            楼栋
            <SelectField v-model="roomForm.building" :options="buildingSelectOptions" label="楼栋" placeholder="请先添加楼栋"
              :disabled="!buildings.length" />
          </div>
          <div class="field">
            楼层
            <SelectField v-model="roomForm.floor" :options="createFloorSelectOptions" label="楼层" placeholder="请先添加楼层"
              :disabled="!createFloorOptions.length" />
          </div>
        </div>
        <button class="btn btn-primary"
          :disabled="roomForm.name.length === 0 || busy || !createFloorOptions.length || duplicateRoomName"
          @click="createRoom">添加教室</button>
      </div>
      <span v-if="!buildings.length" class="form-note is-warning">添加教室前，请先在「楼栋与楼层」中配置楼栋和楼层。</span>
      <div v-if="sortedRooms.length">
        <div class="main-table-head room-table">
          <span>教室</span><span>楼栋 / 楼层</span><span>状态</span><span class="table-actions">操作</span>
        </div>
        <div class="table-wrap room-table-wrap">
          <template v-for="room in sortedRooms" :key="room.id">
            <div v-if="editingRoomId === room.id" class="room-row is-editing">
              <input name="roomName" v-model="roomEdit.name" class="input" :maxlength="MAX_NAME_LENGTH" required />
              <div class="room-row-split">
                <SelectField v-model="roomEdit.building" :options="buildingSelectOptions" label="楼栋"
                  :placeholder="roomEdit.building || '请选择楼栋'" />
                <SelectField v-model="roomEdit.floor" :options="editFloorSelectOptions" label="楼层"
                  :placeholder="roomEdit.floor || '请选择楼层'" />
              </div>
              <span class="text-xs" :class="duplicateRoomEditName ? 'text-error' : 'muted'">
                {{ duplicateRoomEditName ? '该楼栋楼层已存在同名教室' : '保存立即生效' }}
              </span>
              <div class="room-row-actions">
                <button class="btn btn-primary btn-sm" :disabled="busy || duplicateRoomEditName"
                  @click="saveRoom(room)">保存</button>
                <button class="btn btn-quiet btn-sm" @click="editingRoomId = ''">取消</button>
              </div>
            </div>
            <ContextMenu v-else :items="roomMenuItems(room)" :label="`教室 ${room.name} 快捷操作`">
              <div class="main-table-body room-table">
                <strong>{{ room.name }}</strong>
                <span>{{ buildingOf(room) }} · {{ floorOf(room) }}</span>
                <div>
                  <StatusPill :tone="roomStatusTone(room)" :label="roomStatusLabel(room)" dot />
                </div>
                <div class="table-actions">
                  <button class="btn btn-quiet btn-sm" @click="startEditRoom(room)">编辑</button>
                  <button class="btn btn-quiet btn-sm" @click="emit('navigate', 'controllers', room.id)">配置设备</button>
                  <button class="btn btn-danger-quiet btn-sm" @click="deleteRoom(room)">删除</button>
                </div>
              </div>
            </ContextMenu>
          </template>
        </div>
      </div>
      <EmptyState v-else icon="room" title="还没有教室" description="先配置楼栋与楼层，再创建教室。" />
    </div>
  </div>
</template>
