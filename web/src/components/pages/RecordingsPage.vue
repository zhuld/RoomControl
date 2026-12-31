<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { useConfirm } from '../../lib/confirm'
import { formatDateTime, localDayBounds } from '../../lib/format'
import { formatMediaTime, parseMediaTime } from '../../lib/mediaTime'
import { showToast } from '../../lib/toast'
import type { CameraRecordingListItem, CameraRecordingSegment, CurrentUser, Room, TrashedRecordingSegment } from '../../types'
import DateField from '../ui/DateField.vue'
import RoomCascader from '../ui/RoomCascader.vue'
import UiIcon from '../ui/UiIcon.vue'
import { recordingRows } from './recordingRows'

// props 常量：保存props的当前状态或计算值。
const props = defineProps<{
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // currentUser 字段：存放current User对应的状态、配置或业务数据。
  currentUser: CurrentUser | null
}>()
// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // selectRoom 字段：存放select Room对应的状态、配置或业务数据。
  selectRoom: [roomId: string]
  // openRoom 字段：表示对应条件是否成立或功能是否启用。
  openRoom: [roomId: string]
}>()

// allowed 常量：根据依赖状态实时派生allowed。
const allowed = computed(() => props.currentUser?.role === 'admin' || props.currentUser?.role === 'operator')
// filterRoomId 常量：保存关联对象的唯一标识。录像页默认展示全部教室的录像。
const filterRoomId = ref('')
// filterBuilding 常量：保存filter Building的响应式界面状态。
const filterBuilding = ref('')
// filterFloor 常量：保存filter Floor的响应式界面状态。
const filterFloor = ref('')
// filterDate 常量：保存相关事件或状态的时间值。
const filterDate = ref('')
// items 常量：保存待展示或处理的对象集合。
const items = ref<CameraRecordingListItem[] | null>(null)
// rows 常量：根据依赖状态实时派生rows。
const rows = computed(() => recordingRows(items.value ?? []))
// visibleRecordingCount 常量：保存筛选或汇总后的数量。
const visibleRecordingCount = computed(() => new Set(rows.value.map(({ item }) => item.recording.id)).size)
// loading 常量：指示相应异步操作是否正在进行。
const loading = ref(false)
// errorMessage 常量：保存当前操作或请求的错误提示。
const errorMessage = ref('')
// deletingId 常量：保存关联对象的唯一标识。
const deletingId = ref('')
// stoppingRecordingId 常量：保存关联对象的唯一标识。
const stoppingRecordingId = ref('')
// preview 常量：保存preview的响应式界面状态。
const preview = ref<{ item: CameraRecordingListItem; segment: CameraRecordingSegment } | null>(null)
// previewDialog 常量：保存preview Dialog的响应式界面状态。
const previewDialog = ref<HTMLDialogElement | null>(null)
// previewError 常量：保存当前操作或请求的错误提示。
const previewError = ref(false)
// previewReady 常量：保存preview Ready的响应式界面状态。
const previewReady = ref(false)
// 预览播放器与自定义进度控制状态。
const previewVideo = ref<HTMLVideoElement | null>(null)
const previewDuration = ref(0)
const previewCurrentTime = ref(0)
const previewBuffered = ref(0)
const previewPlaying = ref(false)
const previewSeeking = ref(false)
const previewSeekTime = ref(0)
const previewRate = ref(1)
const previewJumpInput = ref('')
const previewJumpError = ref('')
// 常用倍速选项；播放速度只作用于当前预览，不写入用户偏好。
const previewRates = [0.5, 1, 1.25, 1.5, 2] as const
// 拖动进度条时显示草稿时间，松开后才提交定位，避免大文件拖动期间连续触发 Range 请求。
const previewDisplayTime = computed(() =>
  previewSeeking.value ? previewSeekTime.value : previewCurrentTime.value,
)
const previewProgress = computed(() =>
  previewDuration.value > 0 ? Math.min(100, (previewDisplayTime.value / previewDuration.value) * 100) : 0,
)
const previewBufferedPercent = computed(() =>
  previewDuration.value > 0 ? Math.min(100, (previewBuffered.value / previewDuration.value) * 100) : 0,
)
const previewTimeLabel = computed(() =>
  `${formatMediaTime(previewDisplayTime.value)} / ${previewDuration.value > 0 ? formatMediaTime(previewDuration.value) : '--:--'}`,
)
const previewSeekStyle = computed(() => ({
  '--played': `${previewProgress.value}%`,
  '--buffered': `${previewBufferedPercent.value}%`,
}))
// confirmDelete 常量：保存confirm Delete的当前状态或计算值。
const confirmDelete = useConfirm({ title: '删除录像', actionLabel: '确认删除', tone: 'danger' })
// confirmStopRecording 常量：保存confirm Stop Recording的当前状态或计算值。
const confirmStopRecording = useConfirm({ title: '停止录像', actionLabel: '停止录像', tone: 'danger' })
// confirmPermanentDelete 常量：保存confirm Permanent Delete的当前状态或计算值。
const confirmPermanentDelete = useConfirm({ title: '永久删除录像', actionLabel: '永久删除', tone: 'danger' })
// confirmClearTrash 常量：保存confirm Clear Trash的当前状态或计算值。
const confirmClearTrash = useConfirm({ title: '清空回收站', actionLabel: '确认清空', tone: 'danger' })
// showingTrash 常量：保存showing Trash的响应式界面状态。
const showingTrash = ref(false)
// trashItems 常量：保存待展示或处理的对象集合。
const trashItems = ref<TrashedRecordingSegment[] | null>(null)
// trashLoading 常量：指示相应异步操作是否正在进行。
const trashLoading = ref(false)
// trashClearing 常量：保存trash Clearing的响应式界面状态。
const trashClearing = ref(false)
// trashError 常量：保存当前操作或请求的错误提示。
const trashError = ref('')
// requestVersion 变量：保存request Version的当前状态或计算值。
let requestVersion = 0
// trashRequestVersion 变量：保存trash Request Version的当前状态或计算值。
let trashRequestVersion = 0
// mounted 变量：保存mounted的当前状态或计算值。
let mounted = false

