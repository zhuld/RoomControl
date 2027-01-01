<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { formatClock, formatRelative } from '../../lib/format'
import { readJson, request, toErrorMessage } from '../../api'
import { useConfirm } from '../../lib/confirm'
import {
  buildingOf,
  collator,
  controllerAddress,
  floorOf,
  groupRoomsByBuilding,
  roomLocationLabel,
  roomStatus,
  type StatusFilter,
} from '../../lib/rooms'
import { receiptStatuses } from '../../types'
import { copyTextNotice } from '../../lib/clipboard'
import { cameraDisplayName, isRecordingInterrupted, roomCameras } from '../../lib/camera'
import { useCameraAudio } from '../../composables/useCameraAudio'
import { useCameraPtzCapability } from '../../composables/useCameraPtzCapability'
import {
  createCameraWhepPlayer,
  type CameraPlaybackError,
  type CameraPlaybackPhase,
  type CameraWhepPlayer,
} from '../../lib/whep'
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
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 教室操作按「定位 → 确认状态 → 下发 → 查看回执」组织，不隐藏任何失效原因。
const props = defineProps<{
  rooms: Room[]
  selectedRoomId: string
  currentUser: CurrentUser | null
  hubState: 'connecting' | 'connected' | 'disconnected'
  mediaMtxState: MediaMtxState
  lastHubEventAt: string | null
  receipts: CommandReceipt[]
  schedules: Schedule[]
  now: Date
  trafficEntries: ControllerTrafficEntry[]
  trafficLoading: boolean
  trafficError: string
}>()

const emit = defineEmits<{
  selectRoom: [roomId: string]
  sendCommand: [room: Room, join: JoinMapping]
  scheduleCommand: [room: Room, join: JoinMapping]
  openSettings: [section: SettingsSection, roomId: string]
  clearReceipts: [roomId: string]
  watchTraffic: [controllerId: string]
  clearTraffic: []
}>()

// 左侧教室树的状态筛选。
const statusFilter = ref<StatusFilter>('all')
// 回执列表默认收起，避免长期占用操作区；顶部按钮随时展开。
const receiptRailOpen = ref(false)
// 通讯数据同为可展开侧栏，与操作回执互斥，避免主操作区被两列同时压缩。
const trafficPanelOpen = ref(false)

// 观看员只读；操作员与管理员可下发指令。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')
// 仅管理员可进入中控配置与通讯监视。
const canManage = computed(() => props.currentUser?.role === 'admin')
// 本会话全部失败回执数，用于在「操作回执」按钮上显示风险标记。
const failedReceiptCount = computed(
  () => props.receipts.filter((receipt) => receipt.status === 'failed').length,
)
// 当前教室的回执条数，显示在按钮角标。
const receiptsCount = computed(() => props.receipts.filter((receipt) => receipt.roomId === props.selectedRoomId).length)

const selectedRoom = computed(
  () => props.rooms.find((room) => room.id === props.selectedRoomId) ?? null,
)
const controller = computed(() => selectedRoom.value?.controller ?? null)
const joins = computed(() => controller.value?.joins ?? [])
const canViewTraffic = computed(() => canManage.value && controller.value !== null)

// 教室可接入多路摄像头，操作台通过切换栏选择当前查看的摄像头。
const cameras = computed(() => roomCameras(selectedRoom.value))
const activeCameraId = ref('')
const activeCameraIndex = computed(() => {
  const index = cameras.value.findIndex((item) => item.id === activeCameraId.value)
  return index >= 0 ? index : 0
})
const activeCamera = computed(
  () => cameras.value.find((item) => item.id === activeCameraId.value) ?? cameras.value[0] ?? null,
)
// 摄像头下拉选项：多路摄像头时在视频框内通过下拉框切换当前画面。
const cameraSwitchOptions = computed(() => cameras.value.map((camera, index) => ({
  value: camera.id || `camera-${index}`,
  label: cameraDisplayName(camera, index),
})))
const activeCameraSelectValue = computed(() => {
  const camera = activeCamera.value
  if (!camera) return ''
  return camera.id || `camera-${activeCameraIndex.value}`
})
function selectCameraOption(value: string) {
  const index = cameraSwitchOptions.value.findIndex((option) => option.value === value)
  if (index >= 0) activeCameraId.value = cameras.value[index]?.id || ''
}
// 构造指定摄像头（未提供 ID 时回退旧版教室单摄像头路由）的接口前缀。
function cameraBasePath(roomId: string, cameraId?: string) {
  return cameraId ? `/api/rooms/${roomId}/cameras/${cameraId}` : `/api/rooms/${roomId}/camera`
}
// 当前教室活动摄像头的 WHEP 代理地址；同源请求无需暴露 MediaMTX 地址与播放令牌。
const cameraWhepUrl = computed(() => {
  if (!selectedRoom.value || !activeCamera.value) return ''
  return activeCamera.value.id
    ? activeCamera.value.cameraWebRtcUrl || `/api/rooms/${selectedRoom.value.id}/cameras/${activeCamera.value.id}/whep`
    : activeCamera.value.cameraWebRtcUrl
})
// 视频元素引用与 WebRTC 播放器实例。
const videoEl = ref<HTMLVideoElement | null>(null)
const { muted: cameraMuted, reset: resetCameraAudio, toggle: toggleCameraAudio } = useCameraAudio(
  () => videoEl.value,
  () => showToast('无法开启摄像头声音，请检查浏览器播放权限后重试。', true),
)
let cameraPlayer: CameraWhepPlayer | null = null
let cameraPlayerVideo: HTMLVideoElement | null = null
// 播放阶段与重置后仍保留的错误详情。
const cameraPlaybackState = ref<CameraPlaybackPhase>('idle')
const cameraErrorInfo = ref<CameraPlaybackError | null>(null)
// 仅在浏览器端挂载后才允许启动播放，避免 SSR 访问 WebRTC API。
let cameraPlaybackMounted = false
// 摄像头是否支持 PTZ（由能力探测接口返回）。
const { supported: cameraPtzSupported, probe: probePtz, reset: resetPtzProbe } =
  useCameraPtzCapability()
