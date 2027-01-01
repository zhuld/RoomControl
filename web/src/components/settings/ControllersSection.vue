<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { request, toErrorMessage } from '../../api'
import { useAsyncAction } from '../../lib/action'
import { useConfirm } from '../../lib/confirm'
import {
  cameraAddressFromUrl,
  cameraBrandOptions,
  cameraDisplayName,
  cameraRtspUrl,
  cameraStreamOptions,
  roomCameras,
} from '../../lib/camera'
import {
  createCameraWhepPlayer,
  type CameraPlaybackError,
  type CameraPlaybackPhase,
  type CameraWhepPlayer,
} from '../../lib/whep'
import {
  buildingOf,
  controllerAddress,
  floorOf,
  groupRoomsByBuilding,
  roomStatusLabel,
  roomStatusTone,
  sortRoomsByLocation,
} from '../../lib/rooms'
import {
  MAX_CAMERA_PASSWORD_LENGTH,
  MAX_CAMERA_RTSP_URL_LENGTH,
  MAX_CAMERA_USERNAME_LENGTH,
  MAX_HOST_LENGTH,
  MAX_JOIN_NUMBER,
  MAX_NAME_LENGTH,
  MIN_JOIN_NUMBER,
  type ControllerTypeOption,
  type JoinMapping,
  type Room,
  type SettingsSection,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import RoomCascader from '../ui/RoomCascader.vue'
import RoomTree from '../ui/RoomTree.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

import { menuSeparator, type MenuItem } from '../../lib/menu'
const props = defineProps<{
  rooms: Room[]
  controllerTypes: ControllerTypeOption[]
  modelValue: string
}>()

const emit = defineEmits<{
  'update:modelValue': [roomId: string]
  roomsChanged: []
  notify: [payload: { message: string; isError: boolean }]
  navigate: [section: SettingsSection]
  selectRoom: [roomId: string]
}>()

// busy/run 统一管理请求中状态和成功/失败通知；危险操作共用全局确认框。
const { busy, run } = useAsyncAction((payload) => emit('notify', payload))
const confirmAction = useConfirm({ actionLabel: '确认执行' })

// 当前正在配置的教室 ID，以 v-model 方式受控读写父级选中项。
const configuredRoomId = computed({
  get: () => props.modelValue,
  set: (roomId: string) => emit('update:modelValue', roomId),
})

// 中控连接表单：adapterType 对应服务端能力列表，host/port/ipid 可被类型默认值补齐。
const controllerForm = reactive({
  adapterType: '',
  host: '',
  port: 0,
  ipid: 0,
  enabled: true,
})

// 摄像头新增/编辑弹窗状态：targetId 为空表示新增，version 为编辑时提交的乐观锁版本。
const cameraDialogOpen = ref(false)
const cameraDialogTargetId = ref('')
// 密码不回显，留空即沿用已保存的密码。
const cameraForm = reactive({
  name: '',
  ...cameraAddressFromUrl(''),
  username: '',
  password: '',
})

// 根据品牌、地址、端口、通道与码流实时拼出 RTSP 地址；自定义品牌直接使用手填 URL。
const generatedCameraUrl = computed(() => cameraRtspUrl(cameraForm))
// 当前教室已配置的摄像头列表。
const configuredRoomCameras = computed(() => roomCameras(configuredRoom.value))
// 名称重复校验：同一教室内摄像头名称唯一，编辑时排除当前摄像头。
const duplicateCameraName = computed(() => {
  const name = cameraForm.name.trim()
  return Boolean(name) && configuredRoomCameras.value.some((camera) =>
    camera.id !== cameraDialogTargetId.value &&
    cameraDisplayName(camera).trim() === name)
})
// 摄像头预览弹窗状态：为已保存摄像头建立临时 WHEP 会话并显示实时画面。
const previewTarget = ref<Room['camera']>(null)
const previewVideoEl = ref<HTMLVideoElement | null>(null)
const previewPlaybackState = ref<CameraPlaybackPhase>('idle')
const previewError = ref<CameraPlaybackError | null>(null)
let previewPlayer: CameraWhepPlayer | null = null
let previewPlayerVideo: HTMLVideoElement | null = null
const previewTargetName = computed(() => {
  const target = previewTarget.value
  if (!target) return ''
  const index = configuredRoomCameras.value.findIndex((camera) => camera.id === target.id)
  return cameraDisplayName(target, index >= 0 ? index : 0)
})

// 预览播放器状态回调：同步连接中/播放中/自动播放被阻止/失败。
function handlePreviewState(phase: CameraPlaybackPhase, error?: CameraPlaybackError) {
  previewPlaybackState.value = phase
  previewError.value = phase === 'error' ? error ?? null : null
}

// 停止预览播放并清理 WHEP 会话。
function stopCameraPreview() {
  previewPlayer?.stop()
  previewPlayer = null
  previewPlayerVideo = null
  previewPlaybackState.value = 'idle'
  previewError.value = null
}

// 按当前预览目标启动或重连播放。
async function startCameraPreview() {
  const target = previewTarget.value
  if (!target) return
  await nextTick()
  const video = previewVideoEl.value
  if (!video) return
  if (previewPlayer && previewPlayerVideo !== video) {
    previewPlayer.stop()
    previewPlayer = null
  }
  if (!previewPlayer) {
    previewPlayer = createCameraWhepPlayer(video, { onState: handlePreviewState })
    previewPlayerVideo = video
  }
  previewPlaybackState.value = 'connecting'
  previewError.value = null
  previewPlayer.start(target.cameraWebRtcUrl)
}

// 打开摄像头预览弹窗并开始拉流。
async function openCameraPreview(camera: Room['camera']) {
  if (!camera) return
  stopCameraPreview()
  previewTarget.value = camera
  await startCameraPreview()
}

// 重新连接预览画面。
function reloadCameraPreview() {
  void startCameraPreview()
}

// 浏览器阻止自动播放时由用户点击恢复。
function resumeCameraPreview() {
  void previewPlayer?.resume()
}

// 关闭预览弹窗并停止播放、释放上游会话。
function closeCameraPreview() {
  stopCameraPreview()
  previewTarget.value = null
}

// 把服务端中控类型能力列表转换成下拉选项。
const adapterTypeOptions = computed(() =>
  props.controllerTypes.map((type) => ({ value: type.key, label: type.displayName })),
)
// 添加与编辑共用同一份表单状态，joinDialogTargetId 为空表示新建。
const joinForm = reactive({
  name: '',
  sendJoinNumber: 1,
  stateJoinNumber: 2,
  enableJoinNumber: 0 as number | null,
  showConfirmationPopup: true,
})
// 控制点新增/编辑弹窗状态：targetId 为空表示新建，version 为编辑时提交的乐观锁版本。
const joinDialogOpen = ref(false)
const joinDialogTargetId = ref('')
const joinDialogVersion = ref<number | null>(null)
// 复制弹窗状态：copyingJoin 非空表示复制单个控制点，copyingAll 表示复制当前中控全部控制点；
// copyTargetControllerIds 保存目标教室的中控 ID。
const copyingJoin = ref<JoinMapping | null>(null)
const copyingAll = ref(false)
const copyTargetControllerIds = ref<string[]>([])

// 控制点顺序以接口返回的 SortOrder 为准，拖拽时先更新本地列表再保存。
const joinRows = ref<JoinMapping[]>([])
// draggingJoinId 为拖拽来源控制点，dragOverJoinId 为当前悬停目标，用于拖拽样式反馈。
const draggingJoinId = ref('')
const dragOverJoinId = ref('')

const sortedRooms = computed(() => sortRoomsByLocation(props.rooms))
// 中控页使用楼栋 → 楼层 → 教室三级选择，并保留列表快速浏览。
const controllerGroups = computed(() => groupRoomsByBuilding(sortedRooms.value))
// 按选中 ID 定位教室对象（含其中控、控制点与摄像头配置），不存在时为空。
const configuredRoom = computed(
  () => props.rooms.find((room) => room.id === configuredRoomId.value) ?? null,
)
// 可复制的目标教室：仅包含已接入中控、且不是当前教室中控的其他教室。
const copyTargetRooms = computed(() =>
  sortedRooms.value.filter(
    (room) => room.controller && room.controller.id !== configuredRoom.value?.controller?.id,
  ),
)

// 发送 Join 在同一中控内唯一；编辑时排除当前控制点，提交前先给出冲突提示。
const sendJoinConflict = computed(() =>
  joinRows.value.find(
    (join) => join.id !== joinDialogTargetId.value && join.sendJoinNumber === joinForm.sendJoinNumber,
  ),
)

// 控制点名称同样在同一中控内唯一。
const duplicateJoinName = computed(() => {
  const name = joinForm.name.trim()
  if (!name) return null
  return joinRows.value.find(
    (join) => join.id !== joinDialogTargetId.value && join.name === name,
  ) ?? null
})

// 切换教室时回填中控连接表单，并关闭仍打开的摄像头编辑或预览弹窗。
watch(
  configuredRoomId,
  () => {
    fillControllerForm()
    closeCameraDialog()
    closeCameraPreview()
  },
  { immediate: true },
)

// 中控类型晚于组件加载时补齐类型和连接默认值。
watch(
  () => props.controllerTypes,
  () => {
    if (!controllerForm.adapterType) fillControllerForm()
  },
  { immediate: true },
)

// 教室或中控数据刷新时，把服务端控制点列表复制到本地可拖拽排序的 joinRows。
watch(
  () => configuredRoom.value?.controller?.joins,
  (joins) => {
    joinRows.value = joins ? [...joins] : []
  },
  { immediate: true },
)

// 用当前教室已保存的中控连接回填表单；尚未接入时采用首个中控类型的默认主机/端口/IPID。
function fillControllerForm() {
  const controller = configuredRoom.value?.controller
  const adapterType =
    props.controllerTypes.find((type) => type.key === controller?.adapterType) ?? props.controllerTypes[0]
  controllerForm.adapterType = controller?.adapterType ?? adapterType?.key ?? ''
  controllerForm.host = controller?.host ?? adapterType?.defaultHost ?? ''
  controllerForm.port = controller?.port ?? adapterType?.defaultPort ?? 0
  controllerForm.ipid = controller?.ipid ?? adapterType?.defaultIpid ?? 0
  controllerForm.enabled = controller?.enabled ?? true
}

// 把已有摄像头配置解析回品牌、地址、通道、码流与账号表单；密码不回显。
function applyCameraForm(camera: Room['camera']) {
  Object.assign(cameraForm, cameraAddressFromUrl(camera?.cameraRtspUrl ?? ''))
  cameraForm.username = camera?.cameraUsername ?? ''
  cameraForm.password = ''
}

// 打开新增摄像头弹窗：默认填写下一个未占用的摄像头名称。
function openCreateCamera() {
  cameraDialogTargetId.value = ''
  applyCameraForm(null)
  const usedNames = new Set(configuredRoomCameras.value.map((camera) => cameraDisplayName(camera)))
  let index = configuredRoomCameras.value.length + 1
  while (usedNames.has(`摄像头 ${index}`)) index += 1
  cameraForm.name = `摄像头 ${index}`
  cameraDialogOpen.value = true
}

// 打开编辑摄像头弹窗并回填该摄像头配置。
function openEditCamera(camera: Room['camera']) {
  cameraDialogTargetId.value = camera?.id ?? ''
  applyCameraForm(camera)
  cameraForm.name = camera ? cameraDisplayName(camera) : ''
  cameraDialogOpen.value = true
}

// 关闭摄像头弹窗并清理编辑目标。
function closeCameraDialog() {
  cameraDialogOpen.value = false
  cameraDialogTargetId.value = ''
  cameraForm.password = ''
}

// 保存中控连接：已有中控走 PUT 更新，首次接入通过 /api/rooms/:id/controller POST 创建；
// 成功后通知父级重新加载教室数据，后台会按新配置自动重连。
async function saveController() {
  const room = configuredRoom.value
  if (!room) return
  // 中控类型来自服务端能力列表，为空时不再由原生 required 拦截，这里对齐同样的提示。
  if (!controllerForm.adapterType) {
    emit('notify', { message: '请选择中控类型。', isError: true })
    return
  }
  const controller = room.controller
  await run(async () => {
    // 已有连接使用 PUT 更新；首次接入则通过房间子资源创建。
    if (controller) {
      await request(`/api/controllers/${controller.id}`, {
        method: 'PUT',
        body: JSON.stringify(controllerForm),
      })
    } else {
      await request(`/api/rooms/${room.id}/controller`, {
        method: 'POST',
        body: JSON.stringify({
          adapterType: controllerForm.adapterType,
          host: controllerForm.host,
          port: controllerForm.port,
          ipid: controllerForm.ipid,
        }),
      })
    }
    emit('roomsChanged')
  }, controller ? `中控「${controller.name}」配置已更新` : '中控接入配置已保存，后台正在连接')
}

// 保存摄像头弹窗：校验名称与 RTSP 地址后新增（POST）或更新（PUT），成功后关闭弹窗并刷新教室数据。
async function saveCamera() {
  const room = configuredRoom.value
  if (!room || busy.value) return
  const name = cameraForm.name.trim()
  const rtspUrl = generatedCameraUrl.value
  if (!name) {
    emit('notify', { message: '请填写摄像头名称。', isError: true })
    return
  }
  if (duplicateCameraName.value) {
    emit('notify', { message: `已存在摄像头「${name}」，请使用其他名称。`, isError: true })
    return
  }
  if (!rtspUrl) {
    emit('notify', { message: '请填写摄像头 RTSP 地址。', isError: true })
    return
  }
  const targetId = cameraDialogTargetId.value
  await run(async () => {
    if (targetId) {
      await request(`/api/rooms/${room.id}/cameras/${targetId}`, {
        method: 'PUT',
        body: JSON.stringify({
          name,
          rtspUrl,
          username: cameraForm.username.trim(),
          password: cameraForm.password,
        }),
      })
    } else {
      await request(`/api/rooms/${room.id}/cameras`, {
        method: 'POST',
        body: JSON.stringify({
          name,
          rtspUrl,
          username: cameraForm.username.trim(),
          password: cameraForm.password,
        }),
      })
    }
    closeCameraDialog()
    emit('roomsChanged')
  }, targetId ? `摄像头「${name}」配置已更新` : `摄像头「${name}」已添加`)
}

// 移除摄像头：确认后调用删除接口并通知父级刷新。
async function deleteCamera(camera: Room['camera']) {
  const room = configuredRoom.value
  if (!room || !camera?.id) return
  const name = cameraDisplayName(camera)
  if (!(await confirmAction(`移除教室「${room.name}」的摄像头「${name}」？操作台将不再显示该画面。`))) return
  await run(async () => {
    await request(`/api/rooms/${room.id}/cameras/${camera.id}`, { method: 'DELETE' })
    emit('roomsChanged')
  }, `摄像头「${name}」已移除`)
}

// 移除中控及其控制点与关联定时任务，需二次确认。
async function deleteController() {
  const controller = configuredRoom.value?.controller
  if (!controller) return
  if (!(await confirmAction(`移除中控「${controller.name}」及其控制点？关联的定时任务会一并删除。`))) return
  await run(async () => {
    await request(`/api/controllers/${controller.id}`, { method: 'DELETE' })
    emit('roomsChanged')
  }, `中控「${controller.name}」已移除`)
}

// 从最小 Join 号开始查找首个未被占用的发送 Join，用于新建控制点默认值。
function nextAvailableSendJoinNumber(): number {
  const used = new Set(joinRows.value.map((join) => join.sendJoinNumber))
  let candidate = MIN_JOIN_NUMBER
  while (used.has(candidate) && candidate < MAX_JOIN_NUMBER) {
    candidate += 1
  }
  return candidate
}

function openCreateJoin() {
  joinDialogTargetId.value = ''
  joinDialogVersion.value = null
  joinForm.name = ''
  // 默认使用下一个未占用的发送 Join，状态 Join 顺延一位。
  joinForm.sendJoinNumber = nextAvailableSendJoinNumber()
  joinForm.stateJoinNumber = Math.min(joinForm.sendJoinNumber + 1, MAX_JOIN_NUMBER)
  joinForm.enableJoinNumber = 0
  joinForm.showConfirmationPopup = true
  joinDialogOpen.value = true
}

// 打开编辑弹窗：记录 ID 与版本号并回填控制点配置。
function openEditJoin(join: JoinMapping) {
  joinDialogTargetId.value = join.id
  joinDialogVersion.value = join.version
  joinForm.name = join.name
  joinForm.sendJoinNumber = join.sendJoinNumber
  joinForm.stateJoinNumber = join.stateJoinNumber
  joinForm.enableJoinNumber = join.enableJoinNumber
  joinForm.showConfirmationPopup = join.showConfirmationPopup
  joinDialogOpen.value = true
}

// 关闭控制点弹窗并清除编辑目标与版本。
function closeJoinDialog() {
  joinDialogOpen.value = false
  joinDialogTargetId.value = ''
  joinDialogVersion.value = null
}

// 提交控制点：校验名称、Join 号范围、发送 Join 冲突与重名；
// 编辑时携带 version 走 PUT，新建走 POST 并关闭弹窗。
async function submitJoin() {
  if (busy.value) return
  const controller = configuredRoom.value?.controller
  if (!controller) return
  const name = joinForm.name.trim()
  if (
    !name ||
    !isValidJoinNumber(joinForm.sendJoinNumber) ||
    !isValidJoinNumber(joinForm.stateJoinNumber) ||
    !isValidOptionalJoinNumber(joinForm.enableJoinNumber)
  ) {
    emit('notify', {
      message: `请填写控制点名称，并确保发送、状态 Join 在 ${MIN_JOIN_NUMBER} 到 ${MAX_JOIN_NUMBER} 之间；使能 Join 可为 0 或 ${MIN_JOIN_NUMBER} 到 ${MAX_JOIN_NUMBER}。`,
      isError: true,
    })
    return
  }
  if (sendJoinConflict.value) {
    emit('notify', {
      message: `发送 Join ${joinForm.sendJoinNumber} 已被控制点「${sendJoinConflict.value.name}」占用，请改用其他发送 Join。`,
      isError: true,
    })
    return
  }
  if (duplicateJoinName.value) {
    emit('notify', {
      message: `控制点「${duplicateJoinName.value.name}」已存在，请使用其他名称。`,
      isError: true,
    })
    return
  }

  const targetId = joinDialogTargetId.value
  const payload = {
    name,
    sendJoinNumber: joinForm.sendJoinNumber,
    stateJoinNumber: joinForm.stateJoinNumber,
    enableJoinNumber: Number(joinForm.enableJoinNumber) || 0,
    showConfirmationPopup: joinForm.showConfirmationPopup,
    version: targetId ? joinDialogVersion.value : undefined,
  }
  await run(async () => {
    if (targetId) {
      await request(`/api/joins/${targetId}`, { method: 'PUT', body: JSON.stringify(payload) })
    } else {
      await request(`/api/controllers/${controller.id}/joins`, { method: 'POST', body: JSON.stringify(payload) })
    }
    closeJoinDialog()
    emit('roomsChanged')
  }, targetId ? `控制点「${name}」已更新` : `控制点「${name}」已添加`)
}

// 删除控制点：确认后按 version 删除，关联定时任务会一并删除。
async function deleteJoin(join: JoinMapping) {
  if (!(await confirmAction(`删除控制点「${join.name}」？关联的定时任务会一并删除。`,
    { title: '删除手动任务', actionLabel: '确认删除', tone: 'danger' },
  ))) return
  await run(async () => {
    await request(`/api/joins/${join.id}?version=${join.version}`, { method: 'DELETE' })
    emit('roomsChanged')
  }, `控制点「${join.name}」已删除`)
}


// 测试控制点：确认后向中控发送一次脉冲指令，仅在线中控可用。
async function testJoin(join: JoinMapping) {
  if (!(await confirmAction(`测试控制点「${join.name}」？将发送一次脉冲指令。`))) return
  await run(async () => {
    await request(`/api/joins/${join.id}/pulse`, { method: 'POST' })
    emit('notify', { message: `已测试控制点「${join.name}」`, isError: false })
  }, `控制点「${join.name}」测试已发送`)
}

// 控制点行右键菜单：复制到其他教室、编辑、测试（中控在线才可用）、删除。
function joinContextMenuItems(join: JoinMapping): MenuItem[] {
  return [
    {
      key: `join-copy-${join.id}`,
      label: '复制到教室',
      icon: 'copy',
      onSelect: () => openCopyJoin(join),
    },
    {
      key: `join-edit-${join.id}`,
      label: '编辑',
      icon: 'edit',
      onSelect: () => openEditJoin(join),
    },
    {
      key: `join-test-${join.id}`,
      label: '测试',
      icon: 'play',
      disabled: !configuredRoom.value?.controller?.isOnline,
      onSelect: () => void testJoin(join),
    },
    menuSeparator('sep-delete'),
    {
      key: `join-delete-${join.id}`,
      label: '删除',
      icon: 'x',
      danger: true,
      onSelect: () => void deleteJoin(join),
    },
  ]
}
// 控制点拖拽排序：dragstart 记录来源并写入 dataTransfer，dragover 标记目标，drop 后重排保存。
function startJoinDrag(event: DragEvent, join: JoinMapping) {
  draggingJoinId.value = join.id
  dragOverJoinId.value = ''
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('text/plain', join.id)
  }
}

