<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { formatClock, formatRelative } from '../../lib/format'
import { readJson, request, toErrorMessage } from '../../api'
import { useConfirm } from '../../lib/confirm'
import {
  buildingOf,
  collator,
  floorOf,
  groupRoomsByBuilding,
  roomLocationLabel,
  roomStatus,
  // StatusFilter 类型：限定Status Filter可用的数据形状或取值。
  type StatusFilter,
} from '../../lib/rooms'
import { receiptStatuses } from '../../types'
import { copyTextNotice } from '../../lib/clipboard'
import { isRecordingInterrupted } from '../../lib/camera'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import { showToast } from '../../lib/toast'
import type {
  CommandReceipt,
  CameraRecordingStatus,
  ControllerTrafficEntry,
  CurrentUser,
  FeedbackTone,
  JoinMapping,
  MediaMtxState,
  ReceiptStatus,
  Room,
  Schedule,
  SettingsSection,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import ControllerTrafficPanel from '../operate/ControllerTrafficPanel.vue'
import EmptyState from '../ui/EmptyState.vue'
import RoomCascader from '../ui/RoomCascader.vue'
import RoomTree from '../ui/RoomTree.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 教室操作按「定位 → 确认状态 → 下发 → 查看回执」组织，不隐藏任何失效原因。
const props = defineProps<{
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // selectedRoomId 字段：存放关联对象的唯一标识。
  selectedRoomId: string
  // currentUser 字段：存放current User对应的状态、配置或业务数据。
  currentUser: CurrentUser | null
  // hubState 字段：存放hub State对应的状态、配置或业务数据。
  hubState: 'connecting' | 'connected' | 'disconnected'
  // mediaMtxState 字段：存放media Mtx State对应的状态、配置或业务数据。
  mediaMtxState: MediaMtxState
  // lastHubEventAt 字段：存放相关事件或状态的时间。
  lastHubEventAt: string | null
  // receipts 字段：存放receipts对应的状态、配置或业务数据。
  receipts: CommandReceipt[]
  // schedules 字段：存放schedules对应的状态、配置或业务数据。
  schedules: Schedule[]
  // now 字段：存放now对应的状态、配置或业务数据。
  now: Date
  // trafficEntries 字段：存放供界面展示或处理的集合。
  trafficEntries: ControllerTrafficEntry[]
  // trafficLoading 字段：表示对应条件是否成立或功能是否启用。
  trafficLoading: boolean
  // trafficError 字段：存放操作失败信息或提示文本。
  trafficError: string
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // selectRoom 字段：存放select Room对应的状态、配置或业务数据。
  selectRoom: [roomId: string]
  // sendCommand 字段：存放send Command对应的状态、配置或业务数据。
  sendCommand: [room: Room, join: JoinMapping]
  // scheduleCommand 字段：存放schedule Command对应的状态、配置或业务数据。
  scheduleCommand: [room: Room, join: JoinMapping]
  // openSettings 字段：表示对应条件是否成立或功能是否启用。
  openSettings: [section: SettingsSection, roomId: string]
  // clearReceipts 字段：存放clear Receipts对应的状态、配置或业务数据。
  clearReceipts: [roomId: string]
  // watchTraffic 字段：存放watch Traffic对应的状态、配置或业务数据。
  watchTraffic: [controllerId: string]
  // clearTraffic 字段：存放clear Traffic对应的状态、配置或业务数据。
  clearTraffic: []
}>()

// statusFilter 常量：保存用户输入的筛选条件。
const statusFilter = ref<StatusFilter>('all')
// 回执列表默认收起，避免长期占用操作区；顶部按钮随时展开。
const receiptRailOpen = ref(false)
// 通讯数据同为可展开侧栏，与操作回执互斥，避免主操作区被两列同时压缩。
const trafficPanelOpen = ref(false)

// canOperate 常量：表示对应条件是否成立或功能是否启用。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')
// canManage 常量：表示对应条件是否成立或功能是否启用。
const canManage = computed(() => props.currentUser?.role === 'admin')
// failedReceiptCount 常量：保存筛选或汇总后的数量。
const failedReceiptCount = computed(
  () => props.receipts.filter((receipt) => receipt.status === 'failed').length,
)
// receiptsCount 常量：保存筛选或汇总后的数量。
const receiptsCount = computed(() => props.receipts.filter((receipt) => receipt.roomId === props.selectedRoomId).length)

// selectedRoom 常量：保存当前选中项或应用状态。
const selectedRoom = computed(
  () => props.rooms.find((room) => room.id === props.selectedRoomId) ?? null,
)
// controller 常量：根据依赖状态实时派生controller。
const controller = computed(() => selectedRoom.value?.controller ?? null)
// joins 常量：根据依赖状态实时派生joins。
const joins = computed(() => controller.value?.joins ?? [])
// canViewTraffic 常量：表示对应条件是否成立或功能是否启用。
const canViewTraffic = computed(() => canManage.value && controller.value !== null)

// MediaMTX 提供内置 WebRTC 播放页；key 递增用于重新创建播放器。
const camera = computed(() => selectedRoom.value?.camera ?? null)
// cameraStreamKey 常量：保存camera Stream Key的响应式界面状态。
const cameraStreamKey = ref(0)
// cameraError 常量：保存当前操作或请求的错误提示。
const cameraError = ref(false)
// cameraPtzSupported 常量：保存camera Ptz Supported的响应式界面状态。
const cameraPtzSupported = ref(false)
// cameraPtzPanelOpen 常量：表示对应条件是否成立或功能是否启用。
const cameraPtzPanelOpen = ref(false)
// cameraPtzPresetSaveMode 常量：保存camera Ptz Preset Save Mode的响应式界面状态。
const cameraPtzPresetSaveMode = ref(false)
// cameraPtzPresetBusy 常量：表示对应条件是否成立或功能是否启用。
const cameraPtzPresetBusy = ref(false)
// activePtzPreset 常量：保存去重后的值集合。
const activePtzPreset = ref<number | null>(null)
// cameraPtzToggle 常量：保存camera Ptz Toggle的响应式界面状态。
const cameraPtzToggle = ref<HTMLElement | null>(null)
// cameraPtzPanel 常量：保存camera Ptz Panel的响应式界面状态。
const cameraPtzPanel = ref<HTMLElement | null>(null)
// cameraFrame 常量：保存camera Frame的响应式界面状态。
const cameraFrame = ref<HTMLElement | null>(null)
// isCameraFullscreen 常量：表示对应条件是否成立或功能是否启用。
const isCameraFullscreen = ref(false)
// cameraRecordingStatus 常量：保存camera Recording Status的响应式界面状态。
const cameraRecordingStatus = ref<CameraRecordingStatus | null>(null)
// cameraRecordingBusy 常量：表示对应条件是否成立或功能是否启用。
const cameraRecordingBusy = ref(false)
// confirmStartCameraRecording 常量：保存confirm Start Camera Recording的当前状态或计算值。
const confirmStartCameraRecording = useConfirm({ title: '开始录像', actionLabel: '开始录像' })
// confirmStopCameraRecording 常量：保存confirm Stop Camera Recording的当前状态或计算值。
const confirmStopCameraRecording = useConfirm({ title: '停止录像', actionLabel: '停止录像', tone: 'danger' })
// cameraRecordingPollTimer 变量：保存定时器句柄，用于启动或清理。
let cameraRecordingPollTimer: number | null = null
// cameraRecordingRequestVersion 变量：保存camera Recording Request Version的当前状态或计算值。
let cameraRecordingRequestVersion = 0
// activePtzDirection 常量：保存当前选中项或应用状态。
const activePtzDirection = ref<CameraPtzDirection | null>(null)
// activePtzRoomId 变量：保存关联对象的唯一标识。
let activePtzRoomId = ''
// ptzStartTask 变量：保存ptz Start Task的当前状态或计算值。
let ptzStartTask: Promise<void> | null = null
// ptzStopTask 变量：保存ptz Stop Task的当前状态或计算值。
let ptzStopTask: Promise<void> | null = null
// ptzRefreshTask 变量：保存ptz Refresh Task的当前状态或计算值。
let ptzRefreshTask: Promise<void> | null = null
// ptzRefreshTimer 变量：保存定时器句柄，用于启动或清理。
let ptzRefreshTimer: number | null = null
// ptzProbeVersion 变量：保存ptz Probe Version的当前状态或计算值。
let ptzProbeVersion = 0
// cameraStreamSrc 常量：根据依赖状态实时派生camera Stream Src。
const cameraStreamSrc = computed(() => {
  // current 常量：保存当前选中项或应用状态。
  const current = camera.value
  if (!current) return ''
  return `${current.cameraWebRtcUrl}?controls=true&t=${cameraStreamKey.value}`
})

watch(
  () => props.selectedRoomId,
  () => {
    // stopCameraMove 方法：执行该对象的stop Camera Move操作并更新或返回所需状态。
    stopCameraMove()
    cameraError.value = false
    cameraPtzSupported.value = false
    cameraStreamKey.value = 0
    cameraRecordingRequestVersion += 1
    cameraRecordingStatus.value = null
  },
)

watch(
  [() => props.selectedRoomId, () => camera.value, canOperate],
  async ([roomId, selectedCamera, operable], previous) => {
    // probeVersion 常量：保存probe Version的当前状态或计算值。
    const probeVersion = ++ptzProbeVersion
    // stopCameraMove 方法：执行该对象的stop Camera Move操作并更新或返回所需状态。
    stopCameraMove()
    // previousRoomId、previousCamera 常量：分别保存解构或声明所得的字段或状态。
    const [previousRoomId, previousCamera] = previous ?? []
    if (!operable || roomId !== previousRoomId ||
      selectedCamera?.cameraRtspUrl !== previousCamera?.cameraRtspUrl ||
      selectedCamera?.cameraUsername !== previousCamera?.cameraUsername ||
      selectedCamera?.cameraWebRtcUrl !== previousCamera?.cameraWebRtcUrl) {
      cameraPtzPanelOpen.value = false
      cameraPtzPresetSaveMode.value = false
    }
    cameraPtzSupported.value = false
    if (!selectedCamera || !operable) {
      cameraRecordingStatus.value = null
      return
    }
    void refreshCameraRecordings(roomId)

    try {
      // result 常量：保存result的当前状态或计算值。
      const result = await readJson<{ supportsPtz: boolean }>(
        `/api/rooms/${roomId}/camera/ptz-capability`,
      )
      if (probeVersion === ptzProbeVersion) {
        cameraPtzSupported.value = result.supportsPtz
        if (!result.supportsPtz) cameraPtzPanelOpen.value = false
      }
    } catch {
      if (probeVersion === ptzProbeVersion) {
        cameraPtzSupported.value = false
        cameraPtzPanelOpen.value = false
      }
    }
  },
  { immediate: true },
)

watch(() => props.mediaMtxState, (state) => {
  if (state === 'available') cameraError.value = false
})

// reloadCamera：处理与reload Camera相关的输入并更新或返回调用方所需状态。
function reloadCamera() {
  cameraError.value = false
  cameraStreamKey.value += 1
}

// refreshCameraRecordings：重新读取相关状态并刷新界面或缓存。
async function refreshCameraRecordings(roomId = selectedRoom.value?.id ?? '') {
  if (cameraRecordingBusy.value) return
  // version 常量：保存version的当前状态或计算值。
  const version = ++cameraRecordingRequestVersion
  if (!roomId) {
    cameraRecordingStatus.value = null
    return
  }
  try {
    // status 常量：保存status的当前状态或计算值。
    const status = await readJson<CameraRecordingStatus>(
      `/api/rooms/${roomId}/camera/recordings`,
    )
    if (version === cameraRecordingRequestVersion && selectedRoom.value?.id === roomId) {
      if (isRecordingInterrupted(cameraRecordingStatus.value?.activeRecordingId, status.items)) {
        // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
        showToast(`${selectedRoom.value.name}：录像已中断，请检查视频服务；已保存的片段可在录像列表中查看。`, true)
      }
      cameraRecordingStatus.value = status
    }
  } catch (error) {
    if (version === cameraRecordingRequestVersion && selectedRoom.value?.id === roomId) {
      cameraRecordingStatus.value = null
      // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
      showToast(`获取录像状态失败：${toErrorMessage(error)}`, true)
    }
  }
}

// startCameraRecording：处理与start Camera Recording相关的输入并更新或返回调用方所需状态。
async function startCameraRecording() {
  // room 常量：保存room的当前状态或计算值。
  const room = selectedRoom.value
  if (!room || cameraRecordingBusy.value || cameraRecordingStatus.value?.isRecording) return
  if (!(await confirmStartCameraRecording(`确定开始「${room.name}」的录像吗？`))) return
  if (selectedRoom.value?.id !== room.id || cameraRecordingBusy.value || cameraRecordingStatus.value?.isRecording) return
  cameraRecordingRequestVersion += 1
  cameraRecordingBusy.value = true
  try {
    // response 常量：保存response的当前状态或计算值。
    const response = await request(`/api/rooms/${room.id}/camera/recordings/start`, { method: 'POST' })
    // status 常量：保存status的当前状态或计算值。
    const status = await response.json() as CameraRecordingStatus
    if (selectedRoom.value?.id === room.id) cameraRecordingStatus.value = status
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`${room.name}：录像已开始。`, false)
  } catch (error) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`开始录像失败：${toErrorMessage(error)}`, true)
  } finally {
    cameraRecordingBusy.value = false
    if (selectedRoom.value?.id !== room.id) void refreshCameraRecordings()
  }
}