// 云台控制面板是否展开。
const cameraPtzPanelOpen = ref(false)
// 预置位处于「保存模式」时为 true，否则点击编号为调用。
const cameraPtzPresetSaveMode = ref(false)
// 预置位保存/调用请求进行中，防止重复提交。
const cameraPtzPresetBusy = ref(false)
// 键盘/点击操作中的预置位编号，用于按压态高亮。
const activePtzPreset = ref<number | null>(null)
// 最近一次保存成功的预置位编号，用于短暂显示明显的成功反馈。
const savedPtzPreset = ref<number | null>(null)
let savedPtzPresetTimer: number | null = null
// 云台面板切换按钮与面板元素引用，用于点击外部关闭判定。
const cameraPtzToggle = ref<HTMLElement | null>(null)
const cameraPtzPanel = ref<HTMLElement | null>(null)
// 视频容器引用，用于全屏 API。
const cameraFrame = ref<HTMLElement | null>(null)
// 视频容器当前是否处于全屏。
const isCameraFullscreen = ref(false)
// 当前教室的录像状态（含活动录像与会话列表）。
const cameraRecordingStatus = ref<CameraRecordingStatus | null>(null)
// 开始/停止录像请求进行中。
const cameraRecordingBusy = ref(false)
// 开始/停止录像的二次确认弹层。
const confirmStartCameraRecording = useConfirm({ title: '开始录像', actionLabel: '开始录像' })
const confirmStopCameraRecording = useConfirm({ title: '停止录像', actionLabel: '停止录像', tone: 'danger' })
// 录像进行中时的状态轮询定时器（3 秒）。
let cameraRecordingPollTimer: number | null = null
// 录像状态请求版本号，切换教室或操作后丢弃过期响应。
let cameraRecordingRequestVersion = 0
// 当前按下的云台移动方向；null 表示未移动。
const activePtzDirection = ref<CameraPtzDirection | null>(null)
// 发起云台移动时所在教室与摄像头 ID，停止时据此发送对应停止指令。
let activePtzRoomId = ''
let activePtzCameraId = ''
// 云台开始、停止、续发请求的 Promise，用于串行化「先等开始/续发完成再发停止」。
let ptzStartTask: Promise<void> | null = null
let ptzStopTask: Promise<void> | null = null
let ptzRefreshTask: Promise<void> | null = null
// 持续移动时每 3 秒续发一次保持移动的报文。
let ptzRefreshTimer: number | null = null
// 播放器状态回调：连接中/播放中/自动播放被阻止/失败都同步到界面。
function handleCameraPlaybackState(phase: CameraPlaybackPhase, error?: CameraPlaybackError) {
  cameraPlaybackState.value = phase
  cameraErrorInfo.value = phase === 'error' ? error ?? null : null
}

// 停止当前播放并清理 MediaMTX WHEP 会话。
function stopCameraPlayback() {
  cameraPlayer?.stop()
  cameraPlayer = null
  cameraPlayerVideo = null
  cameraPlaybackState.value = 'idle'
  cameraErrorInfo.value = null
}

// 根据教室、摄像头配置与媒体服务状态启动或停止播放。
async function startCameraPlayback() {
  if (!cameraPlaybackMounted) return
  if (!selectedRoom.value || !activeCamera.value || props.mediaMtxState !== 'available') {
    stopCameraPlayback()
    return
  }
  await nextTick()
  const video = videoEl.value
  if (!video) return
  if (cameraPlayer && cameraPlayerVideo !== video) {
    cameraPlayer.stop()
    cameraPlayer = null
  }
  if (!cameraPlayer) {
    cameraPlayer = createCameraWhepPlayer(video, { onState: handleCameraPlaybackState })
    cameraPlayerVideo = video
  }
  cameraPlaybackState.value = 'connecting'
  cameraErrorInfo.value = null
  cameraPlayer.start(cameraWhepUrl.value)
}

