<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { request, toErrorMessage } from '../../api'
import { useAsyncAction } from '../../lib/action'
import { useConfirm } from '../../lib/confirm'
import { cameraAddressFromUrl, cameraBrandOptions, cameraRtspUrl, cameraStreamOptions } from '../../lib/camera'
import {
  buildingOf,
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
  // ControllerTypeOption 类型：限定Controller Type Option可用的数据形状或取值。
  type ControllerTypeOption,
  // JoinMapping 类型：限定Join Mapping可用的数据形状或取值。
  type JoinMapping,
  // Room 类型：限定Room可用的数据形状或取值。
  type Room,
  // SettingsSection 类型：限定Settings Section可用的数据形状或取值。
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
// props 常量：保存props的当前状态或计算值。
const props = defineProps<{
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // controllerTypes 字段：存放controller Types对应的状态、配置或业务数据。
  controllerTypes: ControllerTypeOption[]
  // modelValue 字段：存放model Value对应的状态、配置或业务数据。
  modelValue: string
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  'update:modelValue': [roomId: string]
  // roomsChanged 字段：存放rooms Changed对应的状态、配置或业务数据。
  roomsChanged: []
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
  // navigate 字段：存放navigate对应的状态、配置或业务数据。
  navigate: [section: SettingsSection]
  // selectRoom 字段：存放select Room对应的状态、配置或业务数据。
  selectRoom: [roomId: string]
}>()

// busy、run 常量：分别保存解构或声明所得的字段或状态。
const { busy, run } = useAsyncAction((payload) => emit('notify', payload))
// confirmAction 常量：保存confirm Action的当前状态或计算值。
const confirmAction = useConfirm({ actionLabel: '确认执行' })

// configuredRoomId 常量：保存关联对象的唯一标识。
const configuredRoomId = computed({
  // get 字段：存放get对应的状态、配置或业务数据。
  get: () => props.modelValue,
  // set 字段：存放set对应的状态、配置或业务数据。
  set: (roomId: string) => emit('update:modelValue', roomId),
})

// controllerForm 常量：保存controller Form的当前状态或计算值。
const controllerForm = reactive({
  // adapterType 字段：存放adapter Type对应的状态、配置或业务数据。
  adapterType: '',
  // host 字段：存放host对应的状态、配置或业务数据。
  host: '',
  // port 字段：存放port对应的状态、配置或业务数据。
  port: 0,
  // ipid 字段：存放关联对象的唯一标识。
  ipid: 0,
  // enabled 字段：表示对应条件是否成立或功能是否启用。
  enabled: true,
})

// 密码不回显，留空即沿用已保存的密码。
const cameraForm = reactive({
  ...cameraAddressFromUrl(''),
  // username 字段：存放username对应的状态、配置或业务数据。
  username: '',
  // password 字段：存放password对应的状态、配置或业务数据。
  password: '',
})

// generatedCameraUrl 常量：根据依赖状态实时派生generated Camera Url。
const generatedCameraUrl = computed(() => cameraRtspUrl(cameraForm))

// adapterTypeOptions 常量：保存界面选项及展示元数据。
const adapterTypeOptions = computed(() =>
  props.controllerTypes.map((type) => ({ value: type.key, label: type.displayName })),
)
// 添加与编辑共用同一份表单状态，joinDialogTargetId 为空表示新建。
const joinForm = reactive({
  // name 字段：存放name对应的状态、配置或业务数据。
  name: '',
  // sendJoinNumber 字段：存放send Join Number对应的状态、配置或业务数据。
  sendJoinNumber: 1,
  // stateJoinNumber 字段：存放state Join Number对应的状态、配置或业务数据。
  stateJoinNumber: 2,
  // enableJoinNumber 字段：存放enable Join Number对应的状态、配置或业务数据。
  enableJoinNumber: 0 as number | null,
  // showConfirmationPopup 字段：存放show Confirmation Popup对应的状态、配置或业务数据。
  showConfirmationPopup: true,
})
// joinDialogOpen 常量：表示对应条件是否成立或功能是否启用。
const joinDialogOpen = ref(false)
// joinDialogTargetId 常量：保存关联对象的唯一标识。
const joinDialogTargetId = ref('')
// joinDialogVersion 常量：保存join Dialog Version的响应式界面状态。
const joinDialogVersion = ref<number | null>(null)
// copyingJoin 常量：保存copying Join的响应式界面状态。
const copyingJoin = ref<JoinMapping | null>(null)
// copyingAll 常量：保存copying All的响应式界面状态。
const copyingAll = ref(false)
// copyTargetControllerIds 常量：保存关联对象标识的集合。
const copyTargetControllerIds = ref<string[]>([])

// 控制点顺序以接口返回的 SortOrder 为准，拖拽时先更新本地列表再保存。
const joinRows = ref<JoinMapping[]>([])
// draggingJoinId 常量：保存关联对象的唯一标识。
const draggingJoinId = ref('')
// dragOverJoinId 常量：保存关联对象的唯一标识。
const dragOverJoinId = ref('')

// sortedRooms 常量：保存待展示或处理的对象集合。
const sortedRooms = computed(() => sortRoomsByLocation(props.rooms))
// 中控页使用楼栋 → 楼层 → 教室三级选择，并保留列表快速浏览。
const controllerGroups = computed(() => groupRoomsByBuilding(sortedRooms.value))
// configuredRoom 常量：根据依赖状态实时派生configured Room。
const configuredRoom = computed(
  () => props.rooms.find((room) => room.id === configuredRoomId.value) ?? null,
)
// copyTargetRooms 常量：保存待展示或处理的对象集合。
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
  // name 常量：保存name的当前状态或计算值。
  const name = joinForm.name.trim()
  if (!name) return null
  return joinRows.value.find(
    (join) => join.id !== joinDialogTargetId.value && join.name === name,
  ) ?? null
})