// stopCameraRecording：处理与stop Camera Recording相关的输入并更新或返回调用方所需状态。
async function stopCameraRecording() {
  // room 常量：保存room的当前状态或计算值。
  const room = selectedRoom.value
  if (!room || cameraRecordingBusy.value || !cameraRecordingStatus.value?.isRecording) return
  // activeRecordingId 常量：保存关联对象的唯一标识。
  const activeRecordingId = cameraRecordingStatus.value.activeRecordingId
  if (!(await confirmStopCameraRecording(`确定停止「${room.name}」的录像吗？已录制的片段将保存。`))) return
  if (selectedRoom.value?.id !== room.id || cameraRecordingBusy.value ||
      !cameraRecordingStatus.value?.isRecording || cameraRecordingStatus.value.activeRecordingId !== activeRecordingId) return
  cameraRecordingRequestVersion += 1
  cameraRecordingBusy.value = true
  try {
    // response 常量：保存response的当前状态或计算值。
    const response = await request(`/api/rooms/${room.id}/camera/recordings/stop`, { method: 'POST' })
    // status 常量：保存status的当前状态或计算值。
    const status = await response.json() as CameraRecordingStatus
    if (selectedRoom.value?.id === room.id) cameraRecordingStatus.value = status
    if (isRecordingInterrupted(activeRecordingId, status.items)) {
      // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
      showToast(`${room.name}：录像已中断；已保存的片段可在录像列表中查看。`, true)
    } else {
      // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
      showToast(`${room.name}：录像已停止并保存。`, false)
    }
  } catch (error) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`停止录像失败：${toErrorMessage(error)}`, true)
  } finally {
    cameraRecordingBusy.value = false
    if (selectedRoom.value?.id !== room.id) void refreshCameraRecordings()
  }
}