// 切换教室时重置为默认首个摄像头，停止云台动作，并清空上一个教室的视频状态、能力与录像状态。
watch(
  () => props.selectedRoomId,
  () => {
    activeCameraId.value = ''
    stopCameraMove()
    stopCameraPlayback()
    resetPtzProbe()
    cameraRecordingRequestVersion += 1
    cameraRecordingStatus.value = null
  },
)

// 切换教室、切换摄像头或媒体服务恢复后重新建立播放连接；服务不可用时保持占位提示。
watch(
  [() => props.selectedRoomId, () => activeCameraId.value, () => cameraWhepUrl.value, () => props.mediaMtxState],
  () => {
    resetCameraAudio()
    if (cameraPlaybackMounted) void startCameraPlayback()
  },
  { flush: 'post' },
)

// 切换教室、切换摄像头或摄像头配置变化时关闭云台面板，重新探测 PTZ 支持并刷新录像状态。
watch(
  [() => props.selectedRoomId, () => activeCamera.value, canOperate],
  async ([roomId, selectedCamera, operable], previous) => {
    stopCameraMove()
    const [previousRoomId, previousCamera] = previous ?? []
    if (!operable || roomId !== previousRoomId ||
      selectedCamera?.id !== previousCamera?.id ||
      selectedCamera?.cameraRtspUrl !== previousCamera?.cameraRtspUrl ||
      selectedCamera?.cameraUsername !== previousCamera?.cameraUsername ||
      selectedCamera?.cameraWebRtcUrl !== previousCamera?.cameraWebRtcUrl) {
      cameraPtzPanelOpen.value = false
      cameraPtzPresetSaveMode.value = false
    }
    resetPtzProbe()
    if (!selectedCamera || !operable) {
      cameraRecordingStatus.value = null
      return
    }
    void refreshCameraRecordings(roomId)

    if (await probePtz(`${cameraBasePath(roomId, selectedCamera.id)}/ptz-capability`)) {
      if (!cameraPtzSupported.value) cameraPtzPanelOpen.value = false
    }
  },
  { immediate: true },
)

// 重新连接：递增播放器代次会关闭旧会话并重新发起 WHEP 请求。
function reloadCamera() {
  void startCameraPlayback()
}

// 浏览器阻止自动播放时，由用户手势恢复播放。
function resumeCameraPlayback() {
  void cameraPlayer?.resume()
}

// 读取当前教室录像状态；若活动录像中途消失则提示中断。轮询与切换教室都会调用。
async function refreshCameraRecordings(roomId = selectedRoom.value?.id ?? '') {
  if (cameraRecordingBusy.value) return
  const version = ++cameraRecordingRequestVersion
  if (!roomId) {
    cameraRecordingStatus.value = null
    return
  }
  try {
    const status = await readJson<CameraRecordingStatus>(
      `/api/rooms/${roomId}/camera/recordings`,
    )
    if (version === cameraRecordingRequestVersion && selectedRoom.value?.id === roomId) {
      if (isRecordingInterrupted(cameraRecordingStatus.value?.activeRecordingId, status.items)) {
        showToast(`${selectedRoom.value.name}：录像已中断，请检查视频服务；已保存的片段可在录像列表中查看。`, true)
      }
      cameraRecordingStatus.value = status
    }
  } catch (error) {
    if (version === cameraRecordingRequestVersion && selectedRoom.value?.id === roomId) {
      cameraRecordingStatus.value = null
      showToast(`获取录像状态失败：${toErrorMessage(error)}`, true)
    }
  }
}

// 二次确认后在当前教室开始录像；确认期间可能切换教室，因此请求前再次校验目标教室与状态。
async function startCameraRecording() {
  const room = selectedRoom.value
  if (!room || cameraRecordingBusy.value || cameraRecordingStatus.value?.isRecording) return
  if (!(await confirmStartCameraRecording(`确定开始「${room.name}」的录像吗？`))) return
  if (selectedRoom.value?.id !== room.id || cameraRecordingBusy.value || cameraRecordingStatus.value?.isRecording) return
  cameraRecordingRequestVersion += 1
  cameraRecordingBusy.value = true
  try {
    const cameraId = activeCamera.value?.id
    const startUrl = cameraId
      ? `/api/rooms/${room.id}/cameras/${cameraId}/recordings/start`
      : `/api/rooms/${room.id}/camera/recordings/start`
    const response = await request(startUrl, { method: 'POST' })
    const status = await response.json() as CameraRecordingStatus
    if (selectedRoom.value?.id === room.id) cameraRecordingStatus.value = status
    showToast(`${room.name}：录像已开始。`, false)
  } catch (error) {
    showToast(`开始录像失败：${toErrorMessage(error)}`, true)
  } finally {
    cameraRecordingBusy.value = false
    if (selectedRoom.value?.id !== room.id) void refreshCameraRecordings()
  }
}