// loadRecordings：读取所需数据并返回调用方需要的结果。
async function loadRecordings() {
  // version 常量：保存version的当前状态或计算值。
  const version = ++requestVersion
  items.value = null
  errorMessage.value = ''
  if (!allowed.value) {
    loading.value = false
    return
  }
  loading.value = true
  try {
    // params 常量：保存params的当前状态或计算值。
    const params = new URLSearchParams()
    if (filterBuilding.value) params.set('building', filterBuilding.value)
    if (filterFloor.value) params.set('floor', filterFloor.value)
    if (filterRoomId.value) params.set('roomId', filterRoomId.value)
    if (filterDate.value) {
      // startUtc、endUtc 常量：分别保存解构或声明所得的字段或状态。
      const { startUtc, endUtc } = localDayBounds(filterDate.value)
      params.set('startUtc', startUtc)
      params.set('endUtc', endUtc)
    }
    // query 常量：保存用户输入的筛选条件。
    const query = params.toString()
    // result 常量：保存result的当前状态或计算值。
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
watch(() => [props.currentUser?.username, props.currentUser?.role], () => {
  trashRequestVersion++
  showingTrash.value = false
  trashItems.value = null
  trashError.value = ''
  trashLoading.value = false
  if (mounted && allowed.value) {
    void loadRecordings()
    void loadTrash()
  }
})
onMounted(() => {
  mounted = true
  // refreshRecordings 方法：执行该对象的refresh Recordings操作并更新或返回所需状态。
  refreshRecordings()
})

// refreshRecordings：重新读取相关状态并刷新界面或缓存。
function refreshRecordings() {
  void loadRecordings()
  void loadTrash()
}

// selectRoom：处理与select Room相关的输入并更新或返回调用方所需状态。
function selectRoom(roomId: string) {
  filterRoomId.value = roomId
  if (roomId) emit('selectRoom', roomId)
}

// selectLevels：处理与select Levels相关的输入并更新或返回调用方所需状态。
function selectLevels(levels: { building: string; floor: string }) {
  filterBuilding.value = levels.building
  filterFloor.value = levels.floor
}

// deleteRecording：移除相应数据或状态。
async function deleteRecording(item: CameraRecordingListItem, segment: CameraRecordingSegment) {
  // recording 常量：保存recording的当前状态或计算值。
  const { recording } = item
  if (!allowed.value || !item.canDelete || deletingId.value || stoppingRecordingId.value) return
  // message 常量：保存当前操作或请求的错误提示。
  const message = `将「${item.roomName}」的录像文件「${fileName(segment.fileName)}」移入回收站？`
  if (!(await confirmDelete(message))) return
  if (!allowed.value || !item.canDelete || stoppingRecordingId.value) return
  deletingId.value = segment.id
  try {
    // url 常量：保存url的当前状态或计算值。
    const url = `/api/rooms/${item.roomId}/camera/recordings/${recording.id}`
    await request(`${url}/${segment.id}`, { method: 'DELETE' })
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`${item.roomName}：录像文件已删除。`, false)
    await Promise.all([loadRecordings(), loadTrash()])
  } catch (error) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`删除录像失败：${toErrorMessage(error)}`, true)
  } finally {
    deletingId.value = ''
  }
}