watch(
  () => cameraRecordingStatus.value?.isRecording ?? false,
  (recording) => {
    if (cameraRecordingPollTimer !== null) {
      window.clearInterval(cameraRecordingPollTimer)
      cameraRecordingPollTimer = null
    }
    if (recording) {
      cameraRecordingPollTimer = window.setInterval(() => {
        void refreshCameraRecordings()
      }, 3000)
    }
  },
)

// toggleCameraPtzPanel：切换相应状态并更新派生界面。
function toggleCameraPtzPanel() {
  if (cameraPtzPanelOpen.value) {
    // closeCameraPtzPanel 方法：执行该对象的close Camera Ptz Panel操作并更新或返回所需状态。
    closeCameraPtzPanel()
    return
  }
  cameraPtzPanelOpen.value = true
}

// closeCameraPtzPanel：处理与close Camera Ptz Panel相关的输入并更新或返回调用方所需状态。
function closeCameraPtzPanel() {
  if (!cameraPtzPanelOpen.value) return
  // stopCameraMove 方法：执行该对象的stop Camera Move操作并更新或返回所需状态。
  stopCameraMove()
  activePtzPreset.value = null
  cameraPtzPresetSaveMode.value = false
  cameraPtzPanelOpen.value = false
}

// handlePtzOutsidePointerDown：响应对应事件并同步应用状态。
function handlePtzOutsidePointerDown(event: PointerEvent) {
  // target 常量：保存target的当前状态或计算值。
  const target = event.target
  if (!cameraPtzPanelOpen.value || !(target instanceof Node) ||
    cameraPtzPanel.value?.contains(target) || cameraPtzToggle.value?.contains(target)) return
  // closeCameraPtzPanel 方法：执行该对象的close Camera Ptz Panel操作并更新或返回所需状态。
  closeCameraPtzPanel()
}

// useCameraPreset：处理与use Camera Preset相关的输入并更新或返回调用方所需状态。
async function useCameraPreset(preset: number, saveOverride?: boolean) {
  // room 常量：保存room的当前状态或计算值。
  const room = selectedRoom.value
  if (!room || !cameraPtzSupported.value || !cameraPtzPanelOpen.value || !canOperate.value ||
    cameraPtzPresetBusy.value) return
  if (activePtzDirection.value !== null || ptzStopTask !== null) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast('请等待云台停止后再操作预置位。', true)
    return
  }

  // save 常量：保存save的当前状态或计算值。
  const save = saveOverride ?? cameraPtzPresetSaveMode.value
  cameraPtzPresetBusy.value = true
  try {
    await request(`/api/rooms/${room.id}/camera/ptz/presets/${preset}${save ? '' : '/recall'}`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: save ? 'PUT' : 'POST',
    })
    if (save && selectedRoom.value?.id === room.id) cameraPtzPresetSaveMode.value = false
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`${room.name}：预置位 ${preset} ${save ? '已保存' : '已调用'}。`, false)
  } catch (error) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`预置位操作失败：${toErrorMessage(error)}`, true)
  } finally {
    cameraPtzPresetBusy.value = false
  }
}

// CameraPtzDirection 类型：限定Camera Ptz Direction可用的数据形状或取值。
type CameraPtzDirection = 'Up' | 'Down' | 'Left' | 'Right' | 'ZoomIn' | 'ZoomOut'

// startCameraMove：处理与start Camera Move相关的输入并更新或返回调用方所需状态。
function startCameraMove(direction: CameraPtzDirection) {
  // room 常量：保存room的当前状态或计算值。
  const room = selectedRoom.value
  if (!room || !cameraPtzSupported.value || !cameraPtzPanelOpen.value || !canOperate.value || cameraPtzPresetBusy.value ||
    activePtzDirection.value !== null || ptzStopTask !== null) return

  activePtzDirection.value = direction
  activePtzRoomId = room.id
  ptzStartTask = request(`/api/rooms/${room.id}/camera/ptz`, {
    // method 字段：存放method对应的状态、配置或业务数据。
    method: 'POST',
    // body 字段：存放body对应的状态、配置或业务数据。
    body: JSON.stringify({ direction, moving: true }),
  }).then(() => {
    if (activePtzDirection.value === direction) {
      ptzRefreshTimer = window.setInterval(() => refreshCameraMove(direction, room.id), 3000)
    }
  }).catch((error: unknown) => {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`PTZ 控制失败：${toErrorMessage(error)}`, true)
  })
}

// refreshCameraMove：重新读取相关状态并刷新界面或缓存。
function refreshCameraMove(direction: CameraPtzDirection, roomId: string) {
  if (ptzRefreshTask !== null || activePtzDirection.value !== direction) return
  // failed 变量：表示对应条件是否成立或功能是否启用。
  let failed = false
  ptzRefreshTask = request(`/api/rooms/${roomId}/camera/ptz`, {
    // method 字段：存放method对应的状态、配置或业务数据。
    method: 'POST',
    // body 字段：存放body对应的状态、配置或业务数据。
    body: JSON.stringify({ direction, moving: true }),
  }).then(() => undefined).catch((error: unknown) => {
    failed = true
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`PTZ 控制失败：${toErrorMessage(error)}`, true)
  }).finally(() => {
    ptzRefreshTask = null
    if (failed) stopCameraMove()
  })
}

// stopCameraMove：处理与stop Camera Move相关的输入并更新或返回调用方所需状态。
function stopCameraMove(force = false) {
  if (ptzStopTask !== null) return
  // direction 常量：保存direction的当前状态或计算值。
  const direction = activePtzDirection.value
  // roomId 常量：保存关联对象的唯一标识。
  const roomId = direction === null
    ? (force && cameraPtzSupported.value ? selectedRoom.value?.id ?? '' : '')
    : activePtzRoomId
  if (!roomId) return

  activePtzDirection.value = null
  // startTask 常量：保存start Task的当前状态或计算值。
  const startTask = ptzStartTask
  // refreshTask 常量：保存refresh Task的当前状态或计算值。
  const refreshTask = ptzRefreshTask
  if (ptzRefreshTimer !== null) {
    window.clearInterval(ptzRefreshTimer)
    ptzRefreshTimer = null
  }
  ptzStopTask = (async () => {
    await startTask
    await refreshTask
    await request(`/api/rooms/${roomId}/camera/ptz`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ direction: direction ?? 'Up', moving: false }),
    })
  })().catch((error: unknown) => {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`停止 PTZ 控制失败：${toErrorMessage(error)}`, true)
  }).finally(() => {
    ptzStartTask = null
    ptzStopTask = null
    ptzRefreshTask = null
    activePtzRoomId = ''
  })
}