// 二次确认后停止当前录像；校验活动录像 ID 未变化，避免误停另一段录像。
async function stopCameraRecording() {
  const room = selectedRoom.value
  if (!room || cameraRecordingBusy.value || !cameraRecordingStatus.value?.isRecording) return
  const activeRecordingId = cameraRecordingStatus.value.activeRecordingId
  if (!(await confirmStopCameraRecording(`确定停止「${room.name}」的录像吗？已录制的片段将保存。`))) return
  if (selectedRoom.value?.id !== room.id || cameraRecordingBusy.value ||
    !cameraRecordingStatus.value?.isRecording || cameraRecordingStatus.value.activeRecordingId !== activeRecordingId) return
  cameraRecordingRequestVersion += 1
  cameraRecordingBusy.value = true
  try {
    const response = await request(`/api/rooms/${room.id}/camera/recordings/stop`, { method: 'POST' })
    const status = await response.json() as CameraRecordingStatus
    if (selectedRoom.value?.id === room.id) cameraRecordingStatus.value = status
    if (isRecordingInterrupted(activeRecordingId, status.items)) {
      showToast(`${room.name}：录像已中断；已保存的片段可在录像列表中查看。`, true)
    } else {
      showToast(`${room.name}：录像已停止并保存。`, false)
    }
  } catch (error) {
    showToast(`停止录像失败：${toErrorMessage(error)}`, true)
  } finally {
    cameraRecordingBusy.value = false
    if (selectedRoom.value?.id !== room.id) void refreshCameraRecordings()
  }
}

// 录像开始后每 3 秒轮询一次状态，结束或切换教室时停止轮询。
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

// 开关云台面板；收起时确保停止正在进行的移动。
function toggleCameraPtzPanel() {
  if (cameraPtzPanelOpen.value) {
    closeCameraPtzPanel()
    return
  }
  cameraPtzPanelOpen.value = true
}

// 收起云台面板并复位预置位相关状态。
function closeCameraPtzPanel() {
  if (!cameraPtzPanelOpen.value) return
  stopCameraMove()
  activePtzPreset.value = null
  savedPtzPreset.value = null
  if (savedPtzPresetTimer !== null) {
    window.clearTimeout(savedPtzPresetTimer)
    savedPtzPresetTimer = null
  }
  cameraPtzPresetSaveMode.value = false
  cameraPtzPanelOpen.value = false
}

// 点击云台面板外部时收起面板。
function handlePtzOutsidePointerDown(event: PointerEvent) {
  const target = event.target
  if (!cameraPtzPanelOpen.value || !(target instanceof Node) ||
    cameraPtzPanel.value?.contains(target) || cameraPtzToggle.value?.contains(target)) return
  closeCameraPtzPanel()
}

// 调用或保存预置位：保存用 PUT，调用用 POST /recall；云台仍在移动时禁止操作。
async function useCameraPreset(preset: number, saveOverride?: boolean) {
  const room = selectedRoom.value
  if (!room || !cameraPtzSupported.value || !cameraPtzPanelOpen.value || !canOperate.value ||
    cameraPtzPresetBusy.value) return
  if (activePtzDirection.value !== null || ptzStopTask !== null) {
    showToast('请等待云台停止后再操作预置位。', true)
    return
  }

  const save = saveOverride ?? cameraPtzPresetSaveMode.value
  activePtzPreset.value = preset
  cameraPtzPresetBusy.value = true
  try {
    await request(
      `${cameraBasePath(room.id, activeCamera.value?.id)}/ptz/presets/${preset}${save ? '' : '/recall'}`,
      { method: save ? 'PUT' : 'POST' },
    )
    if (save && selectedRoom.value?.id === room.id) {
      cameraPtzPresetSaveMode.value = false
      savedPtzPreset.value = preset
      if (savedPtzPresetTimer !== null) window.clearTimeout(savedPtzPresetTimer)
      savedPtzPresetTimer = window.setTimeout(() => {
        savedPtzPreset.value = null
        savedPtzPresetTimer = null
      }, 1800)
    }
    showToast(`${room.name}：预置位 ${preset} ${save ? '已保存' : '已调用'}。`, false)
  } catch (error) {
    showToast(`预置位操作失败：${toErrorMessage(error)}`, true)
  } finally {
    cameraPtzPresetBusy.value = false
    window.setTimeout(() => {
      if (activePtzPreset.value === preset) activePtzPreset.value = null
    }, 220)
  }
}

type CameraPtzDirection = 'Up' | 'Down' | 'Left' | 'Right' | 'ZoomIn' | 'ZoomOut'

// 发出开始移动指令；成功后每 3 秒续发一次以维持移动，直到停止。
function startCameraMove(direction: CameraPtzDirection) {
  const room = selectedRoom.value
  if (!room || !cameraPtzSupported.value || !cameraPtzPanelOpen.value || !canOperate.value || cameraPtzPresetBusy.value ||
    activePtzDirection.value !== null || ptzStopTask !== null) return

  activePtzDirection.value = direction
  activePtzRoomId = room.id
  activePtzCameraId = activeCamera.value?.id ?? ''
  ptzStartTask = request(`${cameraBasePath(room.id, activePtzCameraId)}/ptz`, {
    method: 'POST',
    body: JSON.stringify({ direction, moving: true }),
  }).then(() => {
    if (activePtzDirection.value === direction) {
      ptzRefreshTimer = window.setInterval(() => refreshCameraMove(direction, room.id, activePtzCameraId), 3000)
    }
  }).catch((error: unknown) => {
    showToast(`PTZ 控制失败：${toErrorMessage(error)}`, true)
  })
}