// 仅允许把拖拽项放到其他控制点上，标记悬停目标供样式高亮。
function dragJoinOver(event: DragEvent, join: JoinMapping) {
  if (!draggingJoinId.value || draggingJoinId.value === join.id) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  dragOverJoinId.value = join.id
}

function clearJoinDragOver(join: JoinMapping) {
  if (dragOverJoinId.value === join.id) dragOverJoinId.value = ''
}

function endJoinDrag() {
  draggingJoinId.value = ''
  dragOverJoinId.value = ''
}

// 放置控制点：把来源项移到目标位置，先更新本地列表再异步保存完整顺序。
function dropJoin(event: DragEvent, target: JoinMapping) {
  event.preventDefault()
  const sourceId = draggingJoinId.value
  endJoinDrag()
  if (!sourceId || sourceId === target.id) return

  const previous = [...joinRows.value]
  const rows = [...previous]
  const from = rows.findIndex((join) => join.id === sourceId)
  const to = rows.findIndex((join) => join.id === target.id)
  if (from < 0 || to < 0) return

  rows.splice(to, 0, rows.splice(from, 1)[0])
  joinRows.value = rows
  void saveJoinOrder(previous)
}

// 保存控制点顺序（提交 mappingIds）：成功后通知父级刷新，失败恢复到拖拽前顺序。
async function saveJoinOrder(previous: JoinMapping[]) {
  const controller = configuredRoom.value?.controller
  if (!controller) return
  busy.value = true
  try {
    await request(`/api/controllers/${controller.id}/joins/order`, {
      method: 'PUT',
      body: JSON.stringify({ mappingIds: joinRows.value.map((join) => join.id) }),
    })
    emit('roomsChanged')
    emit('notify', { message: '控制点顺序已更新', isError: false })
  } catch (error) {
    // 保存失败时恢复拖拽前的顺序，避免界面与服务端不一致。
    joinRows.value = previous
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// 打开「复制单个控制点」弹窗并清空目标选择。
function openCopyJoin(join: JoinMapping) {
  copyingJoin.value = join
  copyingAll.value = false
  copyTargetControllerIds.value = []
}

// 打开「复制全部控制点」弹窗并清空目标选择。
function openCopyAll() {
  copyingJoin.value = null
  copyingAll.value = true
  copyTargetControllerIds.value = []
}

function selectAllCopyTargets() {
  copyTargetControllerIds.value = copyTargetRooms.value
    .map((room) => room.controller?.id)
    .filter((id): id is string => Boolean(id))
}

function clearCopyTargets() {
  copyTargetControllerIds.value = []
}

// 关闭复制弹窗并清空复制模式与目标选择。
function closeCopyJoin() {
  copyingJoin.value = null
  copyingAll.value = false
  copyTargetControllerIds.value = []
}

// 执行复制：单个控制点走 /api/joins/:id/copy，全部走 /api/controllers/:id/joins/copy-all，
// 请求体为目标中控 ID 列表；成功后关闭弹窗、通知父级并按返回数量提示。
async function copyJoin() {
  if (copyTargetControllerIds.value.length === 0) return
  if (!copyingJoin.value && !copyingAll.value) return
  const joinName = copyingJoin.value?.name
  const controller = configuredRoom.value?.controller
  if (!controller) return
  const isCopyAll = copyingAll.value
  busy.value = true
  try {
    const path = copyingJoin.value
      ? `/api/joins/${copyingJoin.value.id}/copy`
      : `/api/controllers/${controller.id}/joins/copy-all`
    const response = await request(path, {
      method: 'POST',
      body: JSON.stringify({ controllerIds: copyTargetControllerIds.value }),
    })
    const result = (await response.json()) as { copiedCount: number; controlPointCount?: number }
    closeCopyJoin()
    emit('roomsChanged')
    if (isCopyAll) {
      emit('notify', {
        message: `已向 ${result.copiedCount} 个教室复制全部 ${result.controlPointCount ?? 0} 个控制点`,
        isError: false,
      })
    } else {
      emit('notify', {
        message: `控制点“${joinName}”已复制到 ${result.copiedCount} 个教室`,
        isError: false,
      })
    }
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// 离开设置页时释放摄像头预览会话。
onBeforeUnmount(() => {
  stopCameraPreview()
})

// 合法 Join 号须为 MIN_JOIN_NUMBER–MAX_JOIN_NUMBER 之间的整数。
function isValidJoinNumber(value: unknown): value is number {
  return (
    typeof value === 'number' &&
    Number.isInteger(value) &&
    value >= MIN_JOIN_NUMBER &&
    value <= MAX_JOIN_NUMBER
  )
}

// 0/空值表示不配置使能 Join，其他有效值须与发送、状态 Join 的范围一致。
function isValidOptionalJoinNumber(value: unknown): boolean {
  return value === null || value === '' || value === 0 || isValidJoinNumber(value)
}
</script>

<template>
  <div class="panel-body">
    <div class="controller-layout">
      <div v-if="sortedRooms.length" class="panel room-finder">
        <strong class="panel-head">选择教室</strong>
        <div class="controller-search">
          <RoomCascader v-model="configuredRoomId" stacked select-room :rooms="rooms" />
        </div>
        <RoomTree :groups="controllerGroups" :selected-id="configuredRoomId" label="选择教室"
          @select="configuredRoomId = $event">
          <template #status="{ room }">
            <span class="dot" :class="`is-${roomStatusTone(room)}`"></span>
          </template>
          <template #meta="{ room }">{{ room.controller?.joins.length ?? 0 }}</template>
        </RoomTree>
      </div>

      <div v-if="configuredRoom" class="controller-panel">
        <div class="settings-section-head is-flush">
          <div>
            <span class="eyebrow">
              {{ buildingOf(configuredRoom) }} / {{ floorOf(configuredRoom) }}
            </span>
            <h3>{{ configuredRoom.name }}</h3>
            <p class="panel-sub">
              <template v-if="configuredRoom.controller">
                {{ configuredRoom.controller.name }} · {{ controllerAddress(configuredRoom.controller) }}
              </template>
              <template v-else>尚未接入中控</template>
            </p>
          </div>
          <div class="row">
            <StatusPill :tone="roomStatusTone(configuredRoom)" :label="roomStatusLabel(configuredRoom)" dot />
            <button type="button" class="btn btn-quiet btn-sm" @click="emit('selectRoom', configuredRoom.id)">
              转到教室操作
            </button>
          </div>
        </div>

        <div v-if="configuredRoom.controller?.lastError" class="banner is-warning" role="status">
          <UiIcon name="alert" :size="16" />
          <div>
            <strong>最近一次连接错误</strong>
            <p>{{ configuredRoom.controller.lastError }}</p>
          </div>
        </div>

        <form class="controller-form-grid" @submit.prevent="saveController">
          <div class="field">
            中控类型
            <SelectField v-model="controllerForm.adapterType" :options="adapterTypeOptions" label="中控类型" />
          </div>
          <label class="field">
            主机地址
            <input name="host" v-model="controllerForm.host" class="input" required />
          </label>
          <label class="field">
            TCP 端口
            <input name="port" v-model.number="controllerForm.port" class="input" type="number" min="1" max="65535"
              required />
          </label>
          <label class="field">
            客户端 IPID
            <input name="ipid" v-model.number="controllerForm.ipid" class="input" type="number" min="0" max="254"
              required />
          </label>
          <label v-if="configuredRoom.controller" class="checkbox">
            <input name="enabled" v-model="controllerForm.enabled" type="checkbox" />
            启用连接
          </label>
          <div class="controller-form-actions">
            <button class="btn btn-primary" :disabled="busy">
              {{ configuredRoom.controller ? '保存中控' : '连接中控' }}
            </button>
          </div>
          <div class="controller-form-actions">
            <button v-if="configuredRoom.controller" type="button" class="btn btn-danger-quiet btn-sm" :disabled="busy"
              @click="deleteController">
              删除
            </button>
          </div>
        </form>
        <p class="form-note">保存后后台会自动重连；状态以中控实际回报为准，尚未回报时按低电平（关闭）显示。</p>

        <div class="join-config">
          <div class="join-config-heading">
            <div>
              <h3>控制点</h3>
              <p class="panel-sub">拖动左侧手柄可调整操作台中的按钮顺序。</p>
            </div>
            <div class="row">
              <span class="text-xs muted">{{ configuredRoom.controller?.joins.length ?? 0 }} 个</span>
              <button v-if="configuredRoom.controller && joinRows.length" type="button" class="btn btn-quiet btn-sm"
                @click="openCopyAll">
                全部复制到教室
              </button>
              <button v-if="configuredRoom.controller" type="button" class="btn btn-primary btn-sm"
                @click="openCreateJoin">
                <UiIcon name="plus" :size="14" />添加控制点
              </button>
            </div>
          </div>

          <template v-if="configuredRoom.controller">
            <div class="automation-layout">
              <div v-if="joinRows.length" class="main-table-head join-config-row">
                <div></div>
                <div>控制点</div>
                <div>发送</div>
                <div>状态</div>
                <div>使能</div>
                <div>确认</div>
                <div class="table-actions">操作</div>
              </div>
              <div v-if="joinRows.length" class="table-wrap room-table-wrap">
                <ContextMenu v-for="join in joinRows" :key="join.id" :items="joinContextMenuItems(join)"
                  :label="`控制点 ${join.name} 快捷操作`">
                  <div class="main-table-body join-config-row" :class="{
                    'is-dragging': draggingJoinId === join.id,
                    'is-drag-over': dragOverJoinId === join.id,
                  }" @dragover="dragJoinOver($event, join)" @dragleave="clearJoinDragOver(join)"
                    @drop="dropJoin($event, join)">
                    <span class="join-type-icon join-drag-handle" draggable="true" title="拖动调整控制台按钮顺序"
                      aria-label="拖动调整顺序" @dragstart="startJoinDrag($event, join)" @dragend="endJoinDrag">
                      <UiIcon name="drag" :size="14" />
                    </span>
                    <strong>{{ join.name }}</strong>
                    <span class="join-kind">{{ join.sendJoinNumber }}</span>
                    <span class="join-kind">{{ join.stateJoinNumber }}</span>
                    <span class="join-kind">{{ join.enableJoinNumber }}</span>
                    <span class="join-kind">{{ join.showConfirmationPopup ? '需确认' : '直接发送' }} </span>
                    <div class="join-config-actions">
                      <button class="btn btn-quiet btn-sm" @click="openCopyJoin(join)">复制到教室</button>
                      <button class="btn btn-quiet btn-sm" @click="openEditJoin(join)">编辑</button>
                      <button class="btn btn-quiet btn-sm" :disabled="!configuredRoom.controller?.isOnline"
                        @click="testJoin(join)">测试</button>
                      <button class="btn btn-danger-quiet btn-sm" @click="deleteJoin(join)">删除</button>
                    </div>
                  </div>
                </ContextMenu>
              </div>
              <p v-else class="empty-history text-sm muted">
                该中控还没有控制点，点击「添加控制点」创建 Join 映射后即可在操作台操作。
              </p>
            </div>
          </template>

          <EmptyState v-else icon="connection" title="尚未配置中控" description="先保存中控连接信息，之后即可添加 CIP 控制点。" />
        </div>

        <!-- 摄像头通过 RTSP 接入 MediaMTX，一个教室可接入多路并以 WebRTC 播放。 -->
        <div class="camera-config">
          <div class="join-config-heading">
            <div>
              <h3>网络摄像头</h3>
              <p class="panel-sub">支持一个教室接入多路 RTSP 摄像头，MediaMTX 会转为 WebRTC 并在「教室操作」中切换查看。</p>
            </div>
            <div class="row">
              <span class="text-xs muted">{{ configuredRoomCameras.length }} 路</span>
              <button type="button" class="btn btn-primary btn-sm" :disabled="busy" @click="openCreateCamera">
                <UiIcon name="plus" :size="14" />添加摄像头
              </button>
            </div>
          </div>

          <div v-if="configuredRoomCameras.length" class="table-wrap room-table-wrap">
            <div class="main-table-head camera-table">
              <span>摄像头名称</span><span>RTSP 地址</span><span>用户名</span><span class="table-actions">操作</span>
            </div>
            <div v-for="(camera, index) in configuredRoomCameras" :key="camera.id || index"
              class="main-table-body camera-table">
              <strong>{{ cameraDisplayName(camera, index) }}</strong>
              <span class="text-xs mono">{{ camera.cameraRtspUrl || '—' }}</span>
              <span class="text-xs">{{ camera.cameraUsername || '—' }}</span>
              <div class="table-actions">
                <button type="button" class="btn btn-quiet btn-sm" :disabled="busy"
                  @click="openCameraPreview(camera)">预览</button>
                <button type="button" class="btn btn-quiet btn-sm" :disabled="busy"
                  @click="openEditCamera(camera)">编辑</button>
                <button type="button" class="btn btn-danger-quiet btn-sm" :disabled="busy || !camera.id"
                  @click="deleteCamera(camera)">删除</button>
              </div>
            </div>
          </div>
          <p v-else class="empty-history text-sm muted">
            还没有接入摄像头，点击「添加摄像头」在弹窗中填写连接信息。
          </p>
          <p class="form-note">品牌预设适用于常见型号；如无法播放，请选择自定义并参考设备说明书。账号密码请单独填写，不要放进 URL。</p>
        </div>
      </div>

      <EmptyState v-else icon="room" title="请先添加教室" description="创建教室后才能配置教室设备。">
        <button type="button" class="btn btn-outline btn-sm empty-action" @click="emit('navigate', 'rooms')">
          去添加教室
        </button>
      </EmptyState>
    </div>

    <div v-if="joinDialogOpen" class="dialog-overlay" @click.self="closeJoinDialog"
      @keydown.esc.stop.prevent="closeJoinDialog">
      <section class="dialog" role="dialog" aria-modal="true" aria-labelledby="join-form-title">
        <h2 id="join-form-title">{{ joinDialogTargetId ? '编辑控制点' : '添加控制点' }}</h2>
        <p class="panel-sub">
          分别配置发送、状态接收与使能接收 Join；使能 Join 填 0 表示不设置并默认允许，只限制手动操作。
        </p>
        <form @submit.prevent="submitJoin">
          <div class="dialog-body stack">
            <label class="field">
              命令名称
              <input name="join-name" autocomplete="off" v-model="joinForm.name" class="input" placeholder="例如：上课"
                :maxlength="MAX_NAME_LENGTH" required />
              <span v-if="duplicateJoinName" class="form-note is-error">已存在同名控制点，请换一个名称</span>
            </label>
            <div class="join-number-fields">
              <label class="field">
                发送 Join
                <input name="sendJoinNumber" v-model.number="joinForm.sendJoinNumber" class="input" type="number"
                  :min="MIN_JOIN_NUMBER" :max="MAX_JOIN_NUMBER" required />
                <span v-if="sendJoinConflict" class="form-note is-error">已被「{{ sendJoinConflict.name }}」占用</span>
              </label>
              <label class="field">
                状态接收
                <input name="stateJoinNumber" v-model.number="joinForm.stateJoinNumber" class="input" type="number"
                  :min="MIN_JOIN_NUMBER" :max="MAX_JOIN_NUMBER" required />
              </label>
              <label class="field">
                使能接收
                <input name="enableJoinNumber" v-model.number="joinForm.enableJoinNumber" class="input" type="number"
                  min="0" :max="MAX_JOIN_NUMBER" placeholder="0 = 不设置" />
              </label>
            </div>
            <label class="checkbox" title="发送指令或删除该控制点前显示确认弹窗">
              <input name="showConfirmationPopup" v-model="joinForm.showConfirmationPopup" type="checkbox" />
              操作前确认
            </label>
          </div>
          <div class="form-actions">
            <button type="button" class="btn btn-quiet" @click="closeJoinDialog">取消</button>
            <button type="submit" class="btn btn-primary"
              :disabled="busy || !!sendJoinConflict || !!duplicateJoinName">{{
                busy ? '保存中…' : '保存' }}</button>
          </div>
        </form>
      </section>
    </div>

    <div v-if="cameraDialogOpen" class="dialog-overlay" @click.self="closeCameraDialog"
      @keydown.esc.stop.prevent="closeCameraDialog">
      <section class="dialog is-wide" role="dialog" aria-modal="true" aria-labelledby="camera-form-title">
        <h2 id="camera-form-title">{{ cameraDialogTargetId ? '编辑摄像头' : '添加摄像头' }}</h2>
        <p class="panel-sub">
          配置摄像头名称、RTSP 地址与登录凭据；保存后 MediaMTX 会按需拉流并转成 WebRTC 播放。
        </p>
        <form @submit.prevent="saveCamera">
          <div class="dialog-body stack">
            <label class="field">
              摄像头名称
              <input name="cameraName" v-model="cameraForm.name" class="input" placeholder="例如：讲台全景"
                :maxlength="MAX_NAME_LENGTH" required />
              <span v-if="duplicateCameraName" class="form-note is-error">已存在同名摄像头，请换一个名称</span>
            </label>
            <div class="controller-form-grid">
              <div class="field">
                摄像头品牌
                <SelectField v-model="cameraForm.brand" :options="cameraBrandOptions" label="摄像头品牌" />
              </div>
              <label v-if="cameraForm.brand === 'custom'" class="field field-wide">
                RTSP 地址
                <input name="cameraRtspUrl" v-model="cameraForm.rtspUrl" class="input" type="url"
                  placeholder="rtsp://192.168.1.64:554/stream" :maxlength="MAX_CAMERA_RTSP_URL_LENGTH"
                  autocomplete="off" />
              </label>
              <template v-else>
                <label class="field">
                  摄像头地址（IPv4）
                  <input name="cameraHost" v-model.trim="cameraForm.host" class="input" placeholder="例如 192.168.1.64"
                    :maxlength="MAX_HOST_LENGTH"
                    pattern="((25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])"
                    required autocomplete="off" />
                </label>
                <label class="field">
                  RTSP 端口
                  <input name="cameraPort" v-model.number="cameraForm.port" class="input" type="number" min="1"
                    max="65535" required />
                </label>
                <label v-if="cameraForm.brand !== 'kedacom'" class="field">
                  通道号
                  <input name="cameraChannel" v-model.number="cameraForm.channel" class="input" type="number" min="1"
                    max="99" required />
                </label>
                <div class="field">
                  码流
                  <SelectField v-model="cameraForm.stream" :options="cameraStreamOptions" label="摄像头码流" />
                </div>
                <label class="field field-wide">
                  RTSP 地址（自动生成，只读）
                  <input class="input" type="text" :value="cameraForm.host ? generatedCameraUrl : ''"
                    placeholder="填写摄像头地址后自动生成" readonly />
                </label>
              </template>
              <label class="field">
                用户名
                <input name="cameraUsername" v-model="cameraForm.username" class="input"
                  :maxlength="MAX_CAMERA_USERNAME_LENGTH" autocomplete="off" />
              </label>
              <label class="field">
                密码
                <input name="cameraPassword" v-model="cameraForm.password" class="input" type="password"
                  :maxlength="MAX_CAMERA_PASSWORD_LENGTH" autocomplete="new-password"
                  :placeholder="cameraDialogTargetId ? '留空表示不修改' : '摄像头密码'" />
              </label>
            </div>
          </div>
          <div class="form-actions">
            <button type="button" class="btn btn-quiet" @click="closeCameraDialog">取消</button>
            <button type="submit" class="btn btn-primary" :disabled="busy || duplicateCameraName || !generatedCameraUrl">
              {{ busy ? '保存中…' : cameraDialogTargetId ? '保存' : '添加' }}
            </button>
          </div>
        </form>
      </section>
    </div>

    <div v-if="previewTarget" class="dialog-overlay" @click.self="closeCameraPreview"
      @keydown.esc.stop.prevent="closeCameraPreview">
      <section class="dialog is-wide" role="dialog" aria-modal="true" aria-labelledby="camera-preview-title">
        <h2 id="camera-preview-title">摄像头预览 · {{ previewTargetName }}</h2>
        <p class="panel-sub">
          通过视频服务实时预览当前摄像头画面；关闭弹窗会同时结束本次播放会话。
        </p>
        <div class="dialog-body">
          <div class="control-video-frame has-camera camera-preview-frame"
            :class="{
              'is-error': previewPlaybackState === 'error',
              'is-loading': previewPlaybackState === 'connecting' || previewPlaybackState === 'idle',
              'is-blocked': previewPlaybackState === 'blocked',
            }">
            <video ref="previewVideoEl" class="control-video-stream" muted autoplay playsinline
              :aria-label="`${previewTargetName} 预览画面`" />
            <span v-if="previewPlaybackState === 'connecting' || previewPlaybackState === 'idle'"
              class="control-video-empty" role="status">
              <UiIcon name="video" :size="26" />
              <strong>正在连接摄像头画面…</strong>
              <span>正在通过视频服务建立实时连接，请稍候。</span>
            </span>
            <span v-else-if="previewPlaybackState === 'error'" class="control-video-empty" role="alert">
              <UiIcon name="video" :size="26" />
              <strong>摄像头画面无法显示</strong>
              <span>{{ previewError?.message || '请稍后重试；若持续失败请检查摄像头与视频服务。' }}</span>
              <button v-if="previewError?.retryable !== false" type="button" class="btn btn-outline btn-sm"
                @click="reloadCameraPreview">重新连接</button>
            </span>
            <span v-else-if="previewPlaybackState === 'blocked'" class="control-video-empty" role="status">
              <UiIcon name="video" :size="26" />
              <strong>浏览器阻止了视频自动播放</strong>
              <span>请点击下方按钮开始播放摄像头画面。</span>
              <button type="button" class="btn btn-outline btn-sm" @click="resumeCameraPreview">播放画面</button>
            </span>
          </div>
        </div>
        <div class="dialog-actions">
          <button type="button" class="btn btn-quiet" @click="closeCameraPreview">关闭</button>
          <button type="button" class="btn btn-outline" :disabled="previewPlaybackState === 'connecting'"
            @click="reloadCameraPreview">重新连接</button>
        </div>
      </section>
    </div>

    <div v-if="copyingJoin || copyingAll" class="dialog-overlay" @click.self="closeCopyJoin"
      @keydown.esc.stop.prevent="closeCopyJoin">
      <section class="dialog is-wide" role="dialog" aria-modal="true" aria-labelledby="copy-join-title">
        <h2 id="copy-join-title">{{ copyingAll ? '全部复制控制点到教室' : '复制控制点到教室' }}</h2>
        <p v-if="copyingAll">
          将复制当前教室的全部控制点。目标教室原有控制点会全部删除，关联的定时任务会一并删除。
        </p>
        <p v-else>
          将“{{ copyingJoin?.name }}”复制到选中的教室；若发送 Join 冲突，将覆盖目标教室中的同 Join 控制点。
        </p>
        <template v-if="copyTargetRooms.length">
          <div class="copy-targets-head">
            <span class="text-xs muted">
              已选 {{ copyTargetControllerIds.length }} / {{ copyTargetRooms.length }} 间教室
            </span>
            <div class="copy-targets-actions">
              <button type="button" class="btn btn-quiet btn-sm" @click="selectAllCopyTargets">全选</button>
              <button type="button" class="btn btn-quiet btn-sm" @click="clearCopyTargets">清空</button>
            </div>
          </div>
          <div class="copy-targets">
            <label v-for="room in copyTargetRooms" :key="room.id" class="checkbox">
              <input name="controllerId" v-model="copyTargetControllerIds" type="checkbox"
                :value="room.controller!.id" />
              {{ buildingOf(room) }} / {{ floorOf(room) }} / {{ room.name }}
            </label>
          </div>
        </template>
        <EmptyState v-else icon="connection" title="暂无其他已配置中控的教室" description="先为其他教室接入中控后再复制。" />
        <div class="dialog-actions">
          <button type="button" class="btn btn-quiet" @click="closeCopyJoin">取消</button>
          <button type="button" class="btn btn-primary" :disabled="busy || copyTargetControllerIds.length === 0"
            @click="copyJoin">
            {{ busy ? '复制中…' : '确认复制' }}
          </button>
        </div>
      </section>
    </div>
  </div>
</template>
