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
  // BuildingOption 类型：限定Building Option可用的数据形状或取值。
  type BuildingOption,
  // FloorOption 类型：限定Floor Option可用的数据形状或取值。
  type FloorOption,
  // Room 类型：限定Room可用的数据形状或取值。
  type Room,
  // SettingsSection 类型：限定Settings Section可用的数据形状或取值。
  type SettingsSection,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'

// props 常量：保存props的当前状态或计算值。
const props = defineProps<{
  // buildings 字段：存放buildings对应的状态、配置或业务数据。
  buildings: BuildingOption[]
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // canManage 字段：表示对应条件是否成立或功能是否启用。
  canManage: boolean
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // roomsChanged 字段：存放rooms Changed对应的状态、配置或业务数据。
  roomsChanged: []
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
  // navigate 字段：存放navigate对应的状态、配置或业务数据。
  navigate: [section: SettingsSection, roomId?: string]
}>()

// busy、run 常量：分别保存解构或声明所得的字段或状态。
const { busy, run } = useAsyncAction((payload) => emit('notify', payload))
// confirmAction 常量：保存confirm Action的当前状态或计算值。
const confirmAction = useConfirm({ actionLabel: '确认删除', tone: 'danger' })

// roomForm 常量：保存room Form的当前状态或计算值。
const roomForm = reactive({ name: '', building: '', floor: '' })
// editingRoomId 常量：保存关联对象的唯一标识。
const editingRoomId = ref('')
// roomEdit 常量：保存room Edit的当前状态或计算值。
const roomEdit = reactive({ name: '', building: '', floor: '', version: 0 })

// sortedRooms 常量：保存待展示或处理的对象集合。
const sortedRooms = computed(() => sortRoomsByLocation(props.rooms))

// duplicateRoomName 常量：根据依赖状态实时派生duplicate Room Name。
const duplicateRoomName = computed(() => {
  // name 常量：保存name的当前状态或计算值。
  const name = roomForm.name.trim()
  return Boolean(name) && props.rooms.some((room) =>
    room.name === name && room.building === roomForm.building && room.floor === roomForm.floor)
})

// duplicateRoomEditName 常量：根据依赖状态实时派生duplicate Room Edit Name。
const duplicateRoomEditName = computed(() => {
  // name 常量：保存name的当前状态或计算值。
  const name = roomEdit.name.trim()
  return Boolean(name) && props.rooms.some((room) =>
    room.id !== editingRoomId.value &&
    room.name === name && room.building === roomEdit.building && room.floor === roomEdit.floor)
})

// floorOptionsFor：处理与floor Options For相关的输入并更新或返回调用方所需状态。
function floorOptionsFor(buildingName: string): FloorOption[] {
  return props.buildings.find((building) => building.name === buildingName)?.floors ?? []
}

// createFloorOptions 常量：保存界面选项及展示元数据。
const createFloorOptions = computed(() => floorOptionsFor(roomForm.building))
// editFloorOptions 常量：保存界面选项及展示元数据。
const editFloorOptions = computed(() => floorOptionsFor(roomEdit.building))

// buildingSelectOptions 常量：保存界面选项及展示元数据。
const buildingSelectOptions = computed(() =>
  props.buildings.map((building) => ({ value: building.name, label: building.name })),
)
// createFloorSelectOptions 常量：保存界面选项及展示元数据。
const createFloorSelectOptions = computed(() =>
  createFloorOptions.value.map((floor) => ({ value: floor.name, label: floor.name })),
)
// editFloorSelectOptions 常量：保存界面选项及展示元数据。
const editFloorSelectOptions = computed(() =>
  editFloorOptions.value.map((floor) => ({ value: floor.name, label: floor.name })),
)

// ensureFormFloor：校验并修正选择范围，确保仍只包含有效对象。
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
    // ensureFormFloor 方法：执行该对象的ensure Form Floor操作并更新或返回所需状态。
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

// createRoom：创建或添加相应数据并返回结果。
async function createRoom() {
  // name 常量：保存name的当前状态或计算值。
  const name = roomForm.name.trim()
  if (!name) return
  if (duplicateRoomName.value) {
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `「${roomForm.building} · ${roomForm.floor}」已存在教室「${name}」，请使用其他名称。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: true,
    })
    return
  }
  await run(async () => {
    await request('/api/rooms', { method: 'POST', body: JSON.stringify(roomForm) })
    roomForm.name = ''
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `教室「${name}」已创建`)
}

// copyValue：处理与copy Value相关的输入并更新或返回调用方所需状态。
async function copyValue(value: string, label: string) {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('notify', await copyTextNotice(value, label))
}

// roomMenuItems：处理与room Menu Items相关的输入并更新或返回调用方所需状态。
function roomMenuItems(room: Room): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'edit',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '编辑教室',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'edit',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !props.canManage,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => startEditRoom(room),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'device',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: room.controller ? '配置教室设备' : '接入中控',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'connection',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !props.canManage,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => emit('navigate', 'controllers', room.id),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制完整位置',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(roomLocationLabel(room, ' / '), '教室位置'),
    },
    menuSeparator('sep-delete'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'delete',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '删除教室',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'x',
      // danger 字段：存放danger对应的状态、配置或业务数据。
      danger: true,
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !props.canManage,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void deleteRoom(room),
    },
  ]
}

// startEditRoom：处理与start Edit Room相关的输入并更新或返回调用方所需状态。
function startEditRoom(room: Room) {
  editingRoomId.value = room.id
  roomEdit.name = room.name
  roomEdit.building = room.building
  roomEdit.floor = room.floor
  roomEdit.version = room.version
}

// saveRoom：处理与save Room相关的输入并更新或返回调用方所需状态。
async function saveRoom(room: Room) {
  if (duplicateRoomEditName.value) {
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `「${roomEdit.building} · ${roomEdit.floor}」已存在教室「${roomEdit.name.trim()}」，请使用其他名称。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: true,
    })
    return
  }
  await run(async () => {
    await request(`/api/rooms/${room.id}`, { method: 'PUT', body: JSON.stringify(roomEdit) })
    editingRoomId.value = ''
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `教室「${room.name}」信息已更新`)
}

// deleteRoom：移除相应数据或状态。
async function deleteRoom(room: Room) {
  if (!(await confirmAction(`删除教室「${room.name}」及其中控、控制点？关联的定时任务会一并删除。`))) return
  await run(async () => {
    await request(`/api/rooms/${room.id}?version=${room.version}`, { method: 'DELETE' })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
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
        <button class="btn btn-primary" :disabled="roomForm.name.length === 0 || busy || !createFloorOptions.length || duplicateRoomName"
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