// 持续移动期间的续发请求；失败时自动停止移动。
function refreshCameraMove(direction: CameraPtzDirection, roomId: string, cameraId: string) {
  if (ptzRefreshTask !== null || activePtzDirection.value !== direction) return
  let failed = false
  ptzRefreshTask = request(`${cameraBasePath(roomId, cameraId)}/ptz`, {
    method: 'POST',
    body: JSON.stringify({ direction, moving: true }),
  }).then(() => undefined).catch((error: unknown) => {
    failed = true
    showToast(`PTZ 控制失败：${toErrorMessage(error)}`, true)
  }).finally(() => {
    ptzRefreshTask = null
    if (failed) stopCameraMove()
  })
}

// 停止云台移动：等待开始/续发请求落地后再发送 moving=false，避免停止报文被后到的移动报文覆盖。
// force=true 时即使未记录方向也向当前教室发送停止（用于停止按钮兜底）。
function stopCameraMove(force = false) {
  if (ptzStopTask !== null) return
  const direction = activePtzDirection.value
  const shouldForce = direction === null && force && cameraPtzSupported.value
  const roomId = direction === null
    ? (shouldForce ? selectedRoom.value?.id ?? '' : '')
    : activePtzRoomId
  const cameraId = direction === null
    ? (shouldForce ? activeCamera.value?.id ?? '' : '')
    : activePtzCameraId
  if (!roomId) return

  activePtzDirection.value = null
  const startTask = ptzStartTask
  const refreshTask = ptzRefreshTask
  if (ptzRefreshTimer !== null) {
    window.clearInterval(ptzRefreshTimer)
    ptzRefreshTimer = null
  }
  ptzStopTask = (async () => {
    await startTask
    await refreshTask
    await request(`${cameraBasePath(roomId, cameraId)}/ptz`, {
      method: 'POST',
      body: JSON.stringify({ direction: direction ?? 'Up', moving: false }),
    })
  })().catch((error: unknown) => {
    showToast(`停止 PTZ 控制失败：${toErrorMessage(error)}`, true)
  }).finally(() => {
    ptzStartTask = null
    ptzStopTask = null
    ptzRefreshTask = null
    activePtzRoomId = ''
    activePtzCameraId = ''
  })
}

// 方向按钮键盘操作：空格/回车按下即开始移动。
function handlePtzKeyDown(event: KeyboardEvent, direction: CameraPtzDirection) {
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    startCameraMove(direction)
  }
}

// 方向按钮键盘操作：空格/回车抬起即停止移动。
function handlePtzKeyUp(event: KeyboardEvent) {
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    stopCameraMove()
  }
}

// 将键盘按键映射为云台方向：方向键移动，+/- 缩放。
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
    default: return null
  }
}

// 云台面板打开时的全局快捷键：方向键/± 移动，1-6 调用预置位，Esc 关闭。
// 输入框等可编辑元素内不拦截，避免影响正常输入。
function handleGlobalPtzKeyDown(event: KeyboardEvent) {
  if (!cameraPtzPanelOpen.value) return
  if (event.target instanceof HTMLElement &&
    (event.target.isContentEditable ||
      event.target.closest('input, textarea, select'))) return

  if (event.key === 'Escape') {
    event.preventDefault()
    closeCameraPtzPanel()
    return
  }

  if (/^[1-6]$/.test(event.key)) {
    event.preventDefault()
    if (!event.repeat) {
      const preset = Number(event.key)
      activePtzPreset.value = preset
      void useCameraPreset(preset, false)
    }
    return
  }

  const direction = ptzDirectionForKey(event.key)
  if (!direction) return
  event.preventDefault()
  if (!event.repeat) startCameraMove(direction)
}

// 松开移动键即停止云台，并清除预置位按键高亮。
function handleGlobalPtzKeyUp(event: KeyboardEvent) {
  if (!cameraPtzPanelOpen.value) return
  if (/^[1-6]$/.test(event.key)) {
    event.preventDefault()
    activePtzPreset.value = null
    return
  }
  const direction = ptzDirectionForKey(event.key)
  if (!direction) return
  event.preventDefault()
  if (activePtzDirection.value === direction) stopCameraMove()
}

// 同步全屏状态，供按钮图标与提示切换。
function updateCameraFullscreen() {
  isCameraFullscreen.value = cameraFrame.value !== null && document.fullscreenElement === cameraFrame.value
}

// 切换视频容器全屏；浏览器不支持或权限不足时给出提示。
async function toggleCameraFullscreen() {
  const frame = cameraFrame.value
  if (!frame) return

  try {
    if (document.fullscreenElement === frame) {
      await document.exitFullscreen()
    } else if (frame.requestFullscreen) {
      await frame.requestFullscreen()
    } else {
      showToast('当前浏览器不支持视频全屏。', true)
    }
  } catch {
    showToast('无法切换视频全屏，请检查浏览器权限。', true)
  }
}