// handlePtzKeyDown：响应对应事件并同步应用状态。
function handlePtzKeyDown(event: KeyboardEvent, direction: CameraPtzDirection) {
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    // startCameraMove 方法：执行该对象的start Camera Move操作并更新或返回所需状态。
    startCameraMove(direction)
  }
}

// handlePtzKeyUp：响应对应事件并同步应用状态。
function handlePtzKeyUp(event: KeyboardEvent) {
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    // stopCameraMove 方法：执行该对象的stop Camera Move操作并更新或返回所需状态。
    stopCameraMove()
  }
}

// ptzDirectionForKey：处理与ptz Direction For Key相关的输入并更新或返回调用方所需状态。
function ptzDirectionForKey(key: string): CameraPtzDirection | null {
  switch (key) {
    case 'ArrowUp': return 'Up'
    case 'ArrowDown': return 'Down'
    case 'ArrowLeft': return 'Left'
    case 'ArrowRight': return 'Right'
    case '+':
    case '=':
    case 'Add': return 'ZoomIn'
    case '-':
    case '_':
    case 'Subtract': return 'ZoomOut'
    // default 字段：存放default对应的状态、配置或业务数据。
    default: return null
  }
}

// handleGlobalPtzKeyDown：响应对应事件并同步应用状态。
function handleGlobalPtzKeyDown(event: KeyboardEvent) {
  if (!cameraPtzPanelOpen.value) return
  if (event.target instanceof HTMLElement &&
    (event.target.isContentEditable ||
      event.target.closest('input, textarea, select'))) return

  if (event.key === 'Escape') {
    event.preventDefault()
    // closeCameraPtzPanel 方法：执行该对象的close Camera Ptz Panel操作并更新或返回所需状态。
    closeCameraPtzPanel()
    return
  }

  if (/^[1-6]$/.test(event.key)) {
    event.preventDefault()
    if (!event.repeat) {
      // preset 常量：保存去重后的值集合。
      const preset = Number(event.key)
      activePtzPreset.value = preset
      void useCameraPreset(preset, false)
    }
    return
  }

  // direction 常量：保存direction的当前状态或计算值。
  const direction = ptzDirectionForKey(event.key)
  if (!direction) return
  event.preventDefault()
  if (!event.repeat) startCameraMove(direction)
}

// handleGlobalPtzKeyUp：响应对应事件并同步应用状态。
function handleGlobalPtzKeyUp(event: KeyboardEvent) {
  if (!cameraPtzPanelOpen.value) return
  if (/^[1-6]$/.test(event.key)) {
    event.preventDefault()
    activePtzPreset.value = null
    return
  }
  // direction 常量：保存direction的当前状态或计算值。
  const direction = ptzDirectionForKey(event.key)
  if (!direction) return
  event.preventDefault()
  if (activePtzDirection.value === direction) stopCameraMove()
}

// updateCameraFullscreen：处理与update Camera Fullscreen相关的输入并更新或返回调用方所需状态。
function updateCameraFullscreen() {
  isCameraFullscreen.value = cameraFrame.value !== null && document.fullscreenElement === cameraFrame.value
}

// toggleCameraFullscreen：切换相应状态并更新派生界面。
async function toggleCameraFullscreen() {
  // frame 常量：保存frame的当前状态或计算值。
  const frame = cameraFrame.value
  if (!frame) return

  try {
    if (document.fullscreenElement === frame) {
      await document.exitFullscreen()
    } else if (frame.requestFullscreen) {
      await frame.requestFullscreen()
    } else {
      // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
      showToast('当前浏览器不支持视频全屏。', true)
    }
  } catch {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast('无法切换视频全屏，请检查浏览器权限。', true)
  }
}

// stopCameraMoveWhenHidden：处理与stop Camera Move When Hidden相关的输入并更新或返回调用方所需状态。
function stopCameraMoveWhenHidden() {
  if (document.visibilityState === 'hidden') stopCameraMove()
}

// stopCameraMoveOnBlur：处理与stop Camera Move On Blur相关的输入并更新或返回调用方所需状态。
function stopCameraMoveOnBlur() {
  activePtzPreset.value = null
  // stopCameraMove 方法：执行该对象的stop Camera Move操作并更新或返回所需状态。
  stopCameraMove()
}

onMounted(() => {
  document.addEventListener('fullscreenchange', updateCameraFullscreen)
  document.addEventListener('visibilitychange', stopCameraMoveWhenHidden)
  document.addEventListener('pointerdown', handlePtzOutsidePointerDown)
  window.addEventListener('keydown', handleGlobalPtzKeyDown)
  window.addEventListener('keyup', handleGlobalPtzKeyUp)
  window.addEventListener('blur', stopCameraMoveOnBlur)
})

// 面板只表达要监视哪台中控，真正的 SignalR 订阅由根组件的连接统一管理。
function openTrafficPanel() {
  receiptRailOpen.value = false
  trafficPanelOpen.value = true
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('watchTraffic', controller.value?.id ?? '')
}

// closeTrafficPanel：处理与close Traffic Panel相关的输入并更新或返回调用方所需状态。
function closeTrafficPanel() {
  if (!trafficPanelOpen.value) return
  trafficPanelOpen.value = false
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('watchTraffic', '')
}

// toggleTrafficPanel：切换相应状态并更新派生界面。
function toggleTrafficPanel() {
  if (trafficPanelOpen.value) closeTrafficPanel()
  else openTrafficPanel()
}

// 用户在通讯数据面板点击「清空」时，清除服务端内存中的 traffic 缓存，
// 使关闭再打开面板时不再回填历史报文，然后通知父组件清空前端显示数据。
async function handleClearTraffic() {
  // controllerId 常量：保存关联对象的唯一标识。
  const controllerId = controller.value?.id
  if (controllerId) {
    try {
      await request(`/api/controllers/${controllerId}/traffic`, { method: 'DELETE' })
    } catch {
      // 服务端缓存清除失败不影响前端清除，静默忽略
    }
  }
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('clearTraffic')
}

// toggleReceipts：切换相应状态并更新派生界面。
function toggleReceipts() {
  if (!receiptRailOpen.value && trafficPanelOpen.value) closeTrafficPanel()
  receiptRailOpen.value = !receiptRailOpen.value
}

// 切换教室时通讯面板跟随当前教室的中控，无需重新打开。
watch(
  () => controller.value?.id ?? '',
  (controllerId) => {
    if (trafficPanelOpen.value) emit('watchTraffic', controllerId)
  },
)

watch(canManage, (canView) => {
  if (!canView) closeTrafficPanel()
})