watch(
  configuredRoomId,
  () => {
    // fillControllerForm 方法：执行该对象的fill Controller Form操作并更新或返回所需状态。
    fillControllerForm()
    // fillCameraForm 方法：执行该对象的fill Camera Form操作并更新或返回所需状态。
    fillCameraForm()
  },
  { immediate: true },
)

// 中控类型晚于组件加载时补一次默认地址，避免表单停留在空值。
watch(
  () => props.controllerTypes,
  () => {
    if (!controllerForm.adapterType) fillControllerForm()
  },
  { immediate: true },
)

watch(
  () => configuredRoom.value?.controller?.joins,
  (joins) => {
    joinRows.value = joins ? [...joins] : []
  },
  { immediate: true },
)

// fillControllerForm：处理与fill Controller Form相关的输入并更新或返回调用方所需状态。
function fillControllerForm() {
  // controller 常量：保存controller的当前状态或计算值。
  const controller = configuredRoom.value?.controller
  // adapterType 常量：保存adapter Type的当前状态或计算值。
  const adapterType =
    props.controllerTypes.find((type) => type.key === controller?.adapterType) ?? props.controllerTypes[0]
  controllerForm.adapterType = controller?.adapterType ?? adapterType?.key ?? ''
  controllerForm.host = controller?.host ?? adapterType?.defaultHost ?? ''
  controllerForm.port = controller?.port ?? adapterType?.defaultPort ?? 0
  controllerForm.ipid = controller?.ipid ?? adapterType?.defaultIpid ?? 0
  controllerForm.enabled = controller?.enabled ?? true
}

// fillCameraForm：处理与fill Camera Form相关的输入并更新或返回调用方所需状态。
function fillCameraForm() {
  // applyCameraForm 方法：执行该对象的apply Camera Form操作并更新或返回所需状态。
  applyCameraForm(configuredRoom.value?.camera ?? null)
}

// applyCameraForm：处理与apply Camera Form相关的输入并更新或返回调用方所需状态。
function applyCameraForm(camera: Room['camera']) {
  Object.assign(cameraForm, cameraAddressFromUrl(camera?.cameraRtspUrl ?? ''))
  cameraForm.username = camera?.cameraUsername ?? ''
  // 密码不回显：切换教室或移除摄像头后清空，留空提交表示沿用已保存的密码。
  cameraForm.password = ''
}