// 页面隐藏时停止云台，避免切走标签页后摄像头持续转动。
function stopCameraMoveWhenHidden() {
  if (document.visibilityState === 'hidden') stopCameraMove()
}

// 窗口失焦时停止云台并清除预置位高亮。
function stopCameraMoveOnBlur() {
  activePtzPreset.value = null
  stopCameraMove()
}

onMounted(() => {
  cameraPlaybackMounted = true
  void startCameraPlayback()
  document.addEventListener('fullscreenchange', updateCameraFullscreen)
  document.addEventListener('visibilitychange', stopCameraMoveWhenHidden)
  document.addEventListener('pointerdown', handlePtzOutsidePointerDown)
  window.addEventListener('keydown', handleGlobalPtzKeyDown)
  window.addEventListener('keyup', handleGlobalPtzKeyUp)
  window.addEventListener('blur', stopCameraMoveOnBlur)
})

// 面板只表达要监视哪台中控，真正的实时订阅由根组件的连接统一管理。
function openTrafficPanel() {
  receiptRailOpen.value = false
  trafficPanelOpen.value = true
  emit('watchTraffic', controller.value?.id ?? '')
}

function closeTrafficPanel() {
  if (!trafficPanelOpen.value) return
  trafficPanelOpen.value = false
  emit('watchTraffic', '')
}

function toggleTrafficPanel() {
  if (trafficPanelOpen.value) closeTrafficPanel()
  else openTrafficPanel()
}

// 用户在通讯数据面板点击「清空」时，清除服务端内存中的 traffic 缓存，
// 使关闭再打开面板时不再回填历史报文，然后通知父组件清空前端显示数据。
async function handleClearTraffic() {
  const controllerId = controller.value?.id
  if (controllerId) {
    try {
      await request(`/api/controllers/${controllerId}/traffic`, { method: 'DELETE' })
    } catch {
      // 服务端缓存清除失败不影响前端清除，静默忽略
    }
  }
  emit('clearTraffic')
}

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
  cameraPlaybackMounted = false
  resetCameraAudio()
  stopCameraPlayback()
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
  stopCameraMove()
  resetPtzProbe()
  if (trafficPanelOpen.value) emit('watchTraffic', '')
})

// 教室列表先按状态筛选，再按中文名称排序并按楼栋分组。
function filteredRoom(room: Room) {
  return statusFilter.value === 'all' || roomStatus(room) === statusFilter.value
}

// 级联选择器只接受非空教室 ID，空字符串表示未选择。
function selectRoomFromCascader(roomId: string) {
  if (roomId) emit('selectRoom', roomId)
}

const roomGroups = computed(() => {
  const visibleRooms = props.rooms
    .filter(filteredRoom)
    .sort((left, right) => collator.compare(left.name, right.name))
  return groupRoomsByBuilding(visibleRooms)
})

// 教室摘要：已置位的数字控制点数量 / 全部控制点数量。
function joinOnCount(room: Room) {
  return room.controller?.joins.filter((join) => join.stateSnapshot.digitalValue).length ?? 0
}

function joinTotal(room: Room) {
  return room.controller?.joins.length ?? 0
}

// 回执按到达顺序保存，每个控制点仅保留最新一条用于按钮状态与提示。
const latestReceipts = computed(() => {
  const map = new Map<string, CommandReceipt>()
  for (const receipt of props.receipts) {
    if (!map.has(receipt.joinId)) map.set(receipt.joinId, receipt)
  }
  return map
})

function receiptFor(join: JoinMapping) {
  return latestReceipts.value.get(join.id) ?? null
}

function isSending(join: JoinMapping) {
  return receiptFor(join)?.status === 'sending'
}

// 每个控制点只关心最近一次待执行的计划，倒计时随页面时钟刷新。
const joinPlans = computed(() => {
  const plans = new Map<string, { name: string; countdown: string }>()
  const nextRun = new Map<string, number>()
  for (const schedule of props.schedules) {
    const joinId = schedule.joinMapping?.id
    if (!joinId || !schedule.enabled || !schedule.nextRunAtUtc) continue
    const runAt = new Date(schedule.nextRunAtUtc).getTime()
    if (Number.isNaN(runAt)) continue
    const current = nextRun.get(joinId)
    if (current !== undefined && current <= runAt) continue
    nextRun.set(joinId, runAt)
    plans.set(joinId, {
      name: schedule.name,
      countdown: runAt <= props.now.getTime() ? '已到执行时间' : formatRelative(schedule.nextRunAtUtc, props.now.getTime()),
    })
  }
  return plans
})

// 读取控制点的下一次计划；没有启用的定时任务时返回 null。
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

function commandDisabled(join: JoinMapping) {
  return gatingReason(join) !== null || isSending(join)
}