onBeforeUnmount(() => {
  cameraRecordingRequestVersion += 1
  document.removeEventListener('fullscreenchange', updateCameraFullscreen)
  document.removeEventListener('visibilitychange', stopCameraMoveWhenHidden)
  document.removeEventListener('pointerdown', handlePtzOutsidePointerDown)
  window.removeEventListener('keydown', handleGlobalPtzKeyDown)
  window.removeEventListener('keyup', handleGlobalPtzKeyUp)
  window.removeEventListener('blur', stopCameraMoveOnBlur)
  if (cameraRecordingPollTimer !== null) {
    window.clearInterval(cameraRecordingPollTimer)
    cameraRecordingPollTimer = null
  }
  // stopCameraMove 方法：执行该对象的stop Camera Move操作并更新或返回所需状态。
  stopCameraMove()
  if (trafficPanelOpen.value) emit('watchTraffic', '')
})

// filteredRoom：处理与filtered Room相关的输入并更新或返回调用方所需状态。
function filteredRoom(room: Room) {
  return statusFilter.value === 'all' || roomStatus(room) === statusFilter.value
}

// selectRoomFromCascader：处理与select Room From Cascader相关的输入并更新或返回调用方所需状态。
function selectRoomFromCascader(roomId: string) {
  if (roomId) emit('selectRoom', roomId)
}

// roomGroups 常量：根据依赖状态实时派生room Groups。
const roomGroups = computed(() => {
  // visibleRooms 常量：保存待展示或处理的对象集合。
  const visibleRooms = props.rooms
    .filter(filteredRoom)
    .sort((left, right) => collator.compare(left.name, right.name))
  return groupRoomsByBuilding(visibleRooms)
})

// joinOnCount：处理与join On Count相关的输入并更新或返回调用方所需状态。
function joinOnCount(room: Room) {
  return room.controller?.joins.filter((join) => join.stateSnapshot.digitalValue).length ?? 0
}

// joinTotal：处理与join Total相关的输入并更新或返回调用方所需状态。
function joinTotal(room: Room) {
  return room.controller?.joins.length ?? 0
}

// latestReceipts 常量：保存待展示或处理的对象集合。
const latestReceipts = computed(() => {
  // map 常量：按对象键保存查找或聚合状态。
  const map = new Map<string, CommandReceipt>()
  for (const receipt of props.receipts) {
    if (!map.has(receipt.joinId)) map.set(receipt.joinId, receipt)
  }
  return map
})

// receiptFor：处理与receipt For相关的输入并更新或返回调用方所需状态。
function receiptFor(join: JoinMapping) {
  return latestReceipts.value.get(join.id) ?? null
}

// isSending：判断输入是否满足相应条件并返回布尔结果。
function isSending(join: JoinMapping) {
  return receiptFor(join)?.status === 'sending'
}

// 每个控制点只关心最近一次待执行的计划，倒计时随页面时钟刷新。
const joinPlans = computed(() => {
  // plans 常量：保存plans的当前状态或计算值。
  const plans = new Map<string, { name: string; countdown: string }>()
  // nextRun 常量：保存next Run的当前状态或计算值。
  const nextRun = new Map<string, number>()
  for (const schedule of props.schedules) {
    // joinId 常量：保存关联对象的唯一标识。
    const joinId = schedule.joinMapping?.id
    if (!joinId || !schedule.enabled || !schedule.nextRunAtUtc) continue
    // runAt 常量：保存相关事件或状态的时间值。
    const runAt = new Date(schedule.nextRunAtUtc).getTime()
    if (Number.isNaN(runAt)) continue
    // current 常量：保存当前选中项或应用状态。
    const current = nextRun.get(joinId)
    if (current !== undefined && current <= runAt) continue
    nextRun.set(joinId, runAt)
    plans.set(joinId, {
      // name 字段：存放name对应的状态、配置或业务数据。
      name: schedule.name,
      // countdown 字段：存放countdown对应的状态、配置或业务数据。
      countdown: runAt <= props.now.getTime() ? '已到执行时间' : formatRelative(schedule.nextRunAtUtc, props.now.getTime()),
    })
  }
  return plans
})

// planFor：处理与plan For相关的输入并更新或返回调用方所需状态。
function planFor(join: JoinMapping) {
  return joinPlans.value.get(join.id) ?? null
}

// 不可操作时给出唯一、直接的原因，避免用户猜测按钮为什么无效。
function gatingReason(join: JoinMapping): string | null {
  if (!controller.value) return '未接入中控'
  if (!controller.value.enabled) return '中控连接已停用'
  if (!controller.value.isOnline) return '中控离线'
  if (!canOperate.value) return '当前账号只读'
  if (join.enableJoinNumber > 0 && join.enableSnapshot?.digitalValue !== true) return '使能信号未就绪'
  return null
}

// commandDisabled：处理与command Disabled相关的输入并更新或返回调用方所需状态。
function commandDisabled(join: JoinMapping) {
  return gatingReason(join) !== null || isSending(join)
}

// hubBanner 常量：根据依赖状态实时派生hub Banner。
const hubBanner = computed(() => {
  if (props.hubState === 'disconnected') {
    return {
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'danger' as FeedbackTone,
      // title 字段：存放title对应的状态、配置或业务数据。
      title: '实时同步已断开，当前状态可能滞后',
      // detail 字段：存放detail对应的状态、配置或业务数据。
      detail: props.lastHubEventAt
        ? `最后一次实时事件在 ${formatRelative(props.lastHubEventAt, props.now.getTime())}。可刷新快照，或检查网络后等待重连。`
        : '尚未收到任何实时事件。可刷新快照获取最新状态。',
    }
  }
  if (props.hubState === 'connecting') {
    return {
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'info' as FeedbackTone,
      // title 字段：存放title对应的状态、配置或业务数据。
      title: '正在建立实时连接',
      // detail 字段：存放detail对应的状态、配置或业务数据。
      detail: '连接完成前，控制点状态可能延迟更新。',
    }
  }
  return null
})

// 回执状态的唯一定义来源：文案与色调都从这里取。
const receiptMeta = (status: ReceiptStatus) =>
  receiptStatuses.find((item) => item.value === status) ?? receiptStatuses[0]

// receiptTone：处理与receipt Tone相关的输入并更新或返回调用方所需状态。
function receiptTone(status: CommandReceipt['status']): FeedbackTone {
  return receiptMeta(status).tone
}

// receiptLabel：处理与receipt Label相关的输入并更新或返回调用方所需状态。
function receiptLabel(status: CommandReceipt['status']) {
  return receiptMeta(status).label
}

// copyValue：处理与copy Value相关的输入并更新或返回调用方所需状态。
async function copyValue(value: string, label: string) {
  // notice 常量：保存notice的当前状态或计算值。
  const notice = await copyTextNotice(value, label)
  // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
  showToast(notice.message, notice.isError)
}

