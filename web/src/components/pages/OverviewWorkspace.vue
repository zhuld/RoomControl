<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { useConfirm } from '../../lib/confirm'
import { formatClock, formatRelative, isOverdue } from '../../lib/format'
import {
  buildingOf,
  countRooms,
  floorOf,
  roomStatus,
  roomStatusFilters,
  roomStatusLabel,
  roomStatusTone,
  sortRoomsByLocation,
  // StatusFilter 类型：限定Status Filter可用的数据形状或取值。
  type StatusFilter,
} from '../../lib/rooms'
import { groupSchedules, type ScheduleGroup } from '../../lib/schedules'
import { useChangeFlash, useTweenedNumber } from '../../lib/motion'
import { copyTextNotice } from '../../lib/clipboard'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import { useUiPreferences } from '../../composables/useUiPreferences'
import {
  overviewRoomViews,
  // CurrentUser 类型：限定Current User可用的数据形状或取值。
  type CurrentUser,
  // CommandReceipt 类型：限定Command Receipt可用的数据形状或取值。
  type CommandReceipt,
  // JoinMapping 类型：限定Join Mapping可用的数据形状或取值。
  type JoinMapping,
  // ManualTask 类型：限定Manual Task可用的数据形状或取值。
  type ManualTask,
  // ManualTaskRunResult 类型：限定Manual Task Run Result可用的数据形状或取值。
  type ManualTaskRunResult,
  // Room 类型：限定Room可用的数据形状或取值。
  type Room,
  // Schedule 类型：限定Schedule可用的数据形状或取值。
  type Schedule,
  // SettingsSection 类型：限定Settings Section可用的数据形状或取值。
  type SettingsSection,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import RoomCascader from '../ui/RoomCascader.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 系统总览回答四个问题：哪里异常、哪些任务将执行、手动任务怎么触发、每间教室当前是否在线。
const props = defineProps<{
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // schedules 字段：存放schedules对应的状态、配置或业务数据。
  schedules: Schedule[]
  // manualTasks 字段：存放manual Tasks对应的状态、配置或业务数据。
  manualTasks: ManualTask[]
  // receipts 字段：存放receipts对应的状态、配置或业务数据。
  receipts: CommandReceipt[]
  // currentUser 字段：存放current User对应的状态、配置或业务数据。
  currentUser: CurrentUser | null
  // now 字段：存放now对应的状态、配置或业务数据。
  now: Date
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // selectRoom 字段：存放select Room对应的状态、配置或业务数据。
  selectRoom: [roomId: string]
  // sendCommand 字段：存放send Command对应的状态、配置或业务数据。
  sendCommand: [room: Room, join: JoinMapping]
  // openAutomation 字段：表示对应条件是否成立或功能是否启用。
  openAutomation: [target?: { roomId?: string; scheduleId?: string }]
  // openSettings 字段：表示对应条件是否成立或功能是否启用。
  openSettings: [section: SettingsSection, roomId?: string]
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
  // changed 字段：存放changed对应的状态、配置或业务数据。
  changed: []
}>()

// confirmAction 常量：保存confirm Action的当前状态或计算值。
const confirmAction = useConfirm({ title: '执行手动任务', actionLabel: '确认执行' })

// stateBusyKey 常量：表示对应条件是否成立或功能是否启用。
const stateBusyKey = ref('')
// runningManualTaskId 常量：保存关联对象的唯一标识。
const runningManualTaskId = ref('')
// manualTaskResults 常量：保存待展示或处理的对象集合。
const manualTaskResults = reactive<Record<string, ManualTaskRunResult>>({})

// selectedRoomFilter 常量：保存用户输入的筛选条件。
const selectedRoomFilter = ref('')
// levelFilters 常量：保存level Filters的响应式界面状态。
const levelFilters = ref<{ building: string; floor: string }>({ building: '', floor: '' })
// statusFilter 常量：保存用户输入的筛选条件。
const statusFilter = ref<StatusFilter>('all')

// canOperate 常量：表示对应条件是否成立或功能是否启用。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')
// canManage 常量：表示对应条件是否成立或功能是否启用。
const canManage = computed(() => props.currentUser?.role === 'admin')
// latestReceipts 常量：保存待展示或处理的对象集合。
const latestReceipts = computed(() => {
  // map 常量：按对象键保存查找或聚合状态。
  const map = new Map<string, CommandReceipt>()
  for (const receipt of props.receipts) {
    if (!map.has(receipt.joinId)) map.set(receipt.joinId, receipt)
  }
  return map
})

// recordingRoomIds 常量：保存关联对象标识的集合。
const recordingRoomIds = ref(new Set<string>())
// recordingStatusError 常量：保存当前操作或请求的错误提示。
const recordingStatusError = ref('')
// recordingStatusKnown 常量：保存recording Status Known的响应式界面状态。
const recordingStatusKnown = ref(false)
// recordingRefreshTimer 变量：保存定时器句柄，用于启动或清理。
let recordingRefreshTimer: ReturnType<typeof setInterval> | undefined
// recordingRefreshInFlight 变量：保存recording Refresh In Flight的当前状态或计算值。
let recordingRefreshInFlight = false
// overviewActive 变量：保存当前选中项或应用状态。
let overviewActive = false

// refreshRecordingRooms：重新读取相关状态并刷新界面或缓存。
async function refreshRecordingRooms() {
  if (!overviewActive || document.hidden || recordingRefreshInFlight) return
  recordingRefreshInFlight = true
  try {
    // ids 常量：保存关联对象标识的集合。
    const ids = await readJson<string[]>('/api/camera/recording-rooms')
    if (!overviewActive) return
    recordingRoomIds.value = new Set(ids)
    recordingStatusError.value = ''
    recordingStatusKnown.value = true
  } catch (error) {
    if (!overviewActive) return
    recordingRoomIds.value = new Set()
    recordingStatusKnown.value = false
    recordingStatusError.value = toErrorMessage(error)
  } finally {
    recordingRefreshInFlight = false
  }
}

// refreshRecordingOnVisibility：重新读取相关状态并刷新界面或缓存。
function refreshRecordingOnVisibility() {
  if (!document.hidden) void refreshRecordingRooms()
}

onMounted(() => {
  overviewActive = true
  void refreshRecordingRooms()
  recordingRefreshTimer = setInterval(refreshRecordingRooms, 5_000)
  document.addEventListener('visibilitychange', refreshRecordingOnVisibility)
})

onBeforeUnmount(() => {
  overviewActive = false
  if (recordingRefreshTimer !== undefined) clearInterval(recordingRefreshTimer)
  document.removeEventListener('visibilitychange', refreshRecordingOnVisibility)
})

// 概览面板的折叠状态保存在当前用户的服务端偏好中。
const { preferences } = useUiPreferences()
// collapsedPanels 常量：表示对应条件是否成立或功能是否启用。
const collapsedPanels = preferences.overviewCollapsed
// visiblePanelCount 常量：保存筛选或汇总后的数量。
const visiblePanelCount = computed(
  () =>
    (collapsedPanels.attention ? 0 : 1) +
    (collapsedPanels.upcoming ? 0 : 1) +
    (collapsedPanels.manual ? 0 : 1),
)

// OverviewPanelKey 类型：限定Overview Panel Key可用的数据形状或取值。
type OverviewPanelKey = 'attention' | 'upcoming' | 'manual'

// OVERVIEW_PANEL_KEYS 常量：保存OVERVIEW PANEL KEYS的当前状态或计算值。
const OVERVIEW_PANEL_KEYS: OverviewPanelKey[] = ['attention', 'upcoming', 'manual']

// 折叠的面板在离场过渡结束后退出布局，其余面板的宽度由 CSS 补间网格轨道完成（见 pages.css 的 .overview-grid）。
const collapsedPanelKeys = computed(() =>
  OVERVIEW_PANEL_KEYS.filter((key) => collapsedPanels[key]).join(' '),
)

// toggleOverviewPanel：切换相应状态并更新派生界面。
function toggleOverviewPanel(key: OverviewPanelKey) {
  collapsedPanels[key] = !collapsedPanels[key]
}

// configuredRooms 常量：保存待展示或处理的对象集合。
const configuredRooms = computed(() => props.rooms.filter((room) => room.controller))
// onlineRooms 常量：保存待展示或处理的对象集合。
const onlineRooms = computed(() => configuredRooms.value.filter((room) => room.controller?.isOnline))
// offlineRooms 常量：保存待展示或处理的对象集合。
const offlineRooms = computed(() =>
  configuredRooms.value.filter((room) => !room.controller?.isOnline),
)
// unconfiguredRooms 常量：保存待展示或处理的对象集合。
const unconfiguredRooms = computed(() => props.rooms.filter((room) => !room.controller))

// activeSchedules 常量：保存待展示或处理的对象集合。
const activeSchedules = computed(() => props.schedules.filter((schedule) => schedule.enabled))

// activeTaskCount 常量：保存筛选或汇总后的数量。
const activeTaskCount = computed(
  () => new Set(activeSchedules.value.map((schedule) => schedule.groupId ?? schedule.id)).size,
)

// 多教室任务按 GroupId 合并；总览只展示已有下次执行时间的目标。
const scheduleGroups = computed(() =>
  groupSchedules(activeSchedules.value).filter(
    (group): group is ScheduleGroup & { nextRunAtUtc: string } => group.nextRunAtUtc !== null,
  ),
)

// overdueGroups 常量：根据依赖状态实时派生overdue Groups。
const overdueGroups = computed(() =>
  scheduleGroups.value.filter((group) => isOverdue(group.nextRunAtUtc, props.now.getTime())),
)

// upcomingGroups 常量：根据依赖状态实时派生upcoming Groups。
const upcomingGroups = computed(() =>
  [...scheduleGroups.value]
    .sort(
      (left, right) => new Date(left.nextRunAtUtc).getTime() - new Date(right.nextRunAtUtc).getTime(),
    )
)

// groupRoomsLabel：处理与group Rooms Label相关的输入并更新或返回调用方所需状态。
function groupRoomsLabel(group: ScheduleGroup) {
  return group.roomNames.length > 1
    ? `${group.roomNames[0]} 等 ${group.roomNames.length} 间教室`
    : group.roomNames[0]
}

// AttentionItem 接口：约束Attention Item所需的数据结构及字段类型。
interface AttentionItem {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // tone 字段：存放tone对应的状态、配置或业务数据。
  tone: 'danger' | 'warning'
  // icon 字段：存放icon对应的状态、配置或业务数据。
  icon: string
  // title 字段：存放title对应的状态、配置或业务数据。
  title: string
  // detail 字段：存放detail对应的状态、配置或业务数据。
  detail: string
  // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
  actionLabel: string
  // target 字段：存放target对应的状态、配置或业务数据。
  target: 'room' | 'settings' | 'automation'
  // roomId 字段：存放关联对象的唯一标识。
  roomId: string
}

// attentionItems 常量：保存待展示或处理的对象集合。
const attentionItems = computed<AttentionItem[]>(() => {
  // items 常量：保存待展示或处理的对象集合。
  const items: AttentionItem[] = []

  for (const room of offlineRooms.value) {
    // controller 常量：保存controller的当前状态或计算值。
    const controller = room.controller
    if (!controller) continue
    items.push({
      // id 字段：存放关联对象的唯一标识。
      id: `offline-${room.id}`,
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'danger',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'alert',
      // title 字段：存放title对应的状态、配置或业务数据。
      title: `${buildingOf(room)} · ${room.name} 中控离线`,
      // detail 字段：存放detail对应的状态、配置或业务数据。
      detail: controller.lastError
        ? controller.lastError
        : '连接已断开，等待自动重连。',
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '查看教室',
      // target 字段：存放target对应的状态、配置或业务数据。
      target: 'room',
      // roomId 字段：存放关联对象的唯一标识。
      roomId: room.id,
    })
  }

  for (const room of unconfiguredRooms.value) {
    items.push({
      // id 字段：存放关联对象的唯一标识。
      id: `unconfigured-${room.id}`,
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'warning',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'connection',
      // title 字段：存放title对应的状态、配置或业务数据。
      title: `${buildingOf(room)} · ${room.name} 尚未接入中控`,
      // detail 字段：存放detail对应的状态、配置或业务数据。
      detail: canManage.value ? '补齐地址、端口与 IPID 后即可开始同步状态。' : '请联系管理员完成接入。',
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: canManage.value ? '去接入中控' : '查看教室',
      // target 字段：存放target对应的状态、配置或业务数据。
      target: canManage.value ? 'settings' : 'room',
      // roomId 字段：存放关联对象的唯一标识。
      roomId: room.id,
    })
  }

  for (const group of overdueGroups.value) {
    items.push({
      // id 字段：存放关联对象的唯一标识。
      id: `overdue-${group.targets[0].id}`,
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'danger',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'clock',
      // title 字段：存放title对应的状态、配置或业务数据。
      title: `任务「${group.name}」未按计划执行`,
      // detail 字段：存放detail对应的状态、配置或业务数据。
      detail: `${groupRoomsLabel(group)} · 计划时间 ${formatRelative(group.nextRunAtUtc, props.now.getTime())}，请检查执行记录。`,
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '查看任务',
      // target 字段：存放target对应的状态、配置或业务数据。
      target: 'automation',
      // roomId 字段：存放关联对象的唯一标识。
      roomId: '',
    })
  }

  return items
})

// attentionCount 常量：保存筛选或汇总后的数量。
const attentionCount = computed(() => attentionItems.value.length)

// buildingCount 常量：保存筛选或汇总后的数量。
const buildingCount = computed(() => new Set(props.rooms.map(buildingOf)).size)
// floorCount 常量：保存筛选或汇总后的数量。
const floorCount = computed(
  () => new Set(props.rooms.map((room) => `${buildingOf(room)}/${floorOf(room)}`)).size,
)

// 首次渲染直接显示真实值，之后的变化才滚动补间；变化期间给读数加一次短暂强调。
const roomCountDisplay = useTweenedNumber(() => props.rooms.length)
// onlineCountDisplay 常量：保存online Count Display的当前状态或计算值。
const onlineCountDisplay = useTweenedNumber(() => onlineRooms.value.length)
// configuredCountDisplay 常量：保存configured Count Display的当前状态或计算值。
const configuredCountDisplay = useTweenedNumber(() => configuredRooms.value.length)
// attentionCountDisplay 常量：保存attention Count Display的当前状态或计算值。
const attentionCountDisplay = useTweenedNumber(() => attentionCount.value)
// activeTaskDisplay 常量：保存当前选中项或应用状态。
const activeTaskDisplay = useTweenedNumber(() => activeTaskCount.value)
// manualTaskDisplay 常量：保存manual Task Display的当前状态或计算值。
const manualTaskDisplay = useTweenedNumber(() => props.manualTasks.length)

// roomCountFlash 常量：保存room Count Flash的当前状态或计算值。
const roomCountFlash = useChangeFlash(() => props.rooms.length)
// onlineCountFlash 常量：保存online Count Flash的当前状态或计算值。
const onlineCountFlash = useChangeFlash(
  () => `${onlineRooms.value.length}/${configuredRooms.value.length}`,
)
// attentionFlash 常量：保存attention Flash的当前状态或计算值。
const attentionFlash = useChangeFlash(() => attentionCount.value)
// activeTaskFlash 常量：保存当前选中项或应用状态。
const activeTaskFlash = useChangeFlash(() => activeTaskCount.value)
// manualTaskFlash 常量：保存manual Task Flash的当前状态或计算值。
const manualTaskFlash = useChangeFlash(() => props.manualTasks.length)

// sortedRooms 常量：保存待展示或处理的对象集合。
const sortedRooms = computed(() => sortRoomsByLocation(props.rooms))

// 三级选择同时决定楼栋/楼层范围与单间教室范围，状态筛选只在此基础上收窄。
const locationRooms = computed(() => {
  // building、floor 常量：分别保存解构或声明所得的字段或状态。
  const { building, floor } = levelFilters.value
  return sortedRooms.value.filter((room) => {
    if (building && buildingOf(room) !== building) return false
    if (floor && floorOf(room) !== floor) return false
    if (selectedRoomFilter.value && room.id !== selectedRoomFilter.value) return false
    return true
  })
})

// filteredRooms 常量：保存待展示或处理的对象集合。
const filteredRooms = computed(() =>
  locationRooms.value.filter(
    (room) => statusFilter.value === 'all' || roomStatus(room) === statusFilter.value,
  ),
)

// filterCount：处理与filter Count相关的输入并更新或返回调用方所需状态。
function filterCount(status: StatusFilter) {
  return countRooms(locationRooms.value, status)
}

// handleLevelsChange：响应对应事件并同步应用状态。
function handleLevelsChange(levels: { building: string; floor: string }) {
  levelFilters.value = levels
}

watch(
  () => props.rooms,
  (rooms) => {
    // building、floor 常量：分别保存解构或声明所得的字段或状态。
    const { building, floor } = levelFilters.value
    if (selectedRoomFilter.value && !rooms.some((room) => room.id === selectedRoomFilter.value)) {
      selectedRoomFilter.value = ''
    }
    if (building && !rooms.some((room) => buildingOf(room) === building)) {
      levelFilters.value = { building: '', floor: '' }
    } else if (
      floor &&
      !rooms.some((room) => buildingOf(room) === building && floorOf(room) === floor)
    ) {
      levelFilters.value = { building, floor: '' }
    }
  },
)

// handleAttention：响应对应事件并同步应用状态。
function handleAttention(item: AttentionItem) {
  if (item.target === 'room') {
    if (!canOperate.value) {
      document
        .getElementById(`overview-room-${item.roomId}`)
        ?.scrollIntoView({ behavior: 'smooth', block: 'center' })
      return
    }
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('selectRoom', item.roomId)
    return
  }
  if (item.target === 'automation') {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('openAutomation', { scheduleId: item.id.replace('overdue-', '') })
    return
  }
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('openSettings', 'controllers', item.roomId)
}

// manualTaskRoomsLabel：处理与manual Task Rooms Label相关的输入并更新或返回调用方所需状态。
function manualTaskRoomsLabel(task: ManualTask) {
  // names 常量：保存待展示或处理的对象集合。
  const names = task.targets.map((target) => target.roomName)
  if (names.length <= 2) return names.join('、')
  return `${names.slice(0, 2).join('、')} 等 ${names.length} 间`
}


// manualTaskLabel：处理与manual Task Label相关的输入并更新或返回调用方所需状态。
function manualTaskLabel(task: ManualTask) {
  if (runningManualTaskId.value === task.id) return '正在下发…'
  // result 常量：保存result的当前状态或计算值。
  const result = manualTaskResults[task.id]
  if (!result) return '点击执行'
  return `成功 ${result.succeededCount} / ${result.succeededCount + result.failedCount}`
}

// 总览按钮直接下发全部目标；任务可配置是否先弹出二次确认。
async function runManualTask(task: ManualTask) {
  if (runningManualTaskId.value) return
  if (!task.targets.length) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `任务「${task.name}」还没有可执行的控制点。`, isError: true })
    return
  }

  if (task.confirmBeforeRun) {
    // confirmed 常量：保存confirmed的当前状态或计算值。
    const confirmed = await confirmAction(
      `将向 ${task.targets.length} 间教室发送「${task.joinName}」指令，确定执行「${task.name}」吗？`,
    )
    if (!confirmed) return
  }

  runningManualTaskId.value = task.id
  try {
    // response 常量：保存response的当前状态或计算值。
    const response = await request(`/api/manual-tasks/${task.id}/run`, { method: 'POST' })
    // result 常量：保存result的当前状态或计算值。
    const result = (await response.json()) as ManualTaskRunResult
    manualTaskResults[task.id] = result
    if (result.failedCount > 0) {
      // failures 常量：保存failures的当前状态或计算值。
      const failures = result.targets
        .filter((target) => target.status === 'Failed')
        .slice(0, 3)
        .map((target) => `${target.roomName}：${target.error ?? '发送失败'}`)
        .join('；')
      emit('notify', {
        // message 字段：存放操作失败信息或提示文本。
        message: `「${result.taskName}」成功 ${result.succeededCount} 间，失败 ${result.failedCount} 间。${failures}`,
        // isError 字段：表示对应条件是否成立或功能是否启用。
        isError: true,
      })
    } else {
      emit('notify', {
        // message 字段：存放操作失败信息或提示文本。
        message: `「${result.taskName}」已发送至 ${result.succeededCount} 间教室。`,
        // isError 字段：表示对应条件是否成立或功能是否启用。
        isError: false,
      })
    }
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    runningManualTaskId.value = ''
  }
}