// stopRecording：处理与stop Recording相关的输入并更新或返回调用方所需状态。
async function stopRecording(item: CameraRecordingListItem) {
  if (!allowed.value || item.recording.status !== 'Recording' || stoppingRecordingId.value || deletingId.value) return
  if (!(await confirmStopRecording(`确定停止「${item.roomName}」的录像吗？已录制的片段将保存。`))) return
  if (!allowed.value || stoppingRecordingId.value || deletingId.value ||
      !items.value?.some(({ recording }) => recording.id === item.recording.id && recording.status === 'Recording')) return
  stoppingRecordingId.value = item.recording.id
  try {
    await request(`/api/rooms/${item.roomId}/camera/recordings/stop`, { method: 'POST' })
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`${item.roomName}：录像已停止并保存。`, false)
    await loadRecordings()
  } catch (error) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`停止录像失败：${toErrorMessage(error)}`, true)
  } finally {
    stoppingRecordingId.value = ''
  }
}

// isFirstRecordingRow：判断输入是否满足相应条件并返回布尔结果。
function isFirstRecordingRow(recordingId: string, rowIndex: number) {
  return rows.value.findIndex(({ item }) => item.recording.id === recordingId) === rowIndex
}

// loadTrash：读取所需数据并返回调用方需要的结果。
async function loadTrash() {
  if (!allowed.value) return
  // version 常量：保存version的当前状态或计算值。
  const version = ++trashRequestVersion
  trashLoading.value = true
  trashError.value = ''
  try {
    // result 常量：保存result的当前状态或计算值。
    const result = await readJson<TrashedRecordingSegment[]>('/api/camera/recordings/trash')
    if (version === trashRequestVersion) trashItems.value = result
  } catch (error) {
    if (version === trashRequestVersion) {
      trashItems.value = null
      trashError.value = toErrorMessage(error)
    }
  } finally {
    if (version === trashRequestVersion) trashLoading.value = false
  }
}

// openTrash：处理与open Trash相关的输入并更新或返回调用方所需状态。
function openTrash() {
  if (!allowed.value) return
  showingTrash.value = true
  void loadTrash()
}

// trashAction：处理与trash Action相关的输入并更新或返回调用方所需状态。
async function trashAction(item: TrashedRecordingSegment, action: 'restore' | 'delete') {
  if (deletingId.value || trashClearing.value || !allowed.value ||
      (action === 'restore' ? !item.canRestore : props.currentUser?.role !== 'admin')) return
  if (action === 'delete' && !(await confirmPermanentDelete(`永久删除「${fileName(item.fileName)}」？此操作无法撤销。`))) return
  if (!allowed.value || deletingId.value || trashClearing.value ||
      (action === 'delete' && props.currentUser?.role !== 'admin')) return
  deletingId.value = item.id
  try {
    // url 常量：保存url的当前状态或计算值。
    const url = `/api/camera/recordings/trash/${item.id}`
    await request(action === 'restore' ? `${url}/restore` : url, { method: action === 'restore' ? 'POST' : 'DELETE' })
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(action === 'restore' ? '录像已恢复。' : '录像已永久删除。', false)
    await loadTrash()
    if (action === 'restore') await loadRecordings()
  } catch (error) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`操作失败：${toErrorMessage(error)}`, true)
  } finally {
    deletingId.value = ''
  }
}