// roomMenuItems：处理与room Menu Items相关的输入并更新或返回调用方所需状态。
function roomMenuItems(room: Room): MenuItem[] {
  // controller 常量：保存controller的当前状态或计算值。
  const controller = room.controller
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'open',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '切换到该教室',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'operate',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => emit('selectRoom', room.id),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy-room',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制教室信息',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(roomLocationLabel(room, ' / '), '教室信息'),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy-address',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: controller ? '复制中控地址' : '尚未接入中控',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'connection',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !controller,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => {
        if (controller) void copyValue(`${controller.host}:${controller.port} · IPID ${controller.ipid}`, '中控地址')
      },
    },
    menuSeparator('sep-config'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'configure',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '打开中控配置',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'settings',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canManage.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => emit('openSettings', 'controllers', room.id),
    },
  ]
}

// joinMenuItems：处理与join Menu Items相关的输入并更新或返回调用方所需状态。
function joinMenuItems(join: JoinMapping): MenuItem[] {
  // room 常量：保存room的当前状态或计算值。
  const room = selectedRoom.value
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'send',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '下发该指令',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'play',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: commandDisabled(join) || !room,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => {
        if (room) emit('sendCommand', room, join)
      },
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'schedule',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '安排定时任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'automation',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !room || !canOperate.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => {
        if (room) emit('scheduleCommand', room, join)
      },
    },
    menuSeparator('sep-join'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy-joins',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制 Join 编号',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(
        `发送 ${join.sendJoinNumber} · 状态 ${join.stateJoinNumber || '—'} · 使能 ${join.enableJoinNumber || '—'}`,
        'Join 编号',
      ),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'receipts',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '打开操作回执',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'inbox',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => { receiptRailOpen.value = true },
    },
  ]
}

// contextKey 常量：保存context Key的响应式界面状态。
const contextKey = ref('')

// roomMenuLabel：处理与room Menu Label相关的输入并更新或返回调用方所需状态。
function roomMenuLabel(room: Room) {
  return `教室 ${room.name} 快捷操作`
}
</script>