// contextKey 常量：保存context Key的响应式界面状态。
const contextKey = ref('')

// copyValue：处理与copy Value相关的输入并更新或返回调用方所需状态。
async function copyValue(value: string, label: string) {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('notify', await copyTextNotice(value, label))
}

// roomAddress：处理与room Address相关的输入并更新或返回调用方所需状态。
function roomAddress(room: Room) {
  // controller 常量：保存controller的当前状态或计算值。
  const controller = room.controller
  return controller ? `${controller.host}:${controller.port} · IPID ${controller.ipid}` : ''
}

// joinCommandDisabled：处理与join Command Disabled相关的输入并更新或返回调用方所需状态。
function joinCommandDisabled(room: Room, join: JoinMapping) {
  // controller 常量：保存controller的当前状态或计算值。
  const controller = room.controller
  return (
    !controller ||
    !controller.enabled ||
    !controller.isOnline ||
    !canOperate.value ||
    (join.enableJoinNumber > 0 && join.enableSnapshot?.digitalValue !== true) ||
    latestReceipts.value.get(join.id)?.status === 'sending'
  )
}

// joinCommandTitle：处理与join Command Title相关的输入并更新或返回调用方所需状态。
function joinCommandTitle(room: Room, join: JoinMapping) {
  // controller 常量：保存controller的当前状态或计算值。
  const controller = room.controller
  if (!controller) return '尚未接入中控'
  if (!controller.enabled) return '中控连接已停用'
  if (!controller.isOnline) return '中控离线'
  if (!canOperate.value) return '当前账号只读'
  if (join.enableJoinNumber > 0 && join.enableSnapshot?.digitalValue !== true) return '使能信号未就绪'
  if (latestReceipts.value.get(join.id)?.status === 'sending') return '指令正在下发'
  return `向「${room.name}」发送「${join.name}」指令`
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
      label: '打开教室操作台',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'operate',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canOperate.value,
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
      onSelect: () => copyValue(`${buildingOf(room)} / ${floorOf(room)} / ${room.name}`, '教室信息'),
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
        if (controller) void copyValue(roomAddress(room), '中控地址')
      },
    },
    menuSeparator('sep-device'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'configure',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: controller ? '配置教室设备' : '接入中控',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'settings',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canManage.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => emit('openSettings', 'controllers', room.id),
    },
  ]
}

