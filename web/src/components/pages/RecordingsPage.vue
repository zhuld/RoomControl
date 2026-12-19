<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { useConfirm } from '../../lib/confirm'
import { formatDateTime, localDayBounds } from '../../lib/format'
import { buildingOf, floorOf } from '../../lib/rooms'
import { showToast } from '../../lib/toast'
import type { CameraRecordingListItem, CurrentUser, Room } from '../../types'
import DateField from '../ui/DateField.vue'
import RoomCascader from '../ui/RoomCascader.vue'
import UiIcon from '../ui/UiIcon.vue'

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
const selectedRoom = computed(() => props.rooms.find((room) => room.id === filterRoomId.value))
const filterLabel = computed(() => [
  filterBuilding.value || '全部楼栋',
  filterFloor.value || '全部楼层',
  selectedRoom.value?.name || '全部教室',
].join(' · '))
const items = ref<CameraRecordingListItem[] | null>(null)
const loading = ref(false)
const errorMessage = ref('')
const deletingId = ref('')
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

async function deleteRecording(item: CameraRecordingListItem) {
  const { recording } = item
  if (props.currentUser?.role !== 'admin' || deletingId.value) return
  if (!(await confirmDelete(`删除「${item.roomName}」于 ${formatDateTime(recording.startedAtUtc)} 开始的录像及其所有片段？此操作无法撤销。`))) return
  if (props.currentUser?.role !== 'admin') return
  deletingId.value = recording.id
  try {
    await request(`/api/rooms/${item.roomId}/camera/recordings/${recording.id}`, { method: 'DELETE' })
    showToast(`${item.roomName}：录像已删除。`, false)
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
</script>

<template>
  <section v-if="allowed" class="recordings-page" aria-label="视频录像">
    <header class="recordings-heading">
      <div>
        <h1>视频录像</h1>
        <p>按位置和日期查看、下载已保存的录像片段。</p>
      </div>
      <button type="button" class="btn btn-outline btn-sm" :disabled="loading" @click="loadRecordings">
        <UiIcon name="refresh" :size="15" /> 刷新
      </button>
    </header>

    <section class="panel recordings-content" aria-label="教室录像列表">
      <div class="recordings-filter">
        <div>
          <strong>选择教室</strong>
          <p>选择楼栋、楼层或教室，也可查看全部录像。</p>
        </div>
        <div class="recordings-date-filter">
          <strong>录像日期</strong>
          <DateField v-model="filterDate" label="录像日期" placeholder="全部日期" />
          <button v-if="filterDate" type="button" class="btn btn-quiet btn-sm" @click="filterDate = ''">清除日期</button>
        </div>
        <RoomCascader :rooms="rooms" :model-value="filterRoomId" allow-all select-room @update:model-value="selectRoom"
          @levels-change="selectLevels" />
      </div>



      <div class="recordings-list-heading">
        <div>
          <span class="recordings-label">录像记录</span>
          <strong>{{ filterLabel }}</strong>
        </div>
        <span v-if="items">{{ items.length }} 条记录</span>
      </div>

      <p v-if="loading" class="recordings-message" role="status">正在加载录像…</p>
      <div v-else-if="errorMessage" class="recordings-message" role="alert">
        <p>无法加载录像：{{ errorMessage }}</p>
        <button type="button" class="btn btn-outline btn-sm" @click="loadRecordings">重试</button>
      </div>
      <p v-else-if="!items?.length" class="recordings-message">当前筛选范围暂无录像。</p>
      <div v-else class="recordings-list">
        <article v-for="item in items" :key="item.recording.id" class="recording-entry">
          <div class="recording-entry-main">
            <div class="recording-mark" aria-hidden="true">
              <UiIcon name="video" :size="20" />
            </div>
            <div class="recording-details">
              <div class="recording-title">
                <strong>{{ formatDateTime(item.recording.startedAtUtc) }}</strong>
                <span class="recording-status" :class="{ 'is-live': item.recording.status === 'Recording' }">
                  {{ statusLabel(item.recording.status) }}
                </span>
              </div>
              <span>{{ item.building || '未分配楼栋' }} · {{ item.floor || '未分配楼层' }} · {{ item.roomName }}</span>
              <p>{{ item.recording.endedAtUtc ? `结束于 ${formatDateTime(item.recording.endedAtUtc)}` : '尚未结束' }}
                <span aria-hidden="true"> · </span>{{ formatSize(item.recording.sizeBytes) }}
                <span aria-hidden="true"> · </span>{{ item.recording.actor }}
              </p>
            </div>
            <button v-if="currentUser?.role === 'admin' && item.recording.status !== 'Recording'" type="button"
              class="btn btn-outline btn-sm" :disabled="!!deletingId" @click="deleteRecording(item)">
              删除
            </button>
          </div>
          <ul v-if="item.recording.segments.length" class="recording-segments">
            <li v-for="segment in item.recording.segments" :key="segment.id">
              <span :title="fileName(segment.fileName)">{{ fileName(segment.fileName) }}</span>
              <span>{{ formatSize(segment.sizeBytes) }}</span>
              <a class="recording-download"
                :href="`/api/rooms/${item.roomId}/camera/recordings/${item.recording.id}/${segment.id}`">
                下载
              </a>
            </li>
          </ul>
          <p v-else class="recording-no-segments">
            {{ item.recording.status === 'Recording' ? '停止录像后可下载片段。' : '此记录没有可下载的片段。' }}
          </p>
        </article>
      </div>
    </section>
  </section>
</template>

<style scoped src="./RecordingsPage.css"></style>
