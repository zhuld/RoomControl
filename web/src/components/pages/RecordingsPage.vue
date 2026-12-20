<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { useConfirm } from '../../lib/confirm'
import { formatDateTime, localDayBounds } from '../../lib/format'
import { buildingOf, floorOf } from '../../lib/rooms'
import { showToast } from '../../lib/toast'
import type { CameraRecordingListItem, CameraRecordingSegment, CurrentUser, Room } from '../../types'
import DateField from '../ui/DateField.vue'
import RoomCascader from '../ui/RoomCascader.vue'
import UiIcon from '../ui/UiIcon.vue'
import { recordingRows } from './recordingRows'

const props = defineProps<{
  rooms: Room[]
  selectedRoomId: string
  currentUser: CurrentUser | null
}>()
const emit = defineEmits<{ selectRoom: [roomId: string] }>()

const allowed = computed(() => props.currentUser?.role === 'admin' || props.currentUser?.role === 'operator')
const initialRoom = props.rooms.find((room) => room.id === props.selectedRoomId)
const filterRoomId = ref(initialRoom?.id ?? '')
const filterBuilding = ref(initialRoom ? buildingOf(initialRoom) : '')
const filterFloor = ref(initialRoom ? floorOf(initialRoom) : '')
const filterDate = ref('')
const items = ref<CameraRecordingListItem[] | null>(null)
const rows = computed(() => recordingRows(items.value ?? []))
const loading = ref(false)
const errorMessage = ref('')
const deletingId = ref('')
const preview = ref<{ item: CameraRecordingListItem; segment: CameraRecordingSegment } | null>(null)
const previewDialog = ref<HTMLDialogElement | null>(null)
const previewError = ref(false)
const previewReady = ref(false)
const confirmDelete = useConfirm({ title: '删除录像', actionLabel: '确认删除', tone: 'danger' })
let requestVersion = 0
let mounted = false

async function loadRecordings() {
  const version = ++requestVersion
  items.value = null
  errorMessage.value = ''
  if (!allowed.value) {
    loading.value = false
    return
  }
  loading.value = true
  try {
    const params = new URLSearchParams()
    if (filterBuilding.value) params.set('building', filterBuilding.value)
    if (filterFloor.value) params.set('floor', filterFloor.value)
    if (filterRoomId.value) params.set('roomId', filterRoomId.value)
    if (filterDate.value) {
      const { startUtc, endUtc } = localDayBounds(filterDate.value)
      params.set('startUtc', startUtc)
      params.set('endUtc', endUtc)
    }
    const query = params.toString()
    const result = await readJson<CameraRecordingListItem[]>(`/api/camera/recordings${query ? `?${query}` : ''}`)
    if (version === requestVersion) items.value = result
  } catch (error) {
    if (version === requestVersion) errorMessage.value = toErrorMessage(error)
  } finally {
    if (version === requestVersion) loading.value = false
  }
}

watch([filterBuilding, filterFloor, filterRoomId, filterDate, allowed], () => {
  if (mounted) void loadRecordings()
})
onMounted(() => {
  mounted = true
  void loadRecordings()
})

function selectRoom(roomId: string) {
  filterRoomId.value = roomId
  if (roomId) emit('selectRoom', roomId)
}

function selectLevels(levels: { building: string; floor: string }) {
  filterBuilding.value = levels.building
  filterFloor.value = levels.floor
}

async function deleteRecording(item: CameraRecordingListItem, segment: CameraRecordingSegment | null) {
  const { recording } = item
  if (props.currentUser?.role !== 'admin' || deletingId.value) return
  const message = segment
    ? `删除「${item.roomName}」的录像文件「${fileName(segment.fileName)}」？同次录像的其他文件不会删除。此操作无法撤销。`
    : `删除「${item.roomName}」于 ${formatDateTime(recording.startedAtUtc)} 开始的空录像记录？此操作无法撤销。`
  if (!(await confirmDelete(message))) return
  if (props.currentUser?.role !== 'admin') return
  deletingId.value = segment?.id ?? recording.id
  try {
    const url = `/api/rooms/${item.roomId}/camera/recordings/${recording.id}`
    await request(segment ? `${url}/${segment.id}` : `${url}?onlyIfEmpty=true`, { method: 'DELETE' })
    showToast(`${item.roomName}：${segment ? '录像文件' : '空录像记录'}已删除。`, false)
    await loadRecordings()
  } catch (error) {
    showToast(`删除录像失败：${toErrorMessage(error)}`, true)
  } finally {
    deletingId.value = ''
  }
}