// 实时连接断开或正在重连时，在操作区顶部显示状态横幅；连接正常时返回 null。
const hubBanner = computed(() => {
  if (props.hubState === 'disconnected') {
    return {
      tone: 'danger' as FeedbackTone,
      title: '实时同步已断开，当前状态可能滞后',
      detail: props.lastHubEventAt
        ? `最后一次实时事件在 ${formatRelative(props.lastHubEventAt, props.now.getTime())}。可刷新快照，或检查网络后等待重连。`
        : '尚未收到任何实时事件。可刷新快照获取最新状态。',
    }
  }
  if (props.hubState === 'connecting') {
    return {
      tone: 'info' as FeedbackTone,
      title: '正在建立实时连接',
      detail: '连接完成前，控制点状态可能延迟更新。',
    }
  }
  return null
})

// 回执状态的唯一定义来源：文案与色调都从这里取。
const receiptMeta = (status: ReceiptStatus) =>
  receiptStatuses.find((item) => item.value === status) ?? receiptStatuses[0]

function receiptTone(status: CommandReceipt['status']): FeedbackTone {
  return receiptMeta(status).tone
}

function receiptLabel(status: CommandReceipt['status']) {
  return receiptMeta(status).label
}

// 复制文本并通过统一 toast 反馈结果；剪贴板不可用时退化为手动复制提示。
async function copyValue(value: string, label: string) {
  const notice = await copyTextNotice(value, label)
  showToast(notice.message, notice.isError)
}

// 教室右键菜单：切换、复制位置/中控地址，管理员还可直达中控配置。
function roomMenuItems(room: Room): MenuItem[] {
  const controller = room.controller
  return [
    {
      key: 'open',
      label: '切换到该教室',
      icon: 'operate',
      onSelect: () => emit('selectRoom', room.id),
    },
    {
      key: 'copy-room',
      label: '复制教室信息',
      icon: 'copy',
      onSelect: () => copyValue(roomLocationLabel(room, ' / '), '教室信息'),
    },
    {
      key: 'copy-address',
      label: controller ? '复制中控地址' : '尚未接入中控',
      icon: 'connection',
      disabled: !controller,
      onSelect: () => {
        if (controller) void copyValue(controllerAddress(controller), '中控地址')
      },
    },
    menuSeparator('sep-config'),
    {
      key: 'configure',
      label: '打开中控配置',
      icon: 'settings',
      disabled: !canManage.value,
      onSelect: () => emit('openSettings', 'controllers', room.id),
    },
  ]
}

function joinMenuItems(join: JoinMapping): MenuItem[] {
  const room = selectedRoom.value
  return [
    {
      key: 'send',
      label: '下发该指令',
      icon: 'play',
      disabled: commandDisabled(join) || !room,
      onSelect: () => {
        if (room) emit('sendCommand', room, join)
      },
    },
    {
      key: 'schedule',
      label: '安排定时任务',
      icon: 'automation',
      disabled: !room || !canOperate.value,
      onSelect: () => {
        if (room) emit('scheduleCommand', room, join)
      },
    },
    menuSeparator('sep-join'),
    {
      key: 'copy-joins',
      label: '复制 Join 编号',
      icon: 'copy',
      onSelect: () => copyValue(
        `发送 ${join.sendJoinNumber} · 状态 ${join.stateJoinNumber || '—'} · 使能 ${join.enableJoinNumber || '—'}`,
        'Join 编号',
      ),
    },
    {
      key: 'receipts',
      label: '打开操作回执',
      icon: 'inbox',
      onSelect: () => { receiptRailOpen.value = true },
    },
  ]
}