<template>
  <div class="workspace-inner">
    <div class="operate-layout">
      <aside v-if="rooms.length" class="panel room-finder" aria-label="选择教室">
        <strong class="panel-head">选择教室</strong>
        <div class="room-finder-head">
          <RoomCascader stacked select-room :rooms="rooms" :model-value="selectedRoomId"
            @update:model-value="selectRoomFromCascader" />
        </div>

        <RoomTree :groups="roomGroups" :selected-id="selectedRoomId" label="教室列表" :menu-items="roomMenuItems"
          :menu-label="roomMenuLabel" @select="emit('selectRoom', $event)">
          <template #status="{ room }">
            <span class="dot" :class="{
              'is-online': roomStatus(room) === 'online',
              'is-offline': roomStatus(room) === 'offline',
              'is-unknown': roomStatus(room) === 'unconfigured',
            }"></span>
          </template>
          <template #meta="{ room }">{{ joinOnCount(room) }}/{{ joinTotal(room) }}</template>
        </RoomTree>
      </aside>

      <main class="operate-main">
        <EmptyState v-if="!rooms.length" icon="room" title="还没有教室" description="先由管理员创建教室并接入中控，之后才能下发指令。">
          <button v-if="canManage" type="button" class="btn btn-outline empty-action"
            @click="emit('openSettings', 'rooms', '')">
            去添加教室
          </button>
        </EmptyState>

        <EmptyState v-else-if="!selectedRoom" icon="room" title="选择一间教室开始操作" description="从左侧列表按楼栋或搜索定位教室。" />

        <template v-else>
          <section :key="selectedRoom.id" class="room-hero bg-gradient-hero" aria-label="教室状态">
            <div class="room-hero-title">
              <span class="eyebrow room-hero-location">
                {{ buildingOf(selectedRoom) }} / {{ floorOf(selectedRoom) }}
              </span>
              <h1>{{ selectedRoom.name }}</h1>
            </div>
            <div>
              <div class="room-hero-meta">
                <span class="meta-item">
                  <StatusPill :tone="controller ? (controller.isOnline ? 'success' : 'danger') : 'warning'"
                    :label="controller ? (controller.isOnline ? '中控在线' : '中控离线') : '未接入中控'" dot
                    :pulse="controller?.isOnline" />
                  <StatusPill v-if="hubState === 'connected'" tone="success"
                    :label="lastHubEventAt ? `实时事件 ${formatRelative(lastHubEventAt, now.getTime())}` : '实时同步正常'" dot />
                  <StatusPill v-else-if="hubState === 'connecting'" tone="warning" label="实时连接中" dot pulse />
                  <StatusPill v-else tone="danger" label="实时同步断开" dot />
                </span>
                <template v-if="controller">
                  <span class="meta-item mono">{{ controller.name }} {{ controller.host }}:{{ controller.port }} IPID {{
                    controller.ipid }}</span>
                </template>
                <span v-else class="meta-item">状态不可知，等待接入中控</span>
              </div>
              <div class="room-hero-actions">
                <button v-if="canManage" type="button" class="btn btn-outline btn-sm"
                  @click="emit('openSettings', 'controllers', selectedRoom.id)">
                  <UiIcon name="settings" :size="15" />中控配置
                </button>
                <button v-if="canViewTraffic" type="button" class="btn btn-outline btn-sm"
                  :class="{ 'is-active': trafficPanelOpen }" :aria-expanded="trafficPanelOpen"
                  aria-controls="operate-traffic" :title="trafficPanelOpen ? '关闭通讯数据' : '打开通讯数据'"
                  @click="toggleTrafficPanel">
                  <UiIcon name="terminal" :size="15" />通讯数据
                </button>
                <button v-if="canViewTraffic" type="button" class="btn btn-outline btn-sm"
                  :class="{ 'is-active': receiptRailOpen }" :aria-expanded="receiptRailOpen"
                  aria-controls="operate-receipts" :title="receiptRailOpen ? '收起操作回执' : '展开操作回执'"
                  @click="toggleReceipts">
                  <UiIcon name="inbox" :size="16" />操作回执
                  <span v-if="receiptsCount" :key="receipts.length" class="btn-count"
                    :class="{ 'is-danger': failedReceiptCount > 0 }">{{ receiptsCount }}</span>
                </button>
              </div>

            </div>
          </section>

          <div v-if="hubBanner" class="banner" :class="`is-${hubBanner.tone}`" role="status">
            <UiIcon :name="hubBanner.tone === 'danger' ? 'alert' : 'connection'" :size="16" />
            <div>
              <strong>{{ hubBanner.title }}</strong>
              <p>{{ hubBanner.detail }}</p>
            </div>
          </div>

          <div v-if="!controller" class="banner is-warning" role="status">
            <UiIcon name="connection" :size="16" />
            <div>
              <strong>这间教室尚未接入中控</strong>
              <p>
                {{ canManage ? '配置地址、端口与 IPID 后，后台会自动连接并同步 Join 状态。' : '请联系管理员完成中控接入。' }}
              </p>
            </div>
            <button v-if="canManage" type="button" class="btn btn-outline btn-sm"
              @click="emit('openSettings', 'controllers', selectedRoom.id)">
              去接入
            </button>
          </div>

          <div v-else-if="!controller.isOnline" class="banner is-danger" role="alert">
            <UiIcon name="alert" :size="16" />
            <div>
              <strong>中控离线，指令无法下发</strong>
              <p>
                <template v-if="controller.lastError">连接错误：{{ controller.lastError }}</template>
                <template v-else>请检查电源、网络与连接配置后刷新快照。</template>
              </p>
            </div>
          </div>
          <div class="operate-panel" :class="{ 'is-rail-open': receiptRailOpen, 'is-traffic-open': trafficPanelOpen }">
            <section class="panel operate-panel" aria-label="设备控制">
              <div v-if="joins.length" class="panel-body control-stage" :class="{ 'no-camera': !camera }">
                <!-- 视频区：MediaMTX 将 RTSP 转为 WebRTC 后提供播放页。 -->
                <figure v-if="camera" class="control-video" aria-label="教室视频画面">
                  <div ref="cameraFrame" class="control-video-frame has-camera"
                    :class="{ 'is-error': cameraError || mediaMtxState !== 'available' }">
                    <iframe v-if="mediaMtxState === 'available'" :key="cameraStreamKey" class="control-video-stream"
                      :src="cameraStreamSrc" :title="`${selectedRoom.name} 摄像头画面`"
                      allow="autoplay; fullscreen; picture-in-picture" allowfullscreen referrerpolicy="no-referrer"
                      @error="cameraError = true" @load="cameraError = false" />
                    <div v-if="cameraPtzPanelOpen" class="camera-ptz-dismiss-layer" aria-hidden="true" />
                    <span v-if="mediaMtxState !== 'available'" class="control-video-empty" role="status">
                      <UiIcon name="video" :size="26" />
                      <strong>{{ mediaMtxState === 'unavailable' ? '视频服务暂不可用' : '无法确认视频服务状态' }}</strong>
                      <span>{{ mediaMtxState === 'unavailable'
                        ? '请联系管理员检查 MediaMTX 服务，恢复后将自动重新连接。'
                        : '请检查平台连接，服务恢复后将自动重新连接。' }}</span>
                    </span>
                    <span v-else-if="cameraError" class="control-video-empty">
                      <UiIcon name="video" :size="26" />
                      <strong>摄像头画面无法显示</strong>
                      <span>请确认摄像头 RTSP 地址、账号密码以及 MediaMTX 服务状态。</span>
                      <button type="button" class="btn btn-outline btn-sm" @click="reloadCamera">
                        重新连接
                      </button>
                    </span>
                    <div class="control-video-toolbar">
                      <span class="control-video-caption">{{ selectedRoom.name }}</span>
                      <button v-if="camera && canOperate && mediaMtxState === 'available' && !cameraError" type="button"
                        class="control-video-retry" :class="{ 'is-recording': cameraRecordingStatus?.isRecording }"
                        :title="cameraRecordingStatus?.isRecording ? '停止录像' : '开始录像'"
                        :aria-label="cameraRecordingStatus?.isRecording ? '停止录像' : '开始录像'"
                        :disabled="cameraRecordingBusy || !cameraRecordingStatus"
                        @click="cameraRecordingStatus?.isRecording ? stopCameraRecording() : startCameraRecording()">
                        <UiIcon :name="cameraRecordingStatus?.isRecording ? 'stop' : 'video'" :size="14" />
                      </button>
                      <button v-if="cameraPtzSupported && canOperate" type="button"
                        ref="cameraPtzToggle" class="control-video-retry camera-ptz-toggle"
                        :class="{ 'is-active': cameraPtzPanelOpen }"
                        title="云台控制（方向键移动，+/- 缩放，Esc 关闭）" aria-label="云台控制" aria-controls="camera-ptz-panel"
                        :aria-expanded="cameraPtzPanelOpen" @click="toggleCameraPtzPanel">
                        <UiIcon name="ptz" :size="16" />
                      </button>
                      <button v-if="camera && mediaMtxState === 'available' && !cameraError" type="button"
                        class="control-video-retry" title="重新连接摄像头" aria-label="重新连接摄像头" @click="reloadCamera">
                        <UiIcon name="refresh" :size="14" />
                      </button>
                      <button v-if="camera && (isCameraFullscreen || (mediaMtxState === 'available' && !cameraError))"
                        type="button" class="control-video-retry" :title="isCameraFullscreen ? '退出全屏' : '全屏播放'"
                        :aria-label="isCameraFullscreen ? '退出全屏' : '全屏播放'" @click="toggleCameraFullscreen">
                        <UiIcon :name="isCameraFullscreen ? 'minimize' : 'maximize'" :size="14" />
                      </button>
                      <Transition name="camera-ptz-panel">
                        <div v-if="cameraPtzSupported && canOperate && cameraPtzPanelOpen" id="camera-ptz-panel"
                          ref="cameraPtzPanel" class="camera-ptz-control" role="group" aria-label="摄像头 PTZ 控制">
                          <div class="camera-ptz-pad">
                            <button type="button" aria-label="摄像头上移" @pointerdown.prevent="startCameraMove('Up')"
                              :class="{ 'is-pressed': activePtzDirection === 'Up' }" @pointerup="stopCameraMove()"
                              @pointerleave="stopCameraMove()" @pointercancel="stopCameraMove()"
                              @keydown="handlePtzKeyDown($event, 'Up')" @keyup="handlePtzKeyUp">
                              <UiIcon name="chevron-up" :size="18" />
                            </button>
                            <button type="button" aria-label="摄像头左移" @pointerdown.prevent="startCameraMove('Left')"
                              :class="{ 'is-pressed': activePtzDirection === 'Left' }" @pointerup="stopCameraMove()"
                              @pointerleave="stopCameraMove()" @pointercancel="stopCameraMove()"
                              @keydown="handlePtzKeyDown($event, 'Left')" @keyup="handlePtzKeyUp">
                              <UiIcon name="chevron-left" :size="18" />
                            </button>
                            <button type="button" aria-label="停止摄像头移动" @pointerdown.prevent="stopCameraMove(true)"
                              @click="$event.detail === 0 && stopCameraMove(true)">
                              <UiIcon name="stop" :size="13" />
                            </button>
                            <button type="button" aria-label="摄像头右移" @pointerdown.prevent="startCameraMove('Right')"
                              :class="{ 'is-pressed': activePtzDirection === 'Right' }" @pointerup="stopCameraMove()"
                              @pointerleave="stopCameraMove()" @pointercancel="stopCameraMove()"
                              @keydown="handlePtzKeyDown($event, 'Right')" @keyup="handlePtzKeyUp">
                              <UiIcon name="chevron-right" :size="18" />
                            </button>
                            <button type="button" aria-label="摄像头下移" @pointerdown.prevent="startCameraMove('Down')"
                              :class="{ 'is-pressed': activePtzDirection === 'Down' }" @pointerup="stopCameraMove()"
                              @pointerleave="stopCameraMove()" @pointercancel="stopCameraMove()"
                              @keydown="handlePtzKeyDown($event, 'Down')" @keyup="handlePtzKeyUp">
                              <UiIcon name="chevron-down" :size="18" />
                            </button>
                          </div>
                          <div class="camera-ptz-zoom">
                            <button type="button" aria-label="摄像头放大" @pointerdown.prevent="startCameraMove('ZoomIn')"
                              :class="{ 'is-pressed': activePtzDirection === 'ZoomIn' }" @pointerup="stopCameraMove()"
                              @pointerleave="stopCameraMove()" @pointercancel="stopCameraMove()"
                              @keydown="handlePtzKeyDown($event, 'ZoomIn')" @keyup="handlePtzKeyUp">
                              <UiIcon name="zoom-in" :size="16" />
                            </button>
                            <button type="button" aria-label="摄像头缩小" @pointerdown.prevent="startCameraMove('ZoomOut')"
                              :class="{ 'is-pressed': activePtzDirection === 'ZoomOut' }" @pointerup="stopCameraMove()"
                              @pointerleave="stopCameraMove()" @pointercancel="stopCameraMove()"
                              @keydown="handlePtzKeyDown($event, 'ZoomOut')" @keyup="handlePtzKeyUp">
                              <UiIcon name="zoom-out" :size="16" />
                            </button>
                          </div>
                          <div class="camera-ptz-presets" role="group" aria-label="摄像头预置位">
                            <button v-for="preset in 6" :key="preset" type="button" :disabled="cameraPtzPresetBusy"
                              :class="{ 'is-saving': cameraPtzPresetSaveMode, 'is-pressed': activePtzPreset === preset }"
                              :aria-label="`${cameraPtzPresetSaveMode ? '保存' : '调用'}预置位 ${preset}`"
                              :title="cameraPtzPresetSaveMode ? `保存当前位置到预置位 ${preset}（覆盖原有位置）` : `调用预置位 ${preset}`"
                              @click="useCameraPreset(preset)">{{ preset }}</button>
                          </div>
                          <div class="camera-ptz-save" role="group" aria-label="摄像头保存预置位">
                            <button type="button" class="camera-ptz-preset-save"
                              :class="{ 'is-active': cameraPtzPresetSaveMode }" :disabled="cameraPtzPresetBusy"
                              aria-label="保存预置位模式" :aria-pressed="cameraPtzPresetSaveMode"
                              title="保存模式：开启后点击编号，保存当前位置并覆盖原有预置位"
                              @click="cameraPtzPresetSaveMode = !cameraPtzPresetSaveMode">
                              <UiIcon name="save" :size="15" />
                            </button>
                          </div>
                        </div>
                      </Transition>
                    </div>
                  </div>
                </figure>

                <!-- 控制点按后端排序（SortOrder）排列；配置摄像头时与视频并排显示。 -->
                <div class="control-buttons">
                  <div class="command-list">
                    <ContextMenu v-for="join in joins" :key="join.id" :items="joinMenuItems(join)"
                      :label="`控制点 ${join.name} 快捷操作`" @open-change="contextKey = $event ? `join-${join.id}` : ''">
                      <article class="command-card" :class="{
                        'is-on': join.stateSnapshot.digitalValue,
                        'is-disabled': gatingReason(join) !== null,
                        'is-sending': isSending(join),
                        'is-context-target': contextKey === `join-${join.id}`,
                      }">
                        <button type="button" class="command-main" :disabled="commandDisabled(join)"
                          :title="gatingReason(join) ?? `发送「${join.name}」指令\n发送数字Join： ${join.sendJoinNumber}\n状态数字Join： ${join.stateJoinNumber}\n使能数字Join： ${join.enableJoinNumber}`"
                          @click="emit('sendCommand', selectedRoom, join)">
                          <div class="command-top">
                            <span class="command-name">{{ join.name }}</span>
                            <span class="command-right">
                              <span v-if="join.showConfirmationPopup" class="command-guard" title="下发前需二次确认"
                                aria-label="下发前需二次确认">
                                <UiIcon name="alert" :size="13" />
                              </span>
                            </span>
                          </div>
                          <div class="command-foot">
                            <span v-if="planFor(join)" class="command-plan"
                              :title="`${planFor(join)?.name} · ${planFor(join)?.countdown}`">
                              <span class="command-plan-time">{{ planFor(join)?.countdown }}</span>
                              <span class="command-plan-name">{{ planFor(join)?.name }}</span>
                            </span>
                            <span v-else class="command-plan is-empty">无定时任务</span>

                            <span v-if="planFor(join)" class="command-schedule">
                              <UiIcon name="clock" :size="12" />
                            </span>
                          </div>
                        </button>

                      </article>
                    </ContextMenu>
                  </div>
                </div>
              </div>
              <EmptyState v-else icon="bolt" title="这间教室还没有控制点"
                :description="controller ? '在中控配置中添加发送、状态与使能 Join 映射后，即可在此下发指令。' : '先完成中控接入，再添加控制点。'">
                <button v-if="canManage" type="button" class="btn btn-primary empty-action"
                  @click="emit('openSettings', 'controllers', selectedRoom.id)">
                  添加控制点
                </button>
              </EmptyState>
            </section>
            <Transition name="operate-rail">
              <aside v-if="receiptRailOpen" id="operate-receipts" class="panel receipt-rail" aria-label="操作回执">
                <header class="panel-head">
                  <div class="panel-head-copy">
                    <p class="eyebrow">可追踪反馈</p>
                    <h2>操作回执</h2>
                  </div>
                  <div class="receipt-rail-actions">
                    <button v-if="receiptsCount && selectedRoom" type="button" class="btn btn-ghost btn-sm"
                      title="清空当前会话回执" @click="emit('clearReceipts', selectedRoom.id)">
                      清空
                    </button>
                    <button type="button" class="btn btn-ghost btn-sm receipt-rail-close" title="收起操作回执"
                      aria-label="收起操作回执" @click="receiptRailOpen = false">
                      <UiIcon name="x" :size="14" />
                    </button>
                  </div>
                </header>

                <div v-if="receipts.length" class="receipt-list">
                  <TransitionGroup name="receipt" appear>
                    <template v-for="receipt in receipts" :key="receipt.id">
                      <article v-if="receipt.roomId === selectedRoomId" class="receipt">
                        <span class="dot receipt-dot" :class="`is-${receiptTone(receipt.status)}`"></span>
                        <div class="receipt-copy">
                          <strong>{{ receipt.roomName }}</strong>
                          <div class="receipt-meta">
                            <span>{{ receipt.joinName }}</span>
                            <StatusPill :tone="receiptTone(receipt.status)" :label="receiptLabel(receipt.status)" />
                            <span class="tabular">{{ formatClock(receipt.at) }}</span>
                          </div>
                          <p v-if="receipt.message" class="receipt-error">{{ receipt.message }}</p>
                        </div>
                      </article>
                    </template>
                  </TransitionGroup>
                </div>
                <EmptyState v-else icon="inbox" title="本会话尚无回执" description="发送指令后，这里会显示发送中、已发送或失败原因。" />

                <p class="receipt-rail-foot">
                  本次浏览会话内的下发结果，按时间倒序，用于即时核对。服务端审计记录可在「操作记录」中查询。
                </p>
              </aside>
            </Transition>

            <Transition name="operate-rail">
              <ControllerTrafficPanel v-if="trafficPanelOpen" :controller="controller" :entries="trafficEntries"
                :loading="trafficLoading" :error="trafficError" @close="closeTrafficPanel"
                @clear="handleClearTraffic" />
            </Transition>
          </div>
        </template>
      </main>

    </div>
  </div>
</template>