// saveController：处理与save Controller相关的输入并更新或返回调用方所需状态。
async function saveController() {
  // room 常量：保存room的当前状态或计算值。
  const room = configuredRoom.value
  if (!room) return
  // 中控类型来自服务端能力列表，为空时不再由原生 required 拦截，这里对齐同样的提示。
  if (!controllerForm.adapterType) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '请选择中控类型。', isError: true })
    return
  }
  // controller 常量：保存controller的当前状态或计算值。
  const controller = room.controller
  await run(async () => {
    // 已有连接使用 PUT 更新；首次接入则通过房间子资源创建。
    if (controller) {
      await request(`/api/controllers/${controller.id}`, {
        // method 字段：存放method对应的状态、配置或业务数据。
        method: 'PUT',
        // body 字段：存放body对应的状态、配置或业务数据。
        body: JSON.stringify(controllerForm),
      })
    } else {
      await request(`/api/rooms/${room.id}/controller`, {
        // method 字段：存放method对应的状态、配置或业务数据。
        method: 'POST',
        // body 字段：存放body对应的状态、配置或业务数据。
        body: JSON.stringify({
          // adapterType 字段：存放adapter Type对应的状态、配置或业务数据。
          adapterType: controllerForm.adapterType,
          // host 字段：存放host对应的状态、配置或业务数据。
          host: controllerForm.host,
          // port 字段：存放port对应的状态、配置或业务数据。
          port: controllerForm.port,
          // ipid 字段：存放关联对象的唯一标识。
          ipid: controllerForm.ipid,
        }),
      })
    }
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, controller ? `中控「${controller.name}」配置已更新` : '中控接入配置已保存，后台正在连接')
}

// saveCamera：处理与save Camera相关的输入并更新或返回调用方所需状态。
async function saveCamera() {
  // room 常量：保存room的当前状态或计算值。
  const room = configuredRoom.value
  if (!room) return
  // rtspUrl 常量：保存rtsp Url的当前状态或计算值。
  const rtspUrl = generatedCameraUrl.value
  await run(async () => {
    await request(`/api/rooms/${room.id}/camera`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({
        rtspUrl,
        // username 字段：存放username对应的状态、配置或业务数据。
        username: cameraForm.username.trim(),
        // password 字段：存放password对应的状态、配置或业务数据。
        password: cameraForm.password,
      }),
    })
    cameraForm.password = ''
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, rtspUrl ? `教室「${room.name}」摄像头配置已保存` : `教室「${room.name}」摄像头已移除`)
}

// clearCamera：清空相应状态、选择或提示。
async function clearCamera() {
  // room 常量：保存room的当前状态或计算值。
  const room = configuredRoom.value
  if (!room) return
  if (!(await confirmAction(`移除教室「${room.name}」的网络摄像头配置？操作台将不再显示画面。`))) return
  await run(async () => {
    await request(`/api/rooms/${room.id}/camera`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ rtspUrl: '' }),
    })
    // applyCameraForm 方法：执行该对象的apply Camera Form操作并更新或返回所需状态。
    applyCameraForm(null)
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `教室「${room.name}」摄像头已移除`)
}