// attentionMenuItems：处理与attention Menu Items相关的输入并更新或返回调用方所需状态。
function attentionMenuItems(item: AttentionItem): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'handle',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: item.actionLabel,
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'external',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => handleAttention(item),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy-detail',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制错误信息',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(item.detail, '错误信息'),
    },
  ]
}

// scheduleMenuItems：处理与schedule Menu Items相关的输入并更新或返回调用方所需状态。
function scheduleMenuItems(group: ScheduleGroup): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'manage',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '管理该定时任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'automation',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => emit('openAutomation', { scheduleId: group.targets[0]?.id }),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'toggle',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: group.enabled ? '暂停任务' : '恢复任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: group.enabled ? 'pause' : 'play',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: stateBusyKey.value === group.key,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void toggleTaskState(group),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制任务名称',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(group.name, '任务名称'),
    },
  ]
}

// manualTaskMenuItems：处理与manual Task Menu Items相关的输入并更新或返回调用方所需状态。
function manualTaskMenuItems(task: ManualTask): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'run',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '执行该手动任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'play',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: runningManualTaskId.value !== '' || !task.targets.length,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void runManualTask(task),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制任务名称',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(task.name, '任务名称'),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy-targets',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制目标教室',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'room',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !task.targets.length,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(manualTaskRoomsLabel(task), '目标教室'),
    },
  ]
}

