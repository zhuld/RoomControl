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
  type StatusFilter,
} from '../../lib/rooms'
import { groupSchedules, type ScheduleGroup } from '../../lib/schedules'
import { useChangeFlash, useTweenedNumber } from '../../lib/motion'
import { copyTextNotice } from '../../lib/clipboard'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import { useUiPreferences } from '../../composables/useUiPreferences'
import {
  overviewRoomViews,
  type CurrentUser,
  type CommandReceipt,
  type JoinMapping,
  type ManualTask,
  type ManualTaskRunResult,
  type Room,
  type Schedule,
  type SettingsSection,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import RoomCascader from '../ui/RoomCascader.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 系统总览回答四个问题：哪里异常、哪些任务将执行、手动任务怎么触发、每间教室当前是否在线。
const props = defineProps<{
  rooms: Room[]
  schedules: Schedule[]
  manualTasks: ManualTask[]
  receipts: CommandReceipt[]
  currentUser: CurrentUser | null
  now: Date
}>()

const emit = defineEmits<{
  selectRoom: [roomId: string]
  sendCommand: [room: Room, join: JoinMapping]
  openAutomation: [target?: { roomId?: string; scheduleId?: string }]
  openSettings: [section: SettingsSection, roomId?: string]
  notify: [payload: { message: string; isError: boolean }]
  changed: []
}>()

// 手动任务执行前的二次确认弹层（仅任务开启 confirmBeforeRun 时使用）。
const confirmAction = useConfirm({ title: '执行手动任务', actionLabel: '确认执行' })

// 正在切换启用状态的定时任务组 key，防止重复点击。
const stateBusyKey = ref('')
// 正在执行的手动任务 ID，同一时间只允许一个任务下发。
const runningManualTaskId = ref('')
// 本页最近一次各手动任务的执行结果，用于按钮上展示成功/失败统计。
const manualTaskResults = reactive<Record<string, ManualTaskRunResult>>({})

// 教室状态筛选：楼栋/楼层/单间以及在线状态，两者叠加收窄。
const selectedRoomFilter = ref('')
const levelFilters = ref<{ building: string; floor: string }>({ building: '', floor: '' })
const statusFilter = ref<StatusFilter>('all')

// 观看员只读；操作员与管理员可操作。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')
// 仅管理员可修改配置或接入中控。
const canManage = computed(() => props.currentUser?.role === 'admin')
// 每个控制点最近一条回执，用于判断是否正在下发以及显示结果。
const latestReceipts = computed(() => {
  const map = new Map<string, CommandReceipt>()
  for (const receipt of props.receipts) {
    if (!map.has(receipt.joinId)) map.set(receipt.joinId, receipt)
  }
  return map
})

// 正在录像的教室 ID 集合，用于教室卡片上的录像指示。
const recordingRoomIds = ref(new Set<string>())
// 录像状态接口的错误信息；失败时卡片显示「状态未知」。
const recordingStatusError = ref('')
// 是否已成功取得过录像状态（区分「未录像」与「未知」）。
const recordingStatusKnown = ref(false)
// 录像状态轮询定时器。
let recordingRefreshTimer: ReturnType<typeof setInterval> | undefined
// 防止录像状态请求并发重叠。
let recordingRefreshInFlight = false
// 组件是否仍挂载，卸载后丢弃异步响应。
let overviewActive = false

// 每 5 秒刷新一次正在录像的教室集合；页面隐藏或请求进行中时跳过。
async function refreshRecordingRooms() {
  if (!overviewActive || document.hidden || recordingRefreshInFlight) return
  recordingRefreshInFlight = true
  try {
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

// 页面回到前台时立即补刷一次录像状态。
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
// 三个概览面板（需要处理/定时任务/手动任务）的折叠状态，直接绑定服务端偏好。
const collapsedPanels = preferences.overviewCollapsed
// 仍处于展开状态的面板数量，用于网格列数布局。
const visiblePanelCount = computed(
  () =>
    (collapsedPanels.attention ? 0 : 1) +
    (collapsedPanels.upcoming ? 0 : 1) +
    (collapsedPanels.manual ? 0 : 1),
)

type OverviewPanelKey = 'attention' | 'upcoming' | 'manual'

const OVERVIEW_PANEL_KEYS: OverviewPanelKey[] = ['attention', 'upcoming', 'manual']

// 折叠的面板在离场过渡结束后退出布局，其余面板的宽度由 CSS 补间网格轨道完成（见 pages.css 的 .overview-grid）。
const collapsedPanelKeys = computed(() =>
  OVERVIEW_PANEL_KEYS.filter((key) => collapsedPanels[key]).join(' '),
)

// 展开/收起指定概览面板（状态由偏好持久化）。
function toggleOverviewPanel(key: OverviewPanelKey) {
  collapsedPanels[key] = !collapsedPanels[key]
}

// 已接入中控的教室。
const configuredRooms = computed(() => props.rooms.filter((room) => room.controller))
// 中控在线的教室。
const onlineRooms = computed(() => configuredRooms.value.filter((room) => room.controller?.isOnline))
// 中控离线的教室，进入「需要处理」列表。
const offlineRooms = computed(() =>
  configuredRooms.value.filter((room) => !room.controller?.isOnline),
)
// 尚未接入中控的教室，进入「需要处理」列表。
const unconfiguredRooms = computed(() => props.rooms.filter((room) => !room.controller))

// 所有启用的定时任务目标记录。
const activeSchedules = computed(() => props.schedules.filter((schedule) => schedule.enabled))

// 启用的定时任务组数（多教室任务按 GroupId 合并）。
const activeTaskCount = computed(
  () => new Set(activeSchedules.value.map((schedule) => schedule.groupId ?? schedule.id)).size,
)

// 多教室任务按 GroupId 合并；总览只展示已有下次执行时间的目标。
const scheduleGroups = computed(() =>
  groupSchedules(activeSchedules.value).filter(
    (group): group is ScheduleGroup & { nextRunAtUtc: string } => group.nextRunAtUtc !== null,
  ),
)

// 已超过计划时间仍未执行的定时任务组。
const overdueGroups = computed(() =>
  scheduleGroups.value.filter((group) => isOverdue(group.nextRunAtUtc, props.now.getTime())),
)

// 所有有下次执行时间的启用任务组，按执行时间升序。
const upcomingGroups = computed(() =>
  [...scheduleGroups.value]
    .sort(
      (left, right) => new Date(left.nextRunAtUtc).getTime() - new Date(right.nextRunAtUtc).getTime(),
    )
)

// 多教室任务只显示首间教室加总间数，避免列表过长。
function groupRoomsLabel(group: ScheduleGroup) {
  return group.roomNames.length > 1
    ? `${group.roomNames[0]} 等 ${group.roomNames.length} 间教室`
    : group.roomNames[0]
}

// 需要处理列表项：离线中控、未接入中控与逾期任务统一成可跳转的待办。
interface AttentionItem {
  id: string
  tone: 'danger' | 'warning'
  icon: string
  title: string
  detail: string
  actionLabel: string
  target: 'room' | 'settings' | 'automation'
  roomId: string
}

// 按「离线 → 未接入 → 逾期任务」的顺序汇总待处理项，处理完成后自动消失。
const attentionItems = computed<AttentionItem[]>(() => {
  const items: AttentionItem[] = []

  for (const room of offlineRooms.value) {
    const controller = room.controller
    if (!controller) continue
    items.push({
      id: `offline-${room.id}`,
      tone: 'danger',
      icon: 'alert',
      title: `${buildingOf(room)} · ${room.name} 中控离线`,
      detail: controller.lastError
        ? controller.lastError
        : '连接已断开，等待自动重连。',
      actionLabel: '查看教室',
      target: 'room',
      roomId: room.id,
    })
  }

  for (const room of unconfiguredRooms.value) {
    items.push({
      id: `unconfigured-${room.id}`,
      tone: 'warning',
      icon: 'connection',
      title: `${buildingOf(room)} · ${room.name} 尚未接入中控`,
      detail: canManage.value ? '补齐地址、端口与 IPID 后即可开始同步状态。' : '请联系管理员完成接入。',
      actionLabel: canManage.value ? '去接入中控' : '查看教室',
      target: canManage.value ? 'settings' : 'room',
      roomId: room.id,
    })
  }

  for (const group of overdueGroups.value) {
    items.push({
      id: `overdue-${group.targets[0].id}`,
      tone: 'danger',
      icon: 'clock',
      title: `任务「${group.name}」未按计划执行`,
      detail: `${groupRoomsLabel(group)} · 计划时间 ${formatRelative(group.nextRunAtUtc, props.now.getTime())}，请检查执行记录。`,
      actionLabel: '查看任务',
      target: 'automation',
      roomId: '',
    })
  }

  return items
})

const attentionCount = computed(() => attentionItems.value.length)

const buildingCount = computed(() => new Set(props.rooms.map(buildingOf)).size)
const floorCount = computed(
  () => new Set(props.rooms.map((room) => `${buildingOf(room)}/${floorOf(room)}`)).size,
)

// 首次渲染直接显示真实值，之后的变化才滚动补间；变化期间给读数加一次短暂强调。
const roomCountDisplay = useTweenedNumber(() => props.rooms.length)
const onlineCountDisplay = useTweenedNumber(() => onlineRooms.value.length)
const configuredCountDisplay = useTweenedNumber(() => configuredRooms.value.length)
const attentionCountDisplay = useTweenedNumber(() => attentionCount.value)
const activeTaskDisplay = useTweenedNumber(() => activeTaskCount.value)
const manualTaskDisplay = useTweenedNumber(() => props.manualTasks.length)

// 数值变化时的短暂强调标记。
const roomCountFlash = useChangeFlash(() => props.rooms.length)
const onlineCountFlash = useChangeFlash(
  () => `${onlineRooms.value.length}/${configuredRooms.value.length}`,
)
const attentionFlash = useChangeFlash(() => attentionCount.value)
const activeTaskFlash = useChangeFlash(() => activeTaskCount.value)
const manualTaskFlash = useChangeFlash(() => props.manualTasks.length)

// 教室按楼栋/楼层/名称排序后的展示列表。
const sortedRooms = computed(() => sortRoomsByLocation(props.rooms))

// 三级选择同时决定楼栋/楼层范围与单间教室范围，状态筛选只在此基础上收窄。
const locationRooms = computed(() => {
  const { building, floor } = levelFilters.value
  return sortedRooms.value.filter((room) => {
    if (building && buildingOf(room) !== building) return false
    if (floor && floorOf(room) !== floor) return false
    if (selectedRoomFilter.value && room.id !== selectedRoomFilter.value) return false
    return true
  })
})

// 在位置筛选结果上再叠加在线状态筛选后的教室列表。
const filteredRooms = computed(() =>
  locationRooms.value.filter(
    (room) => statusFilter.value === 'all' || roomStatus(room) === statusFilter.value,
  ),
)

// 各状态筛选项在当前位置范围内的教室数量。
function filterCount(status: StatusFilter) {
  return countRooms(locationRooms.value, status)
}

// 级联选择器联动楼栋/楼层范围。
function handleLevelsChange(levels: { building: string; floor: string }) {
  levelFilters.value = levels
}

// 教室被删除或改名后清理失效的筛选条件，避免筛选栏停留在不存在的楼栋/教室。
watch(
  () => props.rooms,
  (rooms) => {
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

// 处理待办项的跳转：可操作时进入操作台，只读用户则滚动定位到对应教室卡片。
function handleAttention(item: AttentionItem) {
  if (item.target === 'room') {
    if (!canOperate.value) {
      document
        .getElementById(`overview-room-${item.roomId}`)
        ?.scrollIntoView({ behavior: 'smooth', block: 'center' })
      return
    }
    emit('selectRoom', item.roomId)
    return
  }
  if (item.target === 'automation') {
    emit('openAutomation', { scheduleId: item.id.replace('overdue-', '') })
    return
  }
  emit('openSettings', 'controllers', item.roomId)
}

// 手动任务目标教室摘要：最多列出两间，其余以总数概括。
function manualTaskRoomsLabel(task: ManualTask) {
  const names = task.targets.map((target) => target.roomName)
  if (names.length <= 2) return names.join('、')
  return `${names.slice(0, 2).join('、')} 等 ${names.length} 间`
}


// 手动任务按钮上的状态文案：下发中 / 最近一次成功失败统计 / 可执行。
function manualTaskLabel(task: ManualTask) {
  if (runningManualTaskId.value === task.id) return '正在下发…'
  const result = manualTaskResults[task.id]
  if (!result) return '点击执行'
  return `成功 ${result.succeededCount} / ${result.succeededCount + result.failedCount}`
}

// 总览按钮直接下发全部目标；任务可配置是否先弹出二次确认。
async function runManualTask(task: ManualTask) {
  if (runningManualTaskId.value) return
  if (!task.targets.length) {
    emit('notify', { message: `任务「${task.name}」还没有可执行的控制点。`, isError: true })
    return
  }

  if (task.confirmBeforeRun) {
    const confirmed = await confirmAction(
      `将向 ${task.targets.length} 间教室发送「${task.joinName}」指令，确定执行「${task.name}」吗？`,
    )
    if (!confirmed) return
  }

  runningManualTaskId.value = task.id
  try {
    const response = await request(`/api/manual-tasks/${task.id}/run`, { method: 'POST' })
    const result = (await response.json()) as ManualTaskRunResult
    manualTaskResults[task.id] = result
    if (result.failedCount > 0) {
      // 失败提示只列出前三个教室的具体原因，避免提示过长。
      const failures = result.targets
        .filter((target) => target.status === 'Failed')
        .slice(0, 3)
        .map((target) => `${target.roomName}：${target.error ?? '发送失败'}`)
        .join('；')
      emit('notify', {
        message: `「${result.taskName}」成功 ${result.succeededCount} 间，失败 ${result.failedCount} 间。${failures}`,
        isError: true,
      })
    } else {
      emit('notify', {
        message: `「${result.taskName}」已发送至 ${result.succeededCount} 间教室。`,
        isError: false,
      })
    }
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    runningManualTaskId.value = ''
  }
}

// 当前打开右键菜单的目标标识，用于高亮对应卡片。
const contextKey = ref('')

// 复制文本并通过全局通知反馈结果。
async function copyValue(value: string, label: string) {
  emit('notify', await copyTextNotice(value, label))
}

// 中控地址摘要：host:port 与 IPID。
function roomAddress(room: Room) {
  const controller = room.controller
  return controller ? `${controller.host}:${controller.port} · IPID ${controller.ipid}` : ''
}

// 总览快捷按钮的禁用判定：未接入/停用/离线/只读/未使能/正在下发时不可点击。
function joinCommandDisabled(room: Room, join: JoinMapping) {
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

// 快捷按钮的悬浮提示：优先说明不可用原因，可用时说明将下发的指令。
function joinCommandTitle(room: Room, join: JoinMapping) {
  const controller = room.controller
  if (!controller) return '尚未接入中控'
  if (!controller.enabled) return '中控连接已停用'
  if (!controller.isOnline) return '中控离线'
  if (!canOperate.value) return '当前账号只读'
  if (join.enableJoinNumber > 0 && join.enableSnapshot?.digitalValue !== true) return '使能信号未就绪'
  if (latestReceipts.value.get(join.id)?.status === 'sending') return '指令正在下发'
  return `向「${room.name}」发送「${join.name}」指令`
}

// 教室卡片右键菜单：进入操作台、复制信息/地址、管理员进入中控配置。
function roomMenuItems(room: Room): MenuItem[] {
  const controller = room.controller
  return [
    {
      key: 'open',
      label: '打开教室操作台',
      icon: 'operate',
      disabled: !canOperate.value,
      onSelect: () => emit('selectRoom', room.id),
    },
    {
      key: 'copy-room',
      label: '复制教室信息',
      icon: 'copy',
      onSelect: () => copyValue(`${buildingOf(room)} / ${floorOf(room)} / ${room.name}`, '教室信息'),
    },
    {
      key: 'copy-address',
      label: controller ? '复制中控地址' : '尚未接入中控',
      icon: 'connection',
      disabled: !controller,
      onSelect: () => {
        if (controller) void copyValue(roomAddress(room), '中控地址')
      },
    },
    menuSeparator('sep-device'),
    {
      key: 'configure',
      label: controller ? '配置教室设备' : '接入中控',
      icon: 'settings',
      disabled: !canManage.value,
      onSelect: () => emit('openSettings', 'controllers', room.id),
    },
  ]
}

// 待办项右键菜单：执行主要操作或复制详情。
function attentionMenuItems(item: AttentionItem): MenuItem[] {
  return [
    {
      key: 'handle',
      label: item.actionLabel,
      icon: 'external',
      onSelect: () => handleAttention(item),
    },
    {
      key: 'copy-detail',
      label: '复制错误信息',
      icon: 'copy',
      onSelect: () => copyValue(item.detail, '错误信息'),
    },
  ]
}

// 定时任务右键菜单：管理、暂停/恢复或复制任务名。
function scheduleMenuItems(group: ScheduleGroup): MenuItem[] {
  return [
    {
      key: 'manage',
      label: '管理该定时任务',
      icon: 'automation',
      onSelect: () => emit('openAutomation', { scheduleId: group.targets[0]?.id }),
    },
    {
      key: 'toggle',
      label: group.enabled ? '暂停任务' : '恢复任务',
      icon: group.enabled ? 'pause' : 'play',
      disabled: stateBusyKey.value === group.key,
      onSelect: () => void toggleTaskState(group),
    },
    {
      key: 'copy',
      label: '复制任务名称',
      icon: 'copy',
      onSelect: () => copyValue(group.name, '任务名称'),
    },
  ]
}

// 手动任务右键菜单：执行、复制任务名或复制目标教室。
function manualTaskMenuItems(task: ManualTask): MenuItem[] {
  return [
    {
      key: 'run',
      label: '执行该手动任务',
      icon: 'play',
      disabled: runningManualTaskId.value !== '' || !task.targets.length,
      onSelect: () => void runManualTask(task),
    },
    {
      key: 'copy',
      label: '复制任务名称',
      icon: 'copy',
      onSelect: () => copyValue(task.name, '任务名称'),
    },
    {
      key: 'copy-targets',
      label: '复制目标教室',
      icon: 'room',
      disabled: !task.targets.length,
      onSelect: () => copyValue(manualTaskRoomsLabel(task), '目标教室'),
    },
  ]
}

// 暂停与恢复共用同一组端点，恢复时由后端按当前时间重算下一次执行。
async function toggleTaskState(task: ScheduleGroup) {
  const groupId = task.groupId ?? task.targets[0]?.id
  if (!groupId) return
  stateBusyKey.value = task.key
  try {
    await request(`/api/schedules/groups/${groupId}/${task.enabled ? 'pause' : 'resume'}`, {
      method: 'POST',
    })
    emit('notify', {
      message: `任务「${task.name}」已${task.enabled ? '暂停' : '恢复'}`,
      isError: false,
    })
    emit('changed')
  } catch (error) {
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