// deleteController：移除相应数据或状态。
async function deleteController() {
  // controller 常量：保存controller的当前状态或计算值。
  const controller = configuredRoom.value?.controller
  if (!controller) return
  if (!(await confirmAction(`移除中控「${controller.name}」及其控制点？关联的定时任务会一并删除。`))) return
  await run(async () => {
    await request(`/api/controllers/${controller.id}`, { method: 'DELETE' })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `中控「${controller.name}」已移除`)
}

// nextAvailableSendJoinNumber：处理与next Available Send Join Number相关的输入并更新或返回调用方所需状态。
function nextAvailableSendJoinNumber(): number {
  // used 常量：保存used的当前状态或计算值。
  const used = new Set(joinRows.value.map((join) => join.sendJoinNumber))
  // candidate 变量：保存相关事件或状态的时间值。
  let candidate = MIN_JOIN_NUMBER
  while (used.has(candidate) && candidate < MAX_JOIN_NUMBER) {
    candidate += 1
  }
  return candidate
}

// openCreateJoin：处理与open Create Join相关的输入并更新或返回调用方所需状态。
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

// openEditJoin：处理与open Edit Join相关的输入并更新或返回调用方所需状态。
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

// closeJoinDialog：处理与close Join Dialog相关的输入并更新或返回调用方所需状态。
function closeJoinDialog() {
  joinDialogOpen.value = false
  joinDialogTargetId.value = ''
  joinDialogVersion.value = null
}

// submitJoin：处理与submit Join相关的输入并更新或返回调用方所需状态。
async function submitJoin() {
  if (busy.value) return
  // controller 常量：保存controller的当前状态或计算值。
  const controller = configuredRoom.value?.controller
  if (!controller) return
  // name 常量：保存name的当前状态或计算值。
  const name = joinForm.name.trim()
  if (
    !name ||
    !isValidJoinNumber(joinForm.sendJoinNumber) ||
    !isValidJoinNumber(joinForm.stateJoinNumber) ||
    !isValidOptionalJoinNumber(joinForm.enableJoinNumber)
  ) {
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `请填写控制点名称，并确保发送、状态 Join 在 ${MIN_JOIN_NUMBER} 到 ${MAX_JOIN_NUMBER} 之间；使能 Join 可为 0 或 ${MIN_JOIN_NUMBER} 到 ${MAX_JOIN_NUMBER}。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: true,
    })
    return
  }
  if (sendJoinConflict.value) {
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `发送 Join ${joinForm.sendJoinNumber} 已被控制点「${sendJoinConflict.value.name}」占用，请改用其他发送 Join。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: true,
    })
    return
  }
  if (duplicateJoinName.value) {
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `控制点「${duplicateJoinName.value.name}」已存在，请使用其他名称。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: true,
    })
    return
  }

  // targetId 常量：保存关联对象的唯一标识。
  const targetId = joinDialogTargetId.value
  // payload 常量：保存payload的当前状态或计算值。
  const payload = {
    name,
    // sendJoinNumber 字段：存放send Join Number对应的状态、配置或业务数据。
    sendJoinNumber: joinForm.sendJoinNumber,
    // stateJoinNumber 字段：存放state Join Number对应的状态、配置或业务数据。
    stateJoinNumber: joinForm.stateJoinNumber,
    // enableJoinNumber 字段：存放enable Join Number对应的状态、配置或业务数据。
    enableJoinNumber: Number(joinForm.enableJoinNumber) || 0,
    // showConfirmationPopup 字段：存放show Confirmation Popup对应的状态、配置或业务数据。
    showConfirmationPopup: joinForm.showConfirmationPopup,
    // version 字段：存放version对应的状态、配置或业务数据。
    version: targetId ? joinDialogVersion.value : undefined,
  }
  await run(async () => {
    if (targetId) {
      await request(`/api/joins/${targetId}`, { method: 'PUT', body: JSON.stringify(payload) })
    } else {
      await request(`/api/controllers/${controller.id}/joins`, { method: 'POST', body: JSON.stringify(payload) })
    }
    // closeJoinDialog 方法：执行该对象的close Join Dialog操作并更新或返回所需状态。
    closeJoinDialog()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, targetId ? `控制点「${name}」已更新` : `控制点「${name}」已添加`)
}

// deleteJoin：移除相应数据或状态。
async function deleteJoin(join: JoinMapping) {
  if (!(await confirmAction(`删除控制点「${join.name}」？关联的定时任务会一并删除。`,
    { title: '删除手动任务', actionLabel: '确认删除', tone: 'danger' },
  ))) return
  await run(async () => {
    await request(`/api/joins/${join.id}?version=${join.version}`, { method: 'DELETE' })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
  }, `控制点「${join.name}」已删除`)
}


// testJoin：处理与test Join相关的输入并更新或返回调用方所需状态。
async function testJoin(join: JoinMapping) {
  if (!(await confirmAction(`测试控制点「${join.name}」？将发送一次脉冲指令。`))) return
  await run(async () => {
    await request(`/api/joins/${join.id}/pulse`, { method: 'POST' })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `已测试控制点「${join.name}」`, isError: false })
  }, `控制点「${join.name}」测试已发送`)
}

// joinContextMenuItems：处理与join Context Menu Items相关的输入并更新或返回调用方所需状态。
function joinContextMenuItems(join: JoinMapping): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: `join-copy-${join.id}`,
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制到教室',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => openCopyJoin(join),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: `join-edit-${join.id}`,
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '编辑',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'edit',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => openEditJoin(join),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: `join-test-${join.id}`,
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '测试',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'play',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !configuredRoom.value?.controller?.isOnline,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void testJoin(join),
    },
    menuSeparator('sep-delete'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: `join-delete-${join.id}`,
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '删除',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'x',
      // danger 字段：存放danger对应的状态、配置或业务数据。
      danger: true,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void deleteJoin(join),
    },
  ]
}
// startJoinDrag：处理与start Join Drag相关的输入并更新或返回调用方所需状态。
function startJoinDrag(event: DragEvent, join: JoinMapping) {
  draggingJoinId.value = join.id
  dragOverJoinId.value = ''
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('text/plain', join.id)
  }
}

// dragJoinOver：处理与drag Join Over相关的输入并更新或返回调用方所需状态。
function dragJoinOver(event: DragEvent, join: JoinMapping) {
  if (!draggingJoinId.value || draggingJoinId.value === join.id) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  dragOverJoinId.value = join.id
}

// clearJoinDragOver：清空相应状态、选择或提示。
function clearJoinDragOver(join: JoinMapping) {
  if (dragOverJoinId.value === join.id) dragOverJoinId.value = ''
}

// endJoinDrag：处理与end Join Drag相关的输入并更新或返回调用方所需状态。
function endJoinDrag() {
  draggingJoinId.value = ''
  dragOverJoinId.value = ''
}

// dropJoin：处理与drop Join相关的输入并更新或返回调用方所需状态。
function dropJoin(event: DragEvent, target: JoinMapping) {
  event.preventDefault()
  // sourceId 常量：保存关联对象的唯一标识。
  const sourceId = draggingJoinId.value
  // endJoinDrag 方法：执行该对象的end Join Drag操作并更新或返回所需状态。
  endJoinDrag()
  if (!sourceId || sourceId === target.id) return

  // previous 常量：保存previous的当前状态或计算值。
  const previous = [...joinRows.value]
  // rows 常量：保存rows的当前状态或计算值。
  const rows = [...previous]
  // from 常量：保存from的当前状态或计算值。
  const from = rows.findIndex((join) => join.id === sourceId)
  // to 常量：保存to的当前状态或计算值。
  const to = rows.findIndex((join) => join.id === target.id)
  if (from < 0 || to < 0) return

  rows.splice(to, 0, rows.splice(from, 1)[0])
  joinRows.value = rows
  void saveJoinOrder(previous)
}

// saveJoinOrder：处理与save Join Order相关的输入并更新或返回调用方所需状态。
async function saveJoinOrder(previous: JoinMapping[]) {
  // controller 常量：保存controller的当前状态或计算值。
  const controller = configuredRoom.value?.controller
  if (!controller) return
  busy.value = true
  try {
    await request(`/api/controllers/${controller.id}/joins/order`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ mappingIds: joinRows.value.map((join) => join.id) }),
    })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '控制点顺序已更新', isError: false })
  } catch (error) {
    // 保存失败时恢复拖拽前的顺序，避免界面与服务端不一致。
    joinRows.value = previous
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// openCopyJoin：处理与open Copy Join相关的输入并更新或返回调用方所需状态。
function openCopyJoin(join: JoinMapping) {
  copyingJoin.value = join
  copyingAll.value = false
  copyTargetControllerIds.value = []
}

// openCopyAll：处理与open Copy All相关的输入并更新或返回调用方所需状态。
function openCopyAll() {
  copyingJoin.value = null
  copyingAll.value = true
  copyTargetControllerIds.value = []
}

// selectAllCopyTargets：将当前可用集合全部加入选择范围。
function selectAllCopyTargets() {
  copyTargetControllerIds.value = copyTargetRooms.value
    .map((room) => room.controller?.id)
    .filter((id): id is string => Boolean(id))
}

// clearCopyTargets：清空相应状态、选择或提示。
function clearCopyTargets() {
  copyTargetControllerIds.value = []
}

// closeCopyJoin：处理与close Copy Join相关的输入并更新或返回调用方所需状态。
function closeCopyJoin() {
  copyingJoin.value = null
  copyingAll.value = false
  copyTargetControllerIds.value = []
}

// copyJoin：处理与copy Join相关的输入并更新或返回调用方所需状态。
async function copyJoin() {
  if (copyTargetControllerIds.value.length === 0) return
  if (!copyingJoin.value && !copyingAll.value) return
  // joinName 常量：保存join Name的当前状态或计算值。
  const joinName = copyingJoin.value?.name
  // controller 常量：保存controller的当前状态或计算值。
  const controller = configuredRoom.value?.controller
  if (!controller) return
  // isCopyAll 常量：表示对应条件是否成立或功能是否启用。
  const isCopyAll = copyingAll.value
  busy.value = true
  try {
    // path 常量：保存path的当前状态或计算值。
    const path = copyingJoin.value
      ? `/api/joins/${copyingJoin.value.id}/copy`
      : `/api/controllers/${controller.id}/joins/copy-all`
    // response 常量：保存response的当前状态或计算值。
    const response = await request(path, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ controllerIds: copyTargetControllerIds.value }),
    })
    // result 常量：保存result的当前状态或计算值。
    const result = (await response.json()) as { copiedCount: number; controlPointCount?: number }
    // closeCopyJoin 方法：执行该对象的close Copy Join操作并更新或返回所需状态。
    closeCopyJoin()
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('roomsChanged')
    if (isCopyAll) {
      emit('notify', {
        // message 字段：存放操作失败信息或提示文本。
        message: `已向 ${result.copiedCount} 个教室复制全部 ${result.controlPointCount ?? 0} 个控制点`,
        // isError 字段：表示对应条件是否成立或功能是否启用。
        isError: false,
      })
    } else {
      emit('notify', {
        // message 字段：存放操作失败信息或提示文本。
        message: `控制点“${joinName}”已复制到 ${result.copiedCount} 个教室`,
        // isError 字段：表示对应条件是否成立或功能是否启用。
        isError: false,
      })
    }
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    busy.value = false
  }
}

// isValidJoinNumber：判断输入是否满足相应条件并返回布尔结果。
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
                {{ configuredRoom.controller.name }} · {{ configuredRoom.controller.host }}:{{
                  configuredRoom.controller.port
                }}
                · IPID {{ configuredRoom.controller.ipid }}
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
              移除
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

        <!-- 摄像头通过 RTSP 接入 MediaMTX，并以 WebRTC 播放。 -->
        <div class="camera-config">
          <div class="join-config-heading">
            <div>
              <h3>网络摄像头<span class="optional">可选</span></h3>
              <p class="panel-sub">接入 RTSP 摄像头后，MediaMTX 会转为 WebRTC 并在「教室操作」中显示。</p>
            </div>
            <span class="text-xs muted">
              {{ configuredRoom.camera ? '已接入 RTSP 摄像头' : '未接入' }}
            </span>
          </div>

          <form class="controller-form-grid" @submit.prevent="saveCamera">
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
                摄像头地址
                <input name="cameraHost" v-model.trim="cameraForm.host" class="input" placeholder="IP 地址或主机名"
                  :maxlength="MAX_HOST_LENGTH" pattern="[A-Za-z0-9][A-Za-z0-9.-]*" required autocomplete="off" />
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
                :placeholder="configuredRoom.camera ? '留空表示不修改' : '摄像头密码'" />
            </label>
            <div class="controller-form-actions">
              <button class="btn btn-primary" :disabled="busy">保存摄像头</button>
            </div>
            <div class="controller-form-actions">
              <button v-if="configuredRoom.camera" type="button" class="btn btn-danger-quiet btn-sm" :disabled="busy"
                @click="clearCamera">
                移除摄像头
              </button>
            </div>
          </form>
          <p class="form-note">品牌预设适用于常见型号；如无法播放，请选择自定义并参考设备说明书。账号密码请单独填写，不要放进 URL。自定义地址留空表示移除摄像头。</p>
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