const contextKey = ref('')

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
          <section :key="selectedRoom.id" class="room-hero" aria-label="教室状态">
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
                  <span class="meta-item mono">{{ controller.name }} {{ controllerAddress(controller) }}</span>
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
              <div v-if="joins.length" class="panel-body control-stage" :class="{ 'no-camera': !activeCamera }">
                <!-- 视频区：同源 WHEP 代理将 RTSP 转成 WebRTC，并由前端统一展示中文错误状态。 -->
                <figure v-if="activeCamera" class="control-video" aria-label="教室视频画面">
                  <div ref="cameraFrame" class="control-video-frame has-camera" :class="{
                    'is-error': mediaMtxState !== 'available' || cameraPlaybackState === 'error',
                    'is-loading': mediaMtxState === 'available' && cameraPlaybackState === 'connecting',
                    'is-blocked': mediaMtxState === 'available' && cameraPlaybackState === 'blocked',
                  }">
                    <video v-if="mediaMtxState === 'available'" ref="videoEl" class="control-video-stream" :muted="cameraMuted"
                      autoplay playsinline :aria-label="`${selectedRoom.name} 摄像头画面`" />
                    <div v-if="cameraPtzPanelOpen" class="camera-ptz-dismiss-layer" aria-hidden="true" />
                    <span v-if="mediaMtxState !== 'available'" class="control-video-empty" role="status">
                      <UiIcon name="video" :size="26" />
                      <strong>{{ mediaMtxState === 'unavailable' ? '视频服务暂不可用' : '无法确认视频服务状态' }}</strong>
                      <span>{{ mediaMtxState === 'unavailable'
                        ? '请联系管理员检查 MediaMTX 服务，恢复后将自动重新连接。'
                        : '请检查平台连接，服务恢复后将自动重新连接。' }}</span>
                    </span>
                    <span v-else-if="cameraPlaybackState === 'connecting' || cameraPlaybackState === 'idle'"
                      class="control-video-empty" role="status">
                      <UiIcon name="video" :size="26" />
                      <strong>正在连接摄像头画面…</strong>
                      <span>正在通过视频服务建立实时连接，请稍候。</span>
                    </span>
                    <span v-else-if="cameraPlaybackState === 'error'" class="control-video-empty" role="alert">
                      <UiIcon name="video" :size="26" />
                      <strong>摄像头画面无法显示</strong>
                      <span>{{ cameraErrorInfo?.message || '请稍后重试；若持续失败请联系管理员检查摄像头与视频服务。' }}</span>
                      <button v-if="cameraErrorInfo?.retryable !== false" type="button" class="btn btn-outline btn-sm"
                        @click="reloadCamera">
                        重新连接
                      </button>
                    </span>
                    <span v-else-if="cameraPlaybackState === 'blocked'" class="control-video-empty" role="status">
                      <UiIcon name="video" :size="26" />
                      <strong>浏览器阻止了视频自动播放</strong>
                      <span>请点击下方按钮开始播放摄像头画面。</span>
                      <button type="button" class="btn btn-outline btn-sm" @click="resumeCameraPlayback">
                        播放画面
                      </button>
                    </span>
                    <div class="control-video-toolbar">
                      <span class="control-video-caption">
                        {{ selectedRoom.name }}
                      </span>
                      <button v-if="activeCamera && mediaMtxState === 'available' && cameraPlaybackState === 'playing'"
                        type="button" class="control-video-retry"
                        :title="cameraMuted ? '开启声音' : '关闭声音'"
                        :aria-label="cameraMuted ? '开启摄像头声音' : '关闭摄像头声音'"
                        :aria-pressed="!cameraMuted" @click="toggleCameraAudio">
                        <UiIcon :name="cameraMuted ? 'volume-off' : 'volume-on'" :size="16" />
                      </button>
                      <button v-if="activeCamera && canOperate && mediaMtxState === 'available'
                        && (cameraPlaybackState === 'playing' || cameraRecordingStatus?.isRecording)" type="button"
                        class="control-video-retry" :class="{ 'is-recording': cameraRecordingStatus?.isRecording }"
                        :title="cameraRecordingStatus?.isRecording ? '停止录像' : '开始录像'"
                        :aria-label="cameraRecordingStatus?.isRecording ? '停止录像' : '开始录像'"
                        :disabled="cameraRecordingBusy || !cameraRecordingStatus"
                        @click="cameraRecordingStatus?.isRecording ? stopCameraRecording() : startCameraRecording()">
                        <UiIcon :name="cameraRecordingStatus?.isRecording ? 'stop' : 'video'" :size="14" />
                      </button>
                      <button v-if="activeCamera && mediaMtxState === 'available' && cameraPlaybackState === 'playing'"
                        type="button" class="control-video-retry" title="重新连接摄像头" aria-label="重新连接摄像头"
                        @click="reloadCamera">
                        <UiIcon name="refresh" :size="14" />
                      </button>
                      <button v-if="cameraPtzSupported && canOperate" type="button" ref="cameraPtzToggle"
                        class="control-video-retry camera-ptz-toggle" :class="{ 'is-active': cameraPtzPanelOpen }"
                        title="云台控制（方向键移动，+/- 缩放，Esc 关闭）" aria-label="云台控制" aria-controls="camera-ptz-panel"
                        :aria-expanded="cameraPtzPanelOpen" @click="toggleCameraPtzPanel">
                        <UiIcon name="ptz" :size="16" />
                      </button>
                      <button
                        v-if="activeCamera && (isCameraFullscreen || (mediaMtxState === 'available' && cameraPlaybackState === 'playing'))"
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
                              :class="{
                                'is-saving': cameraPtzPresetSaveMode,
                                'is-requesting': cameraPtzPresetBusy && activePtzPreset === preset,
                                'is-saved': savedPtzPreset === preset,
                                'is-pressed': activePtzPreset === preset,
                              }" :aria-label="`${cameraPtzPresetSaveMode ? '保存' : '调用'}预置位 ${preset}`"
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
                      <!-- 多路摄像头切换：悬浮在视频框内，通过下拉框选择当前查看的摄像头。 -->
                      <div v-if="cameras.length > 1" class="camera-switcher">
                        <SelectField :model-value="activeCameraSelectValue" :options="cameraSwitchOptions" label="选择摄像头"
                          @update:model-value="selectCameraOption" />
                      </div>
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
                        'is-confirm-required': join.showConfirmationPopup
                      }">
                        <button type="button" class="command-main" :disabled="commandDisabled(join)"
                          :title="gatingReason(join) ?? `发送「${join.name}」指令\n发送数字Join： ${join.sendJoinNumber}\n状态数字Join： ${join.stateJoinNumber}\n使能数字Join： ${join.enableJoinNumber}`"
                          @click="emit('sendCommand', selectedRoom, join)">
                          <div class="command-top">
                            <span class="command-name">{{ join.name }}</span>
                            <span class="command-right">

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