function formatSize(bytes: number) {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(1)} GB`
}

function fileName(path: string) {
  return path.split(/[\\/]/).pop() || path
}

function statusLabel(value: string) {
  if (value === 'Recording') return '录制中'
  if (value === 'Completed') return '已完成'
  if (value === 'Failed') return '录制失败'
  return value
}

async function openPreview(item: CameraRecordingListItem, segment: CameraRecordingSegment) {
  preview.value = { item, segment }
  previewError.value = false
  previewReady.value = false
  await nextTick()
  previewDialog.value?.showModal()
}

function closePreview() {
  previewDialog.value?.close()
}

function previewUrl(item: CameraRecordingListItem, segment: CameraRecordingSegment) {
  return `/api/rooms/${item.roomId}/camera/recordings/${item.recording.id}/${segment.id}?preview=true`
}
</script>

<template>
  <div v-if="allowed" class="workspace-inner recordings-workspace">
    <section class="panel recordings-content" aria-label="视频录像">
      <div class="recordings-toolbar">
        <div class="recordings-location-filter">
          <strong>选择教室</strong>
          <RoomCascader :rooms="rooms" :model-value="filterRoomId" allow-all select-room
            @update:model-value="selectRoom" @levels-change="selectLevels" />
        </div>
        <div class="recordings-toolbar-right">
          <DateField v-model="filterDate" label="录像日期" placeholder="全部日期" />
          <button v-if="filterDate" type="button" class="btn btn-quiet btn-sm" @click="filterDate = ''">清除日期</button>
          <button type="button" class="btn btn-quiet btn-sm" :disabled="loading" @click="loadRecordings">
            <UiIcon name="refresh" :size="14" />{{ loading ? '正在读取…' : '刷新' }}
          </button>
          <span v-if="items">{{ items.length }} 条记录</span>
        </div>
      </div>

      <div class="main-table-head recordings-table recordings-table-head" aria-hidden="true">
        <div>开始时间</div>
        <div>教室</div>
        <div>录像文件</div>
        <div>状态</div>
        <div>文件大小</div>
        <div>操作者</div>
        <div>操作</div>
      </div>

      <p v-if="loading" class="recordings-message" role="status">正在加载录像…</p>
      <div v-else-if="errorMessage" class="recordings-message" role="alert">
        <p>无法加载录像：{{ errorMessage }}</p>
        <button type="button" class="btn btn-outline btn-sm" @click="loadRecordings">重试</button>
      </div>
      <p v-else-if="!items?.length" class="recordings-message">当前筛选范围暂无录像。</p>
      <div v-else class="table-wrap recordings-list">
        <div class="recording-entry-main recordings-table" v-for="{ item, segment } in rows"
          :key="`${item.recording.id}:${segment?.id ?? ''}`">

          <div class="recording-cell recording-time" data-label="开始时间">
            <span class="is-strong">{{ formatDateTime(segment?.startedAtUtc ?? item.recording.startedAtUtc) }}</span>
            <span class="block text-2xs muted">
              {{ (segment ? segment.endedAtUtc : item.recording.endedAtUtc)
                ? `结束于 ${formatDateTime(segment ? segment.endedAtUtc : item.recording.endedAtUtc)}`
                : segment ? '结束时间未知' : '尚未结束' }}
            </span>
          </div>
          <div class="recording-cell recording-room" data-label="教室">
            {{ item.building || '未分配楼栋' }} · {{ item.floor || '未分配楼层' }} · {{ item.roomName }}
          </div>
          <div class="recording-cell recording-segment-name" data-label="录像文件"
            :title="segment ? fileName(segment.fileName) : undefined">
            {{ segment ? fileName(segment.fileName) : item.recording.status === 'Recording'
              ? '停止录像后可下载片段。' : '此记录没有可下载的片段。' }}
          </div>
          <div class="recording-cell" data-label="状态">
            <span class="recording-status" :class="{ 'is-live': item.recording.status === 'Recording' }">
              {{ statusLabel(item.recording.status) }}
            </span>
          </div>
          <div class="recording-cell recording-size" data-label="文件大小">{{ segment ? formatSize(segment.sizeBytes) :
            '—' }}
          </div>
          <div class="recording-cell recording-actor" data-label="操作者">{{ item.recording.actor }}</div>
          <div class="recording-cell recording-actions" data-label="操作">
            <button v-if="segment" type="button" class="btn btn-quiet btn-sm" @click="openPreview(item, segment)">
              预览
            </button>
            <a v-if="segment" class="btn btn-quiet btn-sm recording-download"
              :href="`/api/rooms/${item.roomId}/camera/recordings/${item.recording.id}/${segment.id}`">
              下载
            </a>
            <button v-if="currentUser?.role === 'admin' && item.recording.status !== 'Recording'" type="button"
              class="btn btn-danger-quiet btn-sm" :disabled="!!deletingId" @click="deleteRecording(item, segment)">
              {{ segment ? '删除文件' : '删除空记录' }}
            </button>
            <span v-else-if="!segment" class="muted">—</span>
          </div>
        </div>
      </div>
    </section>
    <dialog v-if="preview" ref="previewDialog" class="recording-preview" aria-labelledby="recording-preview-title"
      @close="preview = null">
      <header class="recording-preview-header">
        <div>
          <p>录像预览</p>
          <h2 id="recording-preview-title">{{ fileName(preview.segment.fileName) }}</h2>
          <span>{{ preview.item.roomName }} · {{ formatDateTime(preview.segment.startedAtUtc) }}</span>
        </div>
        <button type="button" class="btn btn-quiet btn-sm" aria-label="关闭预览" @click="closePreview">关闭</button>
      </header>
      <video controls preload="metadata" playsinline :src="previewUrl(preview.item, preview.segment)"
        :aria-label="`${fileName(preview.segment.fileName)} 视频预览`" @loadedmetadata="previewReady = true"
        @error="previewError = true" />
      <p v-if="previewError" class="recording-preview-error" role="alert">
        视频无法播放。你可以下载录像文件后再试。
      </p>
      <p v-else-if="!previewReady" class="recording-preview-error" role="status">
        正在读取录像，较长的视频可能需要一些时间…
      </p>
    </dialog>
  </div>
</template>