// 暂停与恢复共用同一组端点，恢复时由后端按当前时间重算下一次执行。
async function toggleTaskState(task: ScheduleGroup) {
  // groupId 常量：保存关联对象的唯一标识。
  const groupId = task.groupId ?? task.targets[0]?.id
  if (!groupId) return
  stateBusyKey.value = task.key
  try {
    await request(`/api/schedules/groups/${groupId}/${task.enabled ? 'pause' : 'resume'}`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
    })
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `任务「${task.name}」已${task.enabled ? '暂停' : '恢复'}`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: false,
    })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('changed')
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    stateBusyKey.value = ''
  }
}
</script>

<template>
  <div class="workspace-inner">

    <section v-if="canOperate" class="kpi-grid overview-summary" aria-label="站点概况">
      <article class="kpi is-accent">
        <span class="kpi-icon">
          <UiIcon name="room" :size="17" />
        </span>
        <div class="kpi-copy">
          <span class="kpi-label">教室</span>
          <span class="kpi-detail">{{ buildingCount }} 栋 · {{ floorCount }} 个楼层</span>
        </div>
        <strong class="kpi-value" :class="{ 'is-bumped': roomCountFlash }">{{ roomCountDisplay }}</strong>
      </article>
      <article class="kpi" :class="onlineRooms.length === configuredRooms.length ? 'is-success' : 'is-warning'">
        <span class="kpi-icon">
          <UiIcon name="connection" :size="17" />
        </span>
        <div class="kpi-copy">
          <span class="kpi-label">在线中控</span>
          <span class="kpi-detail">{{ offlineRooms.length }} 离线 · {{ unconfiguredRooms.length }} 未接入</span>
        </div>
        <strong class="kpi-value" :class="{ 'is-bumped': onlineCountFlash }">{{ onlineCountDisplay }}<span
            class="text-sm muted">/{{ configuredCountDisplay }}</span></strong>
      </article>
      <article class="kpi " :class="attentionCount ? 'is-danger' : 'is-success'" role="button" tabindex="0"
        :aria-label="collapsedPanels.attention ? '展开「需要处理」面板' : '收起「需要处理」面板'"
        :title="collapsedPanels.attention ? '展开「需要处理」' : '收起「需要处理」'">
        <span class="kpi-icon">
          <UiIcon name="alert" :size="17" />
        </span>

        <div class="kpi-copy">
          <span class="kpi-label">需要处理</span>
          <span class="kpi-detail">
            {{ !rooms.length ? '先完成教室接入' : attentionCount ? '按严重程度排序' : '当前没有待处理项' }}
          </span>
        </div>
        <strong class="kpi-value" :class="{ 'is-bumped': attentionFlash }">{{ attentionCountDisplay }}</strong>
        <UiIcon :name="'chevron-down'" class="kpi-dots" :aria-expanded="!collapsedPanels.attention"
          aria-controls="overview-attention-panel" @click="toggleOverviewPanel('attention')" :size="24" />
      </article>
      <article class="kpi is-info" role="button" tabindex="0" :aria-expanded="!collapsedPanels.upcoming"
        aria-controls="overview-upcoming-panel" :aria-label="collapsedPanels.upcoming ? '展开「定时任务」面板' : '收起「定时任务」面板'"
        :title="collapsedPanels.upcoming ? '展开「定时任务」' : '收起「定时任务」'">
        <span class="kpi-icon">
          <UiIcon name="automation" :size="17" />
        </span>
        <div class="kpi-copy">
          <span class="kpi-label">定时任务</span>
          <span class="kpi-detail">
            {{ upcomingGroups[0] ? `下次 ${formatRelative(upcomingGroups[0].nextRunAtUtc, now.getTime())}` :
              '暂无计划执行' }}
          </span>
        </div>
        <strong class="kpi-value" :class="{ 'is-bumped': activeTaskFlash }">{{ activeTaskDisplay }}</strong>
        <UiIcon :name="'chevron-down'" class="kpi-dots" :aria-expanded="!collapsedPanels.upcoming"
          aria-controls="overview-upcoming-panel" @click="toggleOverviewPanel('upcoming')" :size="24" />
      </article>
      <article class="kpi is-info kpi-toggle" role="button" tabindex="0" :aria-expanded="!collapsedPanels.manual"
        aria-controls="overview-manual-panel" :aria-label="collapsedPanels.manual ? '展开「手动任务」面板' : '收起「手动任务」面板'"
        :title="collapsedPanels.manual ? '展开「手动任务」' : '收起「手动任务」'">
        <span class="kpi-icon">
          <UiIcon name="play" :size="17" />
        </span>
        <div class="kpi-copy">
          <span class="kpi-label">手动任务</span>
          <span class="kpi-detail">
            {{ manualTasks.length ? '点击按钮批量下发' : '尚未配置手动任务' }}
          </span>
        </div>
        <strong class="kpi-value" :class="{ 'is-bumped': manualTaskFlash }">{{ manualTaskDisplay }}</strong>
        <UiIcon :name="'chevron-down'" class="kpi-dots" :aria-expanded="!collapsedPanels.manual"
          aria-controls="overview-manual-panel" @click="toggleOverviewPanel('manual')" :size="24" />
      </article>
    </section>

    <div v-if="canOperate" class="overview-grid" :data-panels="visiblePanelCount || 1"
      :data-collapsed="collapsedPanelKeys">
      <Transition name="overview-panel">
        <section v-show="!collapsedPanels.attention" id="overview-attention-panel" class="panel" aria-label="需要处理">
          <header class="panel-head">
            <div class="panel-head-copy">
              <h2>需要处理</h2>
              <p class="panel-sub">离线、未接入与逾期任务按风险排序，处理完成后自动移出。</p>
            </div>
            <div class="overview-panel-actions">
              <StatusPill :tone="attentionCount ? 'danger' : 'success'"
                :label="attentionCount ? `${attentionCount} 项` : '全部正常'" dot />
              <button type="button" class="btn btn-ghost btn-icon btn-sm" title="关闭需要处理面板" aria-label="关闭需要处理面板"
                @click="toggleOverviewPanel('attention')">
                <UiIcon name="x" :size="14" />
              </button>
            </div>
          </header>

          <EmptyState v-if="!rooms.length" icon="room" title="还没有教室" description="先完成楼栋、教室与中控接入，系统总览才会显示可信的教室状态。">
            <button v-if="canManage" type="button" class="btn btn-primary btn-sm empty-action"
              @click="emit('openSettings', 'locations')">
              开始配置
            </button>
          </EmptyState>
          <div v-else-if="attentionItems.length" class="attention-list">
            <ContextMenu v-for="item in attentionItems" :key="item.id" :items="attentionMenuItems(item)"
              :label="`${item.title} 快捷操作`">
              <article class="attention-item is-plain" :class="`is-${item.tone}`">
                <span class="attention-icon">
                  <UiIcon :name="item.icon" :size="15" />
                </span>
                <div class="attention-copy">
                  <strong>{{ item.title }}</strong>
                  <span :title="item.detail">{{ item.detail }}</span>
                </div>
                <button type="button" class="btn btn-quiet btn-sm" @click="handleAttention(item)">
                  {{ item.actionLabel }}
                </button>
              </article>
            </ContextMenu>
          </div>
          <div v-else class="panel-body">
            <div class="banner is-success">
              <UiIcon name="check" :size="16" />
              <div>
                <strong>所有已接入中控的教室均在线</strong>
                <p>实时状态同步正常，没有逾期未执行的定时任务。</p>
              </div>
            </div>
          </div>
        </section>
      </Transition>
      <Transition name="overview-panel">
        <section v-show="!collapsedPanels.upcoming" id="overview-upcoming-panel" class="panel" aria-label="即将自动执行">
          <header class="panel-head">
            <div class="panel-head-copy">
              <h2>定时任务</h2>
              <p class="panel-sub">按计划时间排序，仅显示已启用任务。</p>
            </div>
            <div class="overview-panel-actions">
              <button v-if="canOperate" type="button" class="btn btn-ghost btn-tiny" @click="emit('openAutomation')">
                管理定时任务
                <UiIcon name="chevron-right" :size="14" />
              </button>
              <button type="button" class="btn btn-ghost btn-icon btn-sm" title="关闭定时任务面板" aria-label="关闭定时任务面板"
                @click="toggleOverviewPanel('upcoming')">
                <UiIcon name="x" :size="14" />
              </button>
            </div>
          </header>

          <div v-if="upcomingGroups.length" class="attention-list">
            <ContextMenu v-for="group in upcomingGroups" :key="group.key" :items="scheduleMenuItems(group)"
              :label="`任务 ${group.name} 快捷操作`">
              <article class="attention-item">
                <span class="attention-icon">
                  <UiIcon name="clock" :size="15" />
                </span>
                <div class="attention-copy">
                  <strong>{{ group.name }}</strong>
                  <span>{{ groupRoomsLabel(group) }} · {{ group.joinName }}</span>
                </div>
                <div>
                  <StatusPill :tone="overdueGroups.some((item) => item.key === group.key) ? 'danger' : 'neutral'"
                    :label="formatRelative(group.nextRunAtUtc, now.getTime())" />
                </div>
                <button v-if="canOperate" type="button" class="btn btn-quiet btn-sm"
                  :disabled="stateBusyKey === group.key" :title="group.enabled ? '暂停后不再按计划执行，可随时恢复' : '按当前时间重新排定执行'"
                  @click="toggleTaskState(group)">
                  {{ group.enabled ? '暂停' : '恢复' }}
                </button>

              </article>
            </ContextMenu>
          </div>
          <EmptyState v-else icon="calendar" title="没有已启用的定时任务"
            :description="canOperate ? '进入配置与接入 · 定时任务，为教室控制点安排一次性或每周计划。' : '管理员尚未安排定时任务。'">
            <button v-if="canOperate" type="button" class="btn btn-primary btn-sm empty-action"
              @click="emit('openAutomation')">
              创建任务
            </button>
          </EmptyState>
        </section>
      </Transition>
      <Transition name="overview-panel">
        <section v-show="!collapsedPanels.manual" id="overview-manual-panel" class="panel" aria-label="手动任务">
          <header class="panel-head">
            <div class="panel-head-copy">
              <h2>手动任务</h2>
              <p class="panel-sub">每个按钮对应多间教室的一个控制点，点击后同时下发。</p>
            </div>
            <div class="overview-panel-actions">
              <button type="button" class="btn btn-ghost btn-tiny" @click="emit('openSettings', 'manual-tasks')">
                管理手动任务
                <UiIcon name="chevron-right" :size="14" />
              </button>
              <button type="button" class="btn btn-ghost btn-icon btn-sm" title="关闭手动任务面板" aria-label="关闭手动任务面板"
                @click="toggleOverviewPanel('manual')">
                <UiIcon name="x" :size="14" />
              </button>
            </div>
          </header>

          <div v-if="manualTasks.length" class="panel-body">
            <div class="manual-task-grid">
              <ContextMenu v-for="task in manualTasks" :key="task.id" :items="manualTaskMenuItems(task)"
                :label="`手动任务 ${task.name} 快捷操作`">
                <button type="button" class="manual-task-button"
                  :disabled="runningManualTaskId !== '' || !task.targets.length"
                  :title="task.targets.length ? `${task.joinName} · ${manualTaskRoomsLabel(task)}` : '还没有可执行的控制点'"
                  @click="runManualTask(task)">
                  <span class="manual-task-name">{{ task.name }}</span>
                  <span class="manual-task-foot">
                    <span class="text-2xs muted tabular">{{ manualTaskLabel(task) }}</span>
                    <span v-if="manualTaskResults[task.id]" class="text-2xs muted tabular">
                      {{ formatClock(manualTaskResults[task.id].completedAtUtc) }}
                    </span>
                  </span>
                </button>
              </ContextMenu>
            </div>
          </div>
          <EmptyState v-else icon="bolt" title="还没有手动任务" description="进入配置与接入 · 手动任务，把多间教室的同名控制点聚合为一个总览按钮。">
            <button type="button" class="btn btn-primary btn-sm empty-action"
              @click="emit('openSettings', 'manual-tasks')">
              创建手动任务
            </button>
          </EmptyState>
        </section>
      </Transition>
    </div>



    <section class="panel section-gap" aria-label="教室状态">
      <header class="panel-toolbar">
        <div class="room-toolbar-left">
          <RoomCascader v-model="selectedRoomFilter" :rooms="rooms" allow-all class="room-toolbar-cascader"
            @levels-change="handleLevelsChange" />
          <div class="chip-row" role="group" aria-label="按状态筛选">
            <button v-for="option in roomStatusFilters" :key="option.value" type="button" class="chip"
              :class="{ active: statusFilter === option.value }" :aria-pressed="statusFilter === option.value"
              @click="statusFilter = option.value">
              {{ option.label }}<span class="chip-count" :key="filterCount(option.value)">{{ filterCount(option.value)
              }}</span>
            </button>
          </div>
        </div>
        <div class="room-toolbar-right">
          <div class="segmented room-view-toggle" role="radiogroup" aria-label="教室显示方式">
            <button v-for="option in overviewRoomViews" :key="option.value" type="button"
              :class="{ active: preferences.overviewRoomView === option.value }" role="radio"
              :aria-checked="preferences.overviewRoomView === option.value" :aria-label="`${option.label}显示`"
              :title="`${option.label}显示`" @click="preferences.overviewRoomView = option.value">
              <UiIcon :name="option.icon" :size="14" />
            </button>
          </div>
          <span v-if="!rooms.length" class="text-xs muted">还没有教室</span>
          <span v-else-if="!filteredRooms.length" class="text-xs muted">没有符合条件的教室</span>
          <span class="text-xs muted">{{ filteredRooms.length }} / {{ rooms.length }} 间</span>
        </div>
      </header>

      <div v-if="recordingStatusError" class="recording-status-error" role="alert">
        无法获取录像状态：{{ recordingStatusError }}
        <button type="button" class="btn btn-quiet btn-sm" @click="refreshRecordingRooms">重试</button>
      </div>
      <div v-if="filteredRooms.length">
        <div class="room-grid" :data-view="preferences.overviewRoomView">
          <ContextMenu v-for="room in filteredRooms" :key="room.id" :items="roomMenuItems(room)"
            :label="`教室 ${room.name} 快捷操作`" @open-change="contextKey = $event ? `room-${room.id}` : ''">
            <article :id="`overview-room-${room.id}`" class="room-card"
              :class="[`is-${roomStatus(room)}`, { 'is-context-target': contextKey === `room-${room.id}` }, canOperate ? 'can-operate' : 'cannot-operate']"
              @click="emit('selectRoom', room.id)">
              <div class="room-card-main"
                :title="room.controller ? `${room.controller.name}\n\r${room.controller.host}:${room.controller.port} · IPID ${room.controller.ipid}\n\r${buildingOf(room)} · ${floorOf(room)} · ${room.name}` : `${buildingOf(room)} · ${floorOf(room)} · ${room.name} · 尚未接入中控`">
                <div class="room-card-head">
                  <div class="room-card-title">
                    <h3>{{ room.name }}</h3>
                    <h3>{{ room.controller?.name || '未接入' }}</h3>
                    <span v-if="preferences.overviewRoomView === 'list'" class="text-sm muted">
                      {{ room.controller ? room.controller.host + ':' + room.controller.port + ' · IPID ' +
                        room.controller.ipid : '' }}
                    </span>
                    <span v-if="preferences.overviewRoomView === 'list'" class="text-sm muted">{{ buildingOf(room) }} ·
                      {{
                        floorOf(room) }}</span>
                  </div>
                </div>
              </div>
              <div v-if="room.controller?.joins.length" class="room-join-list">
                <button v-for="join in room.controller.joins" :key="join.id" type="button" class="room-join"
                  :class="{ 'is-on': join.stateSnapshot.digitalValue, 'is-confirm-required': join.showConfirmationPopup }"
                  :disabled="joinCommandDisabled(room, join)" :aria-label="`发送「${join.name}」指令至教室「${room.name}」`"
                  :title="joinCommandTitle(room, join)" @click.stop="emit('sendCommand', room, join)">
                  {{ join.name }}
                </button>
              </div>
              <div class="room-card-tools">
                <span v-if="room.camera" class="room-camera-indicator"
                  :class="{ 'is-recording': recordingRoomIds.has(room.id) }" role="img"
                  :aria-label="`${room.name}：${recordingRoomIds.has(room.id) ? '正在录像' : recordingStatusKnown ? '摄像头已配置，未录像' : '摄像头已配置，录像状态未知'}`"
                  :title="recordingRoomIds.has(room.id) ? '正在录像' : recordingStatusKnown ? '摄像头已配置，未录像' : '摄像头已配置，录像状态未知'">
                  <UiIcon name="video" :size="17" />
                </span>
                <StatusPill :tone="roomStatusTone(room)" :label="roomStatusLabel(room)" dot />
              </div>
            </article>
          </ContextMenu>
        </div>
      </div>
      <div v-else class="panel-body">
        <EmptyState v-if="!rooms.length" icon="room" title="还没有教室" description="先配置楼栋与楼层，再创建教室并接入中控。">
          <button v-if="canManage" type="button" class="btn btn-primary btn-sm empty-action"
            @click="emit('openSettings', 'locations')">
            开始配置
          </button>
        </EmptyState>
        <EmptyState v-else icon="search" title="没有符合条件的教室" description="调整搜索词或状态筛选后再试。" />
      </div>
    </section>
  </div>
</template>