// clearTrash：清空相应状态、选择或提示。
async function clearTrash() {
  if (props.currentUser?.role !== 'admin' || !trashItems.value?.length ||
      deletingId.value || trashLoading.value || trashClearing.value) return
  if (!(await confirmClearTrash('永久删除回收站中的所有录像文件？此操作无法撤销。'))) return
  if (props.currentUser?.role !== 'admin' || deletingId.value || trashLoading.value || trashClearing.value) return
  trashClearing.value = true
  try {
    await request('/api/camera/recordings/trash', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'DELETE', signal: AbortSignal.timeout(10 * 60_000),
    })
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast('回收站已清空。', false)
  } catch (error) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`清空回收站失败，部分文件可能已删除：${toErrorMessage(error)}`, true)
  } finally {
    await loadTrash()
    trashClearing.value = false
  }
}

// formatSize：将输入格式化为对应的界面文本。
function formatSize(bytes: number) {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(1)} GB`
}

// fileName：处理与file Name相关的输入并更新或返回调用方所需状态。
function fileName(path: string) {
  return path.split(/[\\/]/).pop() || path
}

// statusLabel：处理与status Label相关的输入并更新或返回调用方所需状态。
function statusLabel(value: string) {
  if (value === 'Recording') return '录制中'
  if (value === 'Completed') return '已完成'
  if (value === 'Failed') return '录制失败'
  return value
}

// openPreview：重置预览控制状态并在弹窗中加载指定录像片段。
async function openPreview(item: CameraRecordingListItem, segment: CameraRecordingSegment) {
  preview.value = { item, segment }
  previewError.value = false
  previewReady.value = false
  previewDuration.value = 0
  previewCurrentTime.value = 0
  previewBuffered.value = 0
  previewPlaying.value = false
  previewSeeking.value = false
  previewSeekTime.value = 0
  previewRate.value = 1
  previewJumpInput.value = ''
  previewJumpError.value = ''
  await nextTick()
  previewDialog.value?.showModal()
}

// closePreview：暂停播放并关闭预览弹窗。
function closePreview() {
  previewVideo.value?.pause()
  previewDialog.value?.close()
}

// previewUrl：处理与preview Url相关的输入并更新或返回调用方所需状态。
function previewUrl(item: CameraRecordingListItem, segment: CameraRecordingSegment) {
  return `/api/rooms/${item.roomId}/camera/recordings/${item.recording.id}/${segment.id}?preview=true`
}

// 读取视频元数据后同步总时长、缓冲进度与当前倍速。
function onPreviewMetadata() {
  const video = previewVideo.value
  if (!video) return
  previewReady.value = true
  previewDuration.value = Number.isFinite(video.duration) && video.duration > 0 ? video.duration : 0
  previewCurrentTime.value = video.currentTime
  video.playbackRate = previewRate.value
  updatePreviewBuffered()
}

// 时长变化（例如分片 MP4 渐进解析）时刷新总时长。
function onPreviewDurationChange() {
  const video = previewVideo.value
  if (!video) return
  previewDuration.value = Number.isFinite(video.duration) && video.duration > 0 ? video.duration : 0
}

// 更新已缓冲到的秒数，进度条用不同颜色标出可拖动范围。
function updatePreviewBuffered() {
  const video = previewVideo.value
  if (!video) return
  previewBuffered.value = video.buffered.length > 0 ? video.buffered.end(video.buffered.length - 1) : 0
}

// 播放进度更新时同步当前时间与缓冲信息；拖动期间不覆盖草稿时间。
function onPreviewTimeUpdate() {
  const video = previewVideo.value
  if (!video) return
  if (!previewSeeking.value) previewCurrentTime.value = video.currentTime
  updatePreviewBuffered()
}

// 播放/暂停切换；失败时显示播放错误提示。
function togglePreviewPlay() {
  const video = previewVideo.value
  if (!video || !previewReady.value || previewError.value) return
  if (video.paused || video.ended) {
    void video.play().catch(() => {
      previewError.value = true
    })
  } else {
    video.pause()
  }
}

// 将播放位置定位到指定秒数（自动限制在 0 与总时长之间）。
function seekPreviewTo(seconds: number) {
  const video = previewVideo.value
  if (!video) return
  const duration = previewDuration.value > 0
    ? previewDuration.value
    : Number.isFinite(video.duration) && video.duration > 0 ? video.duration : 0
  if (duration <= 0) return
  const target = Math.min(Math.max(seconds, 0), duration)
  video.currentTime = target
  previewCurrentTime.value = target
  previewSeekTime.value = target
  previewSeeking.value = false
  previewJumpError.value = ''
}

// 快进/快退指定秒数。
function skipPreview(deltaSeconds: number) {
  const video = previewVideo.value
  if (!video || !previewReady.value || previewError.value) return
  seekPreviewTo(video.currentTime + deltaSeconds)
}

// 拖动进度条时只更新草稿时间，松开后再真正定位。
function onPreviewSeekInput(event: Event) {
  const value = Number((event.target as HTMLInputElement).value)
  previewSeeking.value = true
  previewSeekTime.value = Number.isFinite(value) ? value : 0
}

// 提交进度条拖动结果。
function commitPreviewSeek() {
  if (!previewSeeking.value) return
  seekPreviewTo(previewSeekTime.value)
}

// 设置播放倍速并立即应用到视频元素。
function setPreviewRate(rate: number) {
  previewRate.value = rate
  if (previewVideo.value) previewVideo.value.playbackRate = rate
}

// 解析“跳转到”输入框并定位；越界或格式错误给出明确中文提示。
function submitPreviewJump() {
  const raw = previewJumpInput.value.trim()
  if (!raw) {
    previewJumpError.value = '请输入要跳转的时间，例如 12:34 或 1:02:03。'
    return
  }
  const seconds = parseMediaTime(raw)
  if (seconds === null) {
    previewJumpError.value = '时间格式无效，请输入如 12:34 或 1:02:03。'
    return
  }
  if (!previewReady.value || previewDuration.value <= 0) {
    previewJumpError.value = '视频时长尚未读取完成，请稍候再试。'
    return
  }
  if (seconds > previewDuration.value + 0.5) {
    previewJumpError.value = `超过视频总时长 ${formatMediaTime(previewDuration.value)}。`
    return
  }
  seekPreviewTo(seconds)
}
</script>

<template>
  <div v-if="allowed" class="workspace-inner recordings-workspace">
    <section v-if="!showingTrash" class="panel recordings-content" aria-label="视频录像">
      <div class="recordings-toolbar">
        <div class="recordings-location-filter">
          <strong>选择教室</strong>
          <RoomCascader :rooms="rooms" :model-value="filterRoomId" allow-all select-room
            @update:model-value="selectRoom" @levels-change="selectLevels" />
        </div>
        <div class="recordings-toolbar-right">
          <button :disabled="!trashItems || trashItems.length === 0" type="button" class="btn btn-outline btn-sm" @click="openTrash">
            回收站
            <span v-if="trashItems && trashItems.length > 0" class="btn-count" :aria-label="`回收站有 ${trashItems.length} 个文件`">{{ trashItems.length }}</span>
            <span v-else-if="trashError" class="btn-count is-danger" :title="trashError">数量获取失败</span>
          </button>
          <DateField v-model="filterDate" label="录像日期" placeholder="全部日期" />
          <button v-if="filterDate" type="button" class="btn btn-quiet btn-sm" @click="filterDate = ''">清除日期</button>
          <button type="button" class="btn btn-quiet btn-sm" :disabled="loading" @click="refreshRecordings">
            <UiIcon name="refresh" :size="14" />{{ loading ? '正在读取…' : '刷新' }}
          </button>
          <span v-if="items">{{ visibleRecordingCount }} 条记录</span>
        </div>
      </div>

      <div class="main-table-head recordings-table recordings-table-head" aria-hidden="true">
        <div>开始时间</div>
        <div>教室</div>
        <div>录像文件</div>
        <div>状态</div>
        <div>文件大小</div>
        <div>操作者</div>
        <div class="table-actions">操作</div>
      </div>

      <p v-if="loading" class="recordings-message" role="status">正在加载录像…</p>
      <div v-else-if="errorMessage" class="recordings-message" role="alert">
        <p>无法加载录像：{{ errorMessage }}</p>
        <button type="button" class="btn btn-outline btn-sm" @click="loadRecordings">重试</button>
      </div>
      <p v-else-if="!rows.length" class="recordings-message">当前筛选范围暂无录像。</p>
      <div v-else class="table-wrap recordings-list">
        <div class="recording-entry-main recordings-table" v-for="({ item, segment }, rowIndex) in rows"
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
            <button type="button" class="recording-room-link" :title="`${item.building || '未分配楼栋'} · ${item.floor || '未分配楼层'} · ${item.roomName}`"
              :aria-label="`打开${item.roomName}教室`" @click="emit('openRoom', item.roomId)">
              {{ item.building || '未分配楼栋' }} · {{ item.floor || '未分配楼层' }} · {{ item.roomName }}
            </button>
          </div>
          <div class="recording-cell recording-segment-name" data-label="录像文件"
            :title="segment ? fileName(segment.fileName) : undefined">
            {{ segment ? fileName(segment.fileName) : '停止录像后可下载片段。' }}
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
            <button v-if="item.recording.status === 'Recording' && isFirstRecordingRow(item.recording.id, rowIndex)"
              type="button" class="btn btn-danger-quiet btn-sm"
              :disabled="!!stoppingRecordingId || !!deletingId"
              @click="stopRecording(item)">
              {{ stoppingRecordingId === item.recording.id ? '正在停止…' : '停止录像' }}
            </button>
            <button v-if="segment" type="button" class="btn btn-quiet btn-sm" @click="openPreview(item, segment)">
              预览
            </button>
            <a v-if="segment" class="btn btn-quiet btn-sm recording-download"
              :href="`/api/rooms/${item.roomId}/camera/recordings/${item.recording.id}/${segment.id}`">
              下载
            </a>
            <button v-if="segment && item.canDelete && item.recording.status !== 'Recording'" type="button"
              class="btn btn-quiet btn-sm" :disabled="!!deletingId || !!stoppingRecordingId" @click="deleteRecording(item, segment)">
              删除文件
            </button>
            <span v-else-if="!segment && item.recording.status !== 'Recording'" class="muted">—</span>
          </div>
        </div>
      </div>
    </section>
    <section v-else class="panel recordings-content" aria-label="录像回收站">
      <div class="recordings-toolbar">
        <div><strong>录像回收站</strong><p class="form-note">到期后自动永久删除。原教室已删除的录像无法恢复，可永久删除。</p></div>
        <div class="recordings-toolbar-right">
          <button v-if="currentUser?.role === 'admin'" type="button" class="btn btn-danger-quiet btn-sm"
            :disabled="trashLoading || trashClearing || !!deletingId || !trashItems?.length" @click="clearTrash">
            {{ trashClearing ? '正在清空…' : '清空回收站' }}
          </button>
          <button type="button" class="btn btn-quiet btn-sm" :disabled="trashLoading || trashClearing" @click="loadTrash">刷新</button>
          <button type="button" class="btn btn-outline btn-sm" @click="showingTrash = false">返回录像</button>
        </div>
      </div>
      <div class="main-table-head recordings-table recordings-table-head" aria-hidden="true">
        <div>录像时间</div>
        <div>教室</div>
        <div>录像文件</div>
        <div>到期时间</div>
        <div>文件大小</div>
        <div>删除时间</div>
        <div>操作</div>
      </div>
      <p v-if="trashLoading" class="recordings-message" role="status">正在加载回收站…</p>
      <div v-else-if="trashError" class="recordings-message" role="alert">
        <p>无法加载回收站：{{ trashError }}</p>
        <button type="button" class="btn btn-outline btn-sm" @click="loadTrash">重试</button>
      </div>
      <p v-else-if="!trashItems?.length" class="recordings-message">回收站为空。</p>
      <div v-else class="table-wrap recordings-list">
        <div v-for="item in trashItems" :key="item.id" class="recording-entry-main recordings-table">
          <div class="recording-cell" data-label="录像时间">{{ formatDateTime(item.startedAtUtc) }}</div>
          <div class="recording-cell" data-label="教室">{{ item.building }} · {{ item.floor }} · {{ item.roomName }}</div>
          <div class="recording-cell recording-segment-name" data-label="录像文件">{{ fileName(item.fileName) }}</div>
          <div class="recording-cell" data-label="到期时间">{{ formatDateTime(item.expiresAtUtc) }}</div>
          <div class="recording-cell" data-label="大小">{{ formatSize(item.sizeBytes) }}</div>
          <div class="recording-cell" data-label="删除时间">{{ formatDateTime(item.deletedAtUtc) }}</div>
          <div class="recording-cell recording-actions" data-label="操作">
            <button v-if="item.canRestore" type="button" class="btn btn-quiet btn-sm" :disabled="!!deletingId || trashClearing"
              @click="trashAction(item, 'restore')">恢复</button>
            <button v-if="currentUser?.role === 'admin'" type="button" class="btn btn-danger-quiet btn-sm" :disabled="!!deletingId || trashClearing"
              @click="trashAction(item, 'delete')">永久删除</button>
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
        <button type="button" class="btn btn-quiet btn-sm" aria-label="关闭预览" @click="closePreview">
          <UiIcon name="x" :size="16"/>
        </button>
      </header>
      <div class="recording-preview-player">
        <video ref="previewVideo" preload="metadata" playsinline :src="previewUrl(preview.item, preview.segment)"
          :aria-label="`${fileName(preview.segment.fileName)} 视频预览`" @loadedmetadata="onPreviewMetadata"
          @durationchange="onPreviewDurationChange" @timeupdate="onPreviewTimeUpdate" @progress="updatePreviewBuffered"
          @play="previewPlaying = true" @pause="previewPlaying = false" @ended="previewPlaying = false"
          @error="previewError = true" @click="togglePreviewPlay" />
        <div v-if="!previewError" class="recording-preview-controls">
          <div class="recording-preview-progress">
            <input class="recording-seek" type="range" min="0" :max="previewDuration || 0" step="0.1"
              :value="previewDisplayTime" :style="previewSeekStyle" :disabled="!previewReady || previewDuration <= 0"
              aria-label="播放进度" @input="onPreviewSeekInput" @change="commitPreviewSeek" />
            <span class="recording-preview-time">{{ previewTimeLabel }}</span>
          </div>
          <div class="recording-preview-controls-row">
            <div class="recording-preview-transport">
              <button type="button" class="btn btn-quiet btn-icon"
                :disabled="!previewReady || previewDuration <= 0 || previewError"
                :aria-label="previewPlaying ? '暂停' : '播放'" :title="previewPlaying ? '暂停' : '播放'"
                @click="togglePreviewPlay">
                <UiIcon :name="previewPlaying ? 'pause' : 'play'" :size="16" />
              </button>
              <button type="button" class="btn btn-quiet btn-sm"
                :disabled="!previewReady || previewDuration <= 0 || previewError" aria-label="后退 10 秒"
                @click="skipPreview(-10)">−10 秒</button>
              <button type="button" class="btn btn-quiet btn-sm"
                :disabled="!previewReady || previewDuration <= 0 || previewError" aria-label="前进 10 秒"
                @click="skipPreview(10)">+10 秒</button>
            </div>
            <div class="recording-preview-options">
              <div class="recording-preview-rate" role="group" aria-label="播放速度">
                <button v-for="rate in previewRates" :key="rate" type="button"
                  :class="{ 'is-active': previewRate === rate }" :aria-pressed="previewRate === rate"
                  :aria-label="`${rate} 倍速`" @click="setPreviewRate(rate)">{{ rate }}×</button>
              </div>
              <form class="recording-preview-jump" @submit.prevent="submitPreviewJump">
                <label for="recording-preview-jump-input">跳转到</label>
                <input id="recording-preview-jump-input" v-model="previewJumpInput" class="input"
                  placeholder="分:秒 或 时:分:秒" autocomplete="off" :disabled="!previewReady || previewDuration <= 0"
                  @input="previewJumpError = ''" />
                <button type="submit" class="btn btn-outline btn-sm"
                  :disabled="!previewReady || previewDuration <= 0">跳转</button>
              </form>
            </div>
          </div>
          <p v-if="previewJumpError" class="recording-preview-jump-error" role="alert">{{ previewJumpError }}</p>
        </div>
      </div>
      <p v-if="previewError" class="recording-preview-error" role="alert">
        视频无法播放。你可以下载录像文件后再试。
      </p>
      <p v-else-if="!previewReady" class="recording-preview-error" role="status">
        正在读取录像，较长的视频可能需要一些时间…
      </p>
    </dialog>
  </div>
</template>
