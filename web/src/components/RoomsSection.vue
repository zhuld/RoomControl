<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { request } from '../api'
import { useAsyncAction } from '../lib/action'
import { copyText } from '../lib/clipboard'
import { useConfirmDialog } from '../lib/confirm'
import { menuSeparator, type MenuItem } from '../lib/menu'
import {
  buildingOf,
  floorOf,
  roomLocationLabel,
  roomStatusLabel,
  roomStatusTone,
  sortRoomsByLocation,
} from '../lib/rooms'
import {
  MAX_NAME_LENGTH,
  type BuildingOption,
  type FloorOption,
  type Room,
  type SettingsSection,
} from '../types'
import ConfirmDialog from './ui/ConfirmDialog.vue'
import ContextMenu from './ui/ContextMenu.vue'
import EmptyState from './ui/EmptyState.vue'
import StatusPill from './ui/StatusPill.vue'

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

const { busy, run } = useAsyncAction((payload) => emit('notify', payload))
const { confirmation, confirmAction, resolveConfirmation } = useConfirmDialog({
  actionLabel: '确认删除',
  tone: 'danger',
})

const roomForm = reactive({ name: '', building: '', floor: '' })
const editingRoomId = ref('')
const roomEdit = reactive({ name: '', building: '', floor: '' })

const sortedRooms = computed(() => sortRoomsByLocation(props.rooms))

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

function floorOptionsFor(buildingName: string): FloorOption[] {
  return props.buildings.find((building) => building.name === buildingName)?.floors ?? []
}

const createFloorOptions = computed(() => floorOptionsFor(roomForm.building))
const editFloorOptions = computed(() => floorOptionsFor(roomEdit.building))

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
  const ok = await copyText(value)
  emit('notify', {
    message: ok ? `已复制${label}。` : `无法访问剪贴板，请手动复制：${value}`,
    isError: !ok,
  })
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
}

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

async function deleteRoom(room: Room) {
  if (!(await confirmAction(`删除教室「${room.name}」及其中控、控制点？关联的自动任务会一并删除。`))) return
  await run(async () => {
    await request(`/api/rooms/${room.id}`, { method: 'DELETE' })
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
              :maxlength="MAX_NAME_LENGTH"
              required />
            <span v-if="duplicateRoomName" class="form-note is-error">该楼栋楼层已存在同名教室</span>
          </label>
          <label class="field">
            楼栋
            <select name="building" v-model="roomForm.building" class="select" :disabled="!buildings.length"
              required>
              <option v-if="!buildings.length" value="">请先添加楼栋</option>
              <option v-for="building in buildings" :key="building.id" :value="building.name">
                {{ building.name }}
              </option>
            </select>
          </label>
          <label class="field">
            楼层
            <select name="floor" v-model="roomForm.floor" class="select" :disabled="!createFloorOptions.length"
              required>
              <option v-if="!createFloorOptions.length" value="">请先添加楼层</option>
              <option v-for="floor in createFloorOptions" :key="floor.id" :value="floor.name">
                {{ floor.name }}
              </option>
            </select>
          </label>
        </div>
        <button class="btn btn-primary" :disabled="busy || !createFloorOptions.length || duplicateRoomName"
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
                <select name="building" v-model="roomEdit.building" class="select" required>
                  <option v-if="!buildings.some((building) => building.name === roomEdit.building)" disabled
                    :value="roomEdit.building">
                    {{ roomEdit.building || '请选择楼栋' }}
                  </option>
                  <option v-for="building in buildings" :key="building.id" :value="building.name">
                    {{ building.name }}
                  </option>
                </select>
                <select name="floor" v-model="roomEdit.floor" class="select" required>
                  <option v-if="!editFloorOptions.some((floor) => floor.name === roomEdit.floor)" disabled
                    :value="roomEdit.floor">
                    {{ roomEdit.floor || '请选择楼层' }}
                  </option>
                  <option v-for="floor in editFloorOptions" :key="floor.id" :value="floor.name">
                    {{ floor.name }}
                  </option>
                </select>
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
                  <button class="btn btn-danger-quiet btn-sm" @click="deleteRoom(room)">删除</button>
                </div>
              </div>
            </ContextMenu>
          </template>
        </div>
      </div>
      <EmptyState v-else icon="room" title="还没有教室" description="先配置楼栋与楼层，再创建教室。" />
    </div>

    <ConfirmDialog :open="confirmation !== null" :title="confirmation?.title ?? ''"
      :message="confirmation?.message ?? ''" :confirm-label="confirmation?.actionLabel ?? '确认'"
      :tone="confirmation?.tone ?? 'danger'" :confirm-disabled="confirmation?.confirmDisabled ?? false"
      @cancel="resolveConfirmation(false)" @confirm="resolveConfirmation(true)" />
  </div>
</template>
