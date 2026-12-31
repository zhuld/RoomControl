<script setup lang="ts">
import { HubConnectionBuilder, type HubConnection } from '@microsoft/signalr'
import { computed, nextTick, onBeforeUnmount, onMounted, provide, ref, watch } from 'vue'
import { readCurrentUser, readJson, request, toErrorMessage } from './api'
import LoginScreen from './components/pages/LoginScreen.vue'
import CanvasNest from './components/ui/CanvasNest.vue'
import LogsPage from './components/pages/LogsPage.vue'
import OperateWorkspace from './components/pages/OperateWorkspace.vue'
import RecordingsPage from './components/pages/RecordingsPage.vue'
import OverviewWorkspace from './components/pages/OverviewWorkspace.vue'
import SettingsPage from './components/pages/SettingsPage.vue'
import TaskRail from './components/layout/TaskRail.vue'
import ConfirmDialog from './components/ui/ConfirmDialog.vue'
import ToastHost from './components/ui/ToastHost.vue'
import UiIcon from './components/ui/UiIcon.vue'
import SelectField from './components/ui/SelectField.vue'
import { useConfirm } from './lib/confirm'
import { isOverdue } from './lib/format'
import { actionSlotKey } from './lib/layout'
import { roomLocationLabel } from './lib/rooms'
import { monitorBackend, type BackendStatus } from './lib/backendConnection'
import { dismissToasts, showToast } from './lib/toast'
import {
  canAccessSettingsSection,
  canAccessWorkspace,
  defaultSettingsSection,
  formatWorkspaceHash,
  isAppRootPath,
  parseWorkspaceHash,
} from './lib/settings'
import BrandLogo from './components/ui/BrandLogo.vue'
import { useAppearance } from './composables/useAppearance'
import { useCommandReceipts } from './composables/useCommandReceipts'
import { useUiPreferences } from './composables/useUiPreferences'
import {
  defaultBranding,
  workspaceMeta,
  type AutomationTarget,
  type Branding,
  type CommandReceipt,
  type ControllerTrafficEntry,
  type CurrentUser,
  type JoinMapping,
  type ManualTask,
  type MediaMtxState,
  type Room,
  type RoomStateSnapshot,
  type Schedule,
  type SettingsSection,
  type Workspace,
} from './types'

// 根组件维护会话、连接、当前工作区与命令回执；页面只负责各自任务流。
const authenticated = ref(false)
// 启动阶段的身份校验中（含首次读取会话）。
const checkingAuth = ref(true)
// 平台 HTTP 可达性，决定显示全屏连接页还是应用内容。
const backendStatus = ref<BackendStatus>('connecting')
// 连接失败页展示的平台访问地址（当前浏览器主机）。
const platformAddress = window.location.host
// 停止后台连通性监听；组件卸载时调用。
let stopBackendMonitor: (() => void) | undefined
// 防止首次启动与后端重连同时触发重复引导。
let bootstrapStarted = false
// 平台断开计数，用于判断一次引导期间是否发生过断线并需要恢复。
let backendDisconnects = 0
// 会话恢复令牌：断线或登出后丢弃过期的异步恢复结果。
let recoveryToken = 0
// 启动读取登录状态失败（非未登录），页面展示错误与重试按钮。
const startupFailed = ref(false)
// 启动失败时的错误文案。
const startupError = ref('')
// 手动刷新快照期间的禁用状态。
const busy = ref(false)
// 全站教室快照，总览/操作/配置页共用。
const rooms = ref<Room[]>([])
// 定时任务快照，含每个目标教室的下次执行时间。
const schedules = ref<Schedule[]>([])
// 手动任务快照，含目标教室列表。
const manualTasks = ref<ManualTask[]>([])
// 当前正在操作的教室，持久化到用户偏好。
const selectedRoomId = ref('')
// 用户界面偏好（工作区、侧栏、分页等）及其服务端读取方法。
const { preferences, loadUiPreferences } = useUiPreferences()
// 最近一次快照读取失败的信息，页面顶部提示可重试。
const snapshotError = ref('')
// 已登录用户；null 表示未登录或会话失效。
const currentUser = ref<CurrentUser | null>(null)
// 当前工作区，与地址栏 hash 双向同步。
const workspace = ref<Workspace>('overview')
// 配置页当前分区步骤，同样写入地址栏。
const settingsSection = ref<SettingsSection>('branding')
// 从总览/健康检查跳转到配置页时要聚焦的教室。
const settingsFocusRoomId = ref('')
// 从操作台安排定时任务时带给自动化分区的预选目标；token 每次递增以触发重新定位。
const automationTarget = ref<AutomationTarget | null>(null)
// 站点品牌配置（名称、Logo、时区等），控制标题与登录页展示。
const branding = ref<Branding>({ ...defaultBranding })
// 窄屏下的任务导航抽屉开关。
const railOpen = ref(false)
// 桌面端任务导航是否收起，保存到用户偏好。
const railCollapsed = ref(false)
// 工作区滚动容器，用于切换页面时回到顶部。
const workspaceScroll = ref<HTMLElement | null>(null)
// 顶栏教室搜索输入关键词。
const roomJumpQuery = ref('')
// 顶栏搜索输入框引用，供 Ctrl/Cmd+K 聚焦。
const searchInput = ref<HTMLInputElement | null>(null)
// 安排定时任务跳转令牌，每次打开递增，驱动自动化分区响应新的目标。
let automationToken = 0

// 观看员只读；操作员与管理员可下发指令、管理任务。
const canOperate = computed(() => currentUser.value?.role !== 'viewer')

// 当前工作区的展示元数据（标题、图标等）。
const activeWorkspace = computed(() => workspaceMeta[workspace.value])

// 主题/密度/动效偏好及初始化、切换方法。
const { theme, density, motion, themePickerOptions, initializeAppearance, setTheme } = useAppearance()
// 各工作区的页头操作统一传送到顶部栏。
const actionSlot = ref<HTMLElement | null>(null)
provide(actionSlotKey, actionSlot)
// 每秒推进的页面时钟，驱动倒计时、相对时间与时钟显示。
const currentDateTime = ref(new Date())
// 时钟定时器句柄。
let clockInterval: ReturnType<typeof setInterval> | undefined
// 定时任务在后台执行后没有推送事件；轮询计划数据以清除过期的逾期提示。
const SCHEDULE_REFRESH_MS = 15_000
// 任务与中控快照的后台轮询定时器。
let scheduleRefreshTimer: ReturnType<typeof setInterval> | undefined
// MediaMTX 健康检查轮询定时器。
let mediaMtxRefreshTimer: ReturnType<typeof setInterval> | undefined
// MediaMTX 视频服务的可用状态（unknown 表示尚未探测或请求超时）。
const mediaMtxState = ref<MediaMtxState>('unknown')
// 防止健康检查请求并发重叠。
let mediaMtxRefreshing = false
// 登录态变化时递增，使旧会话发出的健康检查响应失效。
let mediaMtxSession = 0

// SignalR 实时通道连接状态。
const hubState = ref<'connecting' | 'connected' | 'disconnected'>('disconnected')
// 最近一次收到实时事件的服务器时间，用于提示同步新鲜度。
const lastHubEventAt = ref<string | null>(null)
// 实时事件带 epoch + version；跳号或服务端重启后按单房间快照补齐。
const stateEpoch = ref('')
// 每个房间最近处理过的状态事件版本号，用于检测推送跳号。
const roomStateVersions = new Map<string, number>()
// 正在补拉快照的房间，避免同一房间并发重复请求。
const pendingStateRefresh = new Set<string>()
// 当前 SignalR 连接实例。
let hub: HubConnection | null = null
// SignalR 自动重连放弃后由这里继续重试；令牌让旧连接的回调不再影响当前状态。
const HUB_RETRY_MS = 5_000
// 手动重试 SignalR 连接的定时器。
let hubRetryTimer: ReturnType<typeof setTimeout> | undefined
// 连接代次令牌，旧连接的回调在异步阶段完成后被忽略。
let hubConnectToken = 0

// 本会话内的指令回执及其持久化方法。
const { receipts, loadStoredReceipts, clearReceipts, addReceipt, updateReceipt, createReceiptId } =
  useCommandReceipts()

// 管理员通讯监视：只保留单个中控的最近记录，关闭面板立即退订。
const TRAFFIC_MAX_ENTRIES = 400
// 当前正在监视的中控 ID；空字符串表示面板关闭。
const trafficControllerId = ref('')
// 当前中控的通讯报文缓存（按序号排序）。
const trafficEntries = ref<ControllerTrafficEntry[]>([])
// 最近通讯快照的加载状态。
const trafficLoading = ref(false)
// 订阅或读取通讯记录失败时的错误信息。
const trafficError = ref('')
// 切换中控或重置时递增，用于丢弃过期的通讯历史响应。
let trafficRequestToken = 0

// 全局二次确认弹层方法，返回用户是否确认。
const confirmAction = useConfirm()

// 已接入中控的教室数（在线与离线）。
const configuredRoomCount = computed(() => rooms.value.filter((room) => room.controller).length)
// 当前在线中控数。
const onlineRoomCount = computed(
  () => rooms.value.filter((room) => room.controller?.isOnline).length,
)
// 已接入但离线中控数。
const offlineRoomCount = computed(
  () => rooms.value.filter((room) => room.controller && !room.controller.isOnline).length,
)
// 尚未接入中控的教室数。
const unconfiguredRoomCount = computed(() => rooms.value.filter((room) => !room.controller).length)
// 已逾期未执行的定时任务组数（同一任务多个教室目标只计一次）。
const overdueScheduleCount = computed(() => {
  // 同一任务覆盖多间教室时，接口会返回多条目标记录；按 GroupId 合并后计数。
  const groups = new Set<string>()
  for (const schedule of schedules.value) {
    if (schedule.enabled && isOverdue(schedule.nextRunAtUtc, currentDateTime.value.getTime())) {
      groups.add(schedule.groupId ?? schedule.id)
    }
  }
  return groups.size
})
// 导航栏「需要处理」角标总数。
const attentionCount = computed(
  () => offlineRoomCount.value + unconfiguredRoomCount.value + overdueScheduleCount.value,
)

// 顶栏日期文案（月日与星期，中间留空格避免“日周”粘连）。
const clockDate = computed(() => {
  const date = currentDateTime.value.toLocaleDateString('zh-CN', { month: 'long', day: 'numeric' })
  const weekday = currentDateTime.value.toLocaleDateString('zh-CN', { weekday: 'short' })
  return `${date} ${weekday}`
})
// 顶栏 24 小时制时间。
const clockTime = computed(() => currentDateTime.value.toLocaleTimeString('zh-CN', { hour12: false }))

// 底栏实时通道状态文案。
const hubStateLabel = computed(() => {
  if (hubState.value === 'connected') return '平台已连接'
  if (hubState.value === 'connecting') return '平台连接中'
  return '实时通道已断开'
})

// 底栏实时通道状态色调。
const hubStateTone = computed(() => {
  if (hubState.value === 'connected') return 'success'
  if (hubState.value === 'connecting') return 'warning'
  return 'danger'
})

// 底栏最近实时事件的本地时间；尚无事件时显示破折号。
const lastHubEventLabel = computed(() =>
  lastHubEventAt.value
    ? new Date(lastHubEventAt.value).toLocaleTimeString('zh-CN', { hour12: false })
    : '—',
)

// Ctrl/Cmd+K 聚焦全局教室搜索，符合桌面软件的习惯。
function handleGlobalKeydown(event: KeyboardEvent) {
  if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
    if (!authenticated.value || !canOperate.value || !rooms.value.length) return
    event.preventDefault()
    searchInput.value?.focus()
    searchInput.value?.select()
  }
}

watch(workspace, (value) => {
  if (authenticated.value) preferences.workspace = value
  railOpen.value = false
  // 切换到总览或配置页时立即同步一次计划，避免显示已执行任务的旧时间。
  if (value === 'overview' || value === 'settings') void refreshSchedulesInBackground()
})

// 应用入口：构建基准路径（默认站点根路径）。
const APP_ROOT = (() => {
  const path = new URL(import.meta.env.BASE_URL || '/', window.location.href).pathname
  return path.endsWith('/') ? path : `${path}/`
})()

// 拼接入口路径与 hash，生成规范地址。
function buildAddress(hash = '') {
  return `${APP_ROOT}${hash}`
}

// 地址栏只保留「入口路径 + 规范地址」；多余的路径、查询参数和非法 hash 一律重置。
function syncAddress(hash = formatWorkspaceHash(workspace.value, settingsSection.value)) {
  const target = buildAddress(hash)
  const current = `${window.location.pathname}${window.location.search}${window.location.hash}`
  if (current !== target) {
    window.history.replaceState(null, '', target)
  }
}

// 未登录时地址栏不应保留指向工作区的路径。
function clearAddress() {
  syncAddress('')
}

// 工作区与配置步骤写入 hash，刷新或分享链接后可回到同一页面。
watch([workspace, settingsSection], () => {
  if (authenticated.value) {
    preferences.settingsSection = settingsSection.value
    syncAddress()
  }
})

// 非法地址不再停留在当前页，直接跳回总览首页并重置地址。
function redirectToOverview() {
  workspace.value = 'overview'
  syncAddress()
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// 浏览器前进/后退或手动改地址栏时，按新 hash 同步界面；
// 未登录退回登录页，非法路径跳回总览首页。
function handleHashChange() {
  if (!authenticated.value) {
    clearAddress()
    return
  }
  const role = currentUser.value?.role
  const parsed = parseWorkspaceHash(window.location.hash, role)
  if (!parsed) {
    redirectToOverview()
    return
  }
  workspace.value = parsed.workspace
  if (parsed.section) settingsSection.value = parsed.section
  if (parsed.workspace === 'settings' && !canAccessSettingsSection(settingsSection.value, role)) {
    settingsSection.value = defaultSettingsSection(role)
  }
  syncAddress()
}

// 侧栏收起状态与选中教室分别同步到服务端用户偏好。
watch(railCollapsed, (collapsed) => {
  preferences.railCollapsed = collapsed
})

watch(selectedRoomId, (roomId) => {
  if (roomId) preferences.room = roomId
})

watch(currentUser, (user) => {
  if (!user) return
  // 角色变化后离开该角色无权访问的工作区（如观看员不再有配置入口）。
  if (!canAccessWorkspace(workspace.value, user.role)) {
    workspace.value = 'overview'
  }
  // 角色变化后把当前配置步骤收敛到该角色可访问的步骤。
  if (
    canAccessWorkspace('settings', user.role) &&
    !canAccessSettingsSection(settingsSection.value, user.role)
  ) {
    settingsSection.value = defaultSettingsSection(user.role)
  }
})

// 切换工作区：校验角色权限、重置跳转聚焦并把滚动位置回到顶部。
function navigate(target: Workspace) {
  if (!canAccessWorkspace(target, currentUser.value?.role)) return
  if (target === 'settings' || target === 'audit') settingsFocusRoomId.value = ''
  if (target === 'settings' && !canAccessSettingsSection(settingsSection.value, currentUser.value?.role)) {
    settingsSection.value = defaultSettingsSection(currentUser.value?.role)
  }
  workspace.value = target
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// 从总览/录像等页面打开指定教室的操作台。
function openRoom(roomId: string) {
  if (!canOperate.value) return
  selectedRoomId.value = roomId
  navigate('operate')
}

// 打开配置页的指定分区，可附带需要高亮/选中的教室。
function openSettings(section: SettingsSection, roomId = '') {
  if (!canAccessSettingsSection(section, currentUser.value?.role)) return
  settingsSection.value = section
  settingsFocusRoomId.value = roomId
  workspace.value = 'settings'
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// 打开发成配置页的自动化分区，并带上要预选/定位的任务目标与递增令牌。
function openAutomation(target?: { roomId?: string; joinId?: string; scheduleId?: string }) {
  if (!canOperate.value) return
  automationToken += 1
  automationTarget.value = { ...target, token: automationToken }
  settingsSection.value = 'automation'
  workspace.value = 'settings'
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// 从操作台为某教室的某个控制点安排定时任务。
function scheduleCommand(room: Room, join: JoinMapping) {
  openAutomation({ roomId: room.id, joinId: join.id })
}

// 定时任务增删改后重新拉取完整快照，同步总览倒计时与逾期状态。
function handleAutomationChanged() {
  void loadSnapshot()
}

// 手动任务增删改后只需刷新手动任务列表。
function handleManualTasksChanged() {
  void loadManualTasks()
}

// 配置页内部切换步骤：再次校验权限并回到内容顶部。
function handleSettingsSection(section: SettingsSection) {
  settingsSection.value = canAccessSettingsSection(section, currentUser.value?.role)
    ? section
    : defaultSettingsSection(currentUser.value?.role)
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// 顶栏搜索框不提供候选列表：按完整路径、教室名精确匹配优先，再做包含匹配。
function jumpToRoom() {
  const query = roomJumpQuery.value.trim().toLocaleLowerCase()
  if (!query) return
  const text = (room: Room) => roomLocationLabel(room, ' / ').toLocaleLowerCase()
  const room =
    rooms.value.find((item) => text(item) === query) ??
    rooms.value.find((item) => item.name.toLocaleLowerCase() === query) ??
    rooms.value.find((item) => text(item).includes(query)) ??
    rooms.value.find((item) => item.name.toLocaleLowerCase().includes(query))
  if (!room) {
    showToast(`未找到匹配「${roomJumpQuery.value.trim()}」的教室。`, true)
    return
  }
  roomJumpQuery.value = ''
  openRoom(room.id)
}

// 以错误提示形式展示异常信息。
function showError(error: unknown) {
  showToast(toErrorMessage(error), true)
}

// 以成功提示形式展示消息。
function showSuccess(message: string) {
  showToast(message, false)
}

// 读取站点品牌配置；失败时退回默认品牌，仍更新页面标题。
async function loadBranding() {
  try {
    branding.value = await readJson<Branding>('/api/branding')
  } catch {
    branding.value = { ...defaultBranding }
  }
  applyBrandingTitle()
}

// 同步浏览器标签页标题为「站点名称 · 副标题」。
function applyBrandingTitle() {
  document.title = branding.value.subtitle
    ? `${branding.value.displayName} · ${branding.value.subtitle}`
    : branding.value.displayName
}

// 读取全部教室快照，并记录状态版本、修正当前选中教室。
async function loadRooms() {
  rooms.value = await readJson<Room[]>('/api/rooms')
  rememberRoomStateVersions(rooms.value)
  ensureSelectedRoom()
}

// 服务端随 /api/rooms 返回当前 epoch 与每个房间的最新版本。
function rememberRoomStateVersions(list: Room[]) {
  const epoch = list.find((room) => room.stateEpoch)?.stateEpoch ?? ''
  if (epoch) stateEpoch.value = epoch
  for (const room of list) {
    if (typeof room.stateVersion === 'number') {
      roomStateVersions.set(room.id, room.stateVersion)
    }
  }
}

// 确保选中教室仍然存在；否则优先恢复用户上次选择，再退回第一间教室。
function ensureSelectedRoom() {
  if (rooms.value.some((room) => room.id === selectedRoomId.value)) return
  selectedRoomId.value =
    rooms.value.find((room) => room.id === preferences.room)?.id ?? rooms.value[0]?.id ?? ''
}

// 实时推送只覆盖变化：握手、重连或断流期间的推送会丢失，
// 因此按接口快照校准中控在线状态与控制点状态，保证界面最终与数据库一致。
async function reconcileRooms() {
  if (!authenticated.value) return
  let latest: Room[]
  try {
    latest = await readJson<Room[]>('/api/rooms')
  } catch {
    // 校准失败时保留现有数据，等下一次推送或校准。
    return
  }

  // 教室被增删时整体替换，让订阅的教室分组随之更新；否则只合并状态字段。
  if (
    latest.length !== rooms.value.length ||
    latest.some((room) => !rooms.value.some((item) => item.id === room.id))
  ) {
    rooms.value = latest
    rememberRoomStateVersions(latest)
    ensureSelectedRoom()
    return
  }

  rememberRoomStateVersions(latest)
  for (const room of rooms.value) {
    const controller = room.controller
    const latestRoom = latest.find((item) => item.id === room.id)
    const latestController = latestRoom?.controller
    if (latestRoom) room.stateVersion = latestRoom.stateVersion
    if (!controller || !latestController) continue
    controller.isOnline = latestController.isOnline
    controller.lastError = latestController.lastError
    const latestJoins = new Map(latestController.joins.map((join) => [join.id, join]))
    for (const join of controller.joins) {
      const latestJoin = latestJoins.get(join.id)
      if (!latestJoin) continue
      join.stateSnapshot = latestJoin.stateSnapshot
      join.enableSnapshot = latestJoin.enableSnapshot
    }
  }
}

// 记录实时事件版本；epoch 变化说明服务端重启，版本跳号说明中间事件丢失。
function trackStateEvent(room: Room, epoch: string, version: number) {
  if (!epoch || !Number.isFinite(version)) return
  if (stateEpoch.value && epoch !== stateEpoch.value) {
    stateEpoch.value = epoch
    roomStateVersions.clear()
    void reconcileRooms()
    return
  }
  stateEpoch.value = epoch
  const known = roomStateVersions.get(room.id)
  roomStateVersions.set(room.id, version)
  room.stateVersion = version
  if (known !== undefined && version > known + 1) {
    void refreshRoomState(room)
  }
}

// 按版本补齐单房间状态；同一房间的并发补拉只保留一次。
async function refreshRoomState(room: Room) {
  if (pendingStateRefresh.has(room.id)) return
  pendingStateRefresh.add(room.id)
  try {
    const snapshot = await readJson<RoomStateSnapshot>(`/api/rooms/${room.id}/state`)
    if (snapshot.epoch !== stateEpoch.value) {
      await reconcileRooms()
      return
    }
    applyRoomState(room, snapshot)
  } catch {
    // 补齐失败时保留现有数据，下一次事件或重连校准会继续尝试。
  } finally {
    pendingStateRefresh.delete(room.id)
  }
}

// 将单房间状态快照合并进当前教室对象；中控或控制点结构变化时改走全量校准。
function applyRoomState(room: Room, snapshot: RoomStateSnapshot) {
  roomStateVersions.set(room.id, snapshot.version)
  room.stateVersion = snapshot.version
  if (!snapshot.controller) {
    room.controller = null
    return
  }

  const controller = room.controller
  if (!controller || controller.id !== snapshot.controller.id) {
    // 中控被替换或新增时控制点集合也变了，整体校准更可靠。
    void reconcileRooms()
    return
  }

  controller.isOnline = snapshot.controller.isOnline
  controller.lastError = snapshot.controller.lastError
  const latestJoins = new Map(snapshot.controller.joins.map((join) => [join.id, join]))
  for (const join of controller.joins) {
    const latest = latestJoins.get(join.id)
    if (!latest) continue
    join.stateSnapshot = latest.stateSnapshot
    join.enableSnapshot = latest.enableSnapshot
  }
}

// 读取全部定时任务（含每个目标教室的下次执行时间）。
async function loadSchedules() {
  schedules.value = await readJson<Schedule[]>('/api/schedules')
}

// 读取手动任务列表。
async function loadManualTasks() {
  manualTasks.value = await readJson<ManualTask[]>('/api/manual-tasks')
}

// 计划任务与手动任务由后台或他人修改时前端没有事件；定期刷新以同步任务按钮与逾期状态。
// 空闲时额外校准中控状态：断线期间没有推送，靠快照保持界面与实际连接一致。
async function refreshSchedulesInBackground() {
  if (!authenticated.value || document.hidden) return
  const tasks: Promise<void>[] = [loadSchedules(), loadManualTasks()]
  if (hubState.value !== 'connected') tasks.push(reconcileRooms())
  try {
    await Promise.all(tasks)
  } catch {
    // 后台刷新失败时保留现有数据，下一次轮询继续重试。
  }
}

// 页面从后台回到前台时立即补刷任务、视频服务与中控状态。
function handleScheduleVisibilityChange() {
  if (document.hidden) return
  void refreshSchedulesInBackground()
  void refreshMediaMtxStatus()
  // 页面长时间隐藏时推送可能已中断，回到前台先校准一次。
  void reconcileRooms()
}

// 探测 MediaMTX 健康端点：200 为可用、503 为不可用，其余或超时记为未知。
async function refreshMediaMtxStatus() {
  if (!authenticated.value || document.hidden || mediaMtxRefreshing) return
  mediaMtxRefreshing = true
  const session = mediaMtxSession
  try {
    const response = await fetch('/health/mediamtx', { cache: 'no-store', signal: AbortSignal.timeout(5_000) })
    if (session === mediaMtxSession) {
      mediaMtxState.value = response.ok ? 'available' : response.status === 503 ? 'unavailable' : 'unknown'
    }
  } catch {
    if (session === mediaMtxSession) {
      mediaMtxState.value = 'unknown'
    }
  } finally {
    mediaMtxRefreshing = false
  }
}

watch(authenticated, (value) => {
  mediaMtxSession += 1
  if (value) void refreshMediaMtxStatus()
  else {
    mediaMtxState.value = 'unknown'
  }
})

// 从服务端 Cookie 会话读取当前登录用户（未登录返回 null）。
async function loadCurrentUser() {
  currentUser.value = await readCurrentUser()
}

// 应用引导：校验地址、加载品牌与登录态、恢复用户偏好及快照，并把界面定位到地址栏指定的工作区。
async function bootstrap() {
  if (bootstrapStarted) return
  bootstrapStarted = true
  const disconnectsAtStart = backendDisconnects
  checkingAuth.value = true
  startupFailed.value = false
  startupError.value = ''
  // 入口路径以外的地址在首屏立即重置，并按「非法地址回总览」处理。
  if (!isAppRootPath(window.location.pathname, APP_ROOT) || window.location.search) {
    window.history.replaceState(null, '', buildAddress('#overview'))
  }
  await loadBranding()
  try {
    await loadCurrentUser()
    if (currentUser.value) {
      try {
        await loadUiPreferences()
      } catch (error) {
        showError(error)
      }
      initializeAppearance(preferences)
      railCollapsed.value = preferences.railCollapsed
      selectedRoomId.value = preferences.room
      authenticated.value = true
      try {
        await loadSnapshot()
      } catch (error) {
        showError(error)
      }
      // 地址栏带路径时以它为准：合法则进入该工作区，非法则跳回总览；
      // 没有路径时恢复账号上次访问且当前角色仍可用的工作区。
      const role = currentUser.value?.role
      const parsedHash = parseWorkspaceHash(window.location.hash, role)
      const requested = window.location.hash
        ? (parsedHash?.workspace ?? 'overview')
        : canAccessWorkspace(preferences.workspace, role)
          ? preferences.workspace
          : 'overview'
      workspace.value = requested
      if (parsedHash?.section) {
        settingsSection.value = parsedHash.section
      } else if (requested === 'settings') {
        settingsSection.value = canAccessSettingsSection(preferences.settingsSection, role)
          ? preferences.settingsSection
          : defaultSettingsSection(role)
      }
      syncAddress()
    } else {
      clearAddress()
    }
  } catch (error) {
    authenticated.value = false
    startupError.value = `无法读取登录状态：${toErrorMessage(error)}`
    startupFailed.value = true
  } finally {
    checkingAuth.value = false
    bootstrapStarted = false
    if (backendStatus.value === 'connected' && backendDisconnects !== disconnectsAtStart) {
      if (startupFailed.value) void bootstrap()
      else void restoreAfterReconnect()
    }
  }
}

// 后端恢复连接后重新校验会话与用户角色，并补拉快照；期间若会话失效则退回登录页。
async function restoreAfterReconnect() {
  if (!authenticated.value) return
  const token = ++recoveryToken
  try {
    const user = await readCurrentUser()
    if (token !== recoveryToken || !authenticated.value) return
    if (!user) {
      await clearSession()
      return
    }
    currentUser.value = user
    await loadSnapshot()
    void refreshMediaMtxStatus()
  } catch (error) {
    if (token === recoveryToken) showError(error)
  }
}

// 并行读取教室、定时任务与手动任务快照；失败时记录快照错误并继续抛出。
async function loadSnapshot() {
  try {
    await Promise.all([loadRooms(), loadSchedules(), loadManualTasks()])
    snapshotError.value = ''
  } catch (error) {
    snapshotError.value = toErrorMessage(error)
    throw error
  }
}

// 登录页完成凭据校验后把身份交回根组件，由这里加载站点数据并进入主界面。
async function handleAuthenticated(user: CurrentUser) {
  currentUser.value = user
  try {
    await loadUiPreferences()
  } catch (error) {
    showError(error)
  }
  initializeAppearance(preferences)
  railCollapsed.value = preferences.railCollapsed
  selectedRoomId.value = preferences.room
  authenticated.value = true
  dismissToasts()
  try {
    await loadSnapshot()
  } catch (error) {
    showError(error)
  }
  clearReceipts()
  resetTraffic()
  workspace.value = canAccessWorkspace(preferences.workspace, user.role)
    ? preferences.workspace
    : 'overview'
  if (workspace.value === 'settings') {
    settingsSection.value = canAccessSettingsSection(preferences.settingsSection, user.role)
      ? preferences.settingsSection
      : defaultSettingsSection(user.role)
  }
  // 登录后按当前身份把地址栏收敛到合法地址，清掉登录前遗留的路径。
  syncAddress()
}

// 登出时同步停止 SignalR 并清空会话数据，避免切换账号后显示旧状态。
async function logout() {
  if (
    !(await confirmAction('退出后需要重新登录才能继续操作，确定退出登录吗？', {
      title: '退出登录',
      actionLabel: '确认退出',
      tone: 'danger',
    }))
  ) {
    return
  }

  try {
    await request('/api/auth/logout', { method: 'POST' })
  } catch (error) {
    showError(error)
  } finally {
    await clearSession()
  }
}

// 清空本地会话、断开实时连接并重置所有站点数据与地址栏。
async function clearSession() {
  recoveryToken += 1
  hubConnectToken += 1
  clearHubRetry()
  await hub?.stop()
  hub = null
  hubState.value = 'disconnected'
  lastHubEventAt.value = null
  authenticated.value = false
  currentUser.value = null
  rooms.value = []
  schedules.value = []
  manualTasks.value = []
  snapshotError.value = ''
  workspace.value = 'overview'
  clearAddress()
  clearReceipts()
  resetTraffic()
  dismissToasts()
}

// 用户手动刷新全部快照，成功/失败均给出提示。
async function refreshData() {
  busy.value = true
  try {
    await loadSnapshot()
    showSuccess('状态已刷新')
  } catch (error) {
    showError(error)
  } finally {
    busy.value = false
  }
}

// 教室配置变更后重新读取完整快照。
async function handleRoomsChanged() {
  try {
    await loadSnapshot()
  } catch (error) {
    showError(error)
  }
}

// 导入会同时替换站点品牌与全部位置、教室和任务，需要刷新整个快照。
async function handleConfigImported() {
  await loadBranding()
  await handleRoomsChanged()
}

// 品牌保存成功后更新本地品牌并同步标签页标题。
function handleBrandingSaved(saved: Branding) {
  branding.value = saved
  applyBrandingTitle()
}

// 将配置页内的通知转成全局提示。
function handleSettingsNotify(payload: { message: string; isError: boolean }) {
  showToast(payload.message, payload.isError)
}

// 向单个数字 Join 下发脉冲指令；先写一条 sending 回执，再按接口结果更新为 sent 或 failed。
async function sendDigitalPulse(room: Room, join: JoinMapping) {
  // 控制点开启确认弹窗时先征得确认；关闭则直接下发指令。
  if (join.showConfirmationPopup !== false) {
    const confirmed = await confirmAction(`确认向「${room.name}」发送「${join.name}」指令？`, {
      title: '确认发送指令',
      actionLabel: '确认发送',
    })
    if (!confirmed) return
  }

  const receipt: CommandReceipt = {
    id: createReceiptId(),
    at: new Date().toISOString(),
    roomId: room.id,
    roomName: room.name,
    joinId: join.id,
    joinName: join.name,
    status: 'sending',
    message: null,
  }
  addReceipt(receipt)

  try {
    await request(`/api/joins/${join.id}/pulse`, { method: 'POST' })
    updateReceipt(receipt.id, { status: 'sent', at: new Date().toISOString() })
    showSuccess(`已发送：${join.name}`)
  } catch (error) {
    const message = toErrorMessage(error)
    updateReceipt(receipt.id, { status: 'failed', message, at: new Date().toISOString() })
    showError(error)
  }
}

// SignalR joinStateChanged 事件：按 Join 编号把回报值写入对应控制点的状态/使能快照，并检测版本跳号补拉。
function applyJoinUpdate(event: {
  controllerId: string
  roomId?: string
  joinNumber: number
  value: boolean
  lastReportedAtUtc: string
  epoch?: string
  version?: number
}) {
  // 一个上报 Join 可能同时被映射为状态 Join 和使能 Join。
  lastHubEventAt.value = event.lastReportedAtUtc || new Date().toISOString()
  const room = rooms.value.find((item) =>
    event.roomId ? item.id === event.roomId : item.controller?.id === event.controllerId,
  )
  if (!room) return
  trackStateEvent(room, event.epoch ?? '', event.version ?? 0)
  const controller = room.controller
  if (!controller || controller.id !== event.controllerId) return
  const snapshot = {
    digitalValue: event.value,
    lastReportedAtUtc: event.lastReportedAtUtc,
  }
  for (const join of controller.joins) {
    if (join.stateJoinNumber === event.joinNumber) join.stateSnapshot = snapshot
    if (join.enableJoinNumber === event.joinNumber) join.enableSnapshot = snapshot
  }
}

// 清除待执行的 SignalR 手动重连定时器。
function clearHubRetry() {
  if (hubRetryTimer !== undefined) {
    clearTimeout(hubRetryTimer)
    hubRetryTimer = undefined
  }
}

// 快照与实时推送可能交错到达；按全局序号合并，保证顺序一致且不重复。
function mergeTraffic(entries: ControllerTrafficEntry[]) {
  if (!entries.length) return
  const map = new Map<number, ControllerTrafficEntry>()
  for (const entry of trafficEntries.value) map.set(entry.sequence, entry)
  for (const entry of entries) {
    if (entry.controllerId === trafficControllerId.value) map.set(entry.sequence, entry)
  }
  trafficEntries.value = [...map.values()]
    .sort((left, right) => left.sequence - right.sequence)
    .slice(-TRAFFIC_MAX_ENTRIES)
}

// SignalR controllerTraffic 事件：仅接收当前监视中控的报文并合并到列表。
function receiveTraffic(entry: ControllerTrafficEntry) {
  if (entry.controllerId !== trafficControllerId.value) return
  lastHubEventAt.value = entry.timestampUtc || new Date().toISOString()
  mergeTraffic([entry])
}

// 读取指定中控的服务端最近通讯缓存；令牌确保切换目标后的旧响应被丢弃。
async function loadRecentTraffic(controllerId: string) {
  const token = (trafficRequestToken += 1)
  trafficLoading.value = true
  try {
    const recent = await readJson<ControllerTrafficEntry[]>(`/api/controllers/${controllerId}/traffic`)
    if (token !== trafficRequestToken || trafficControllerId.value !== controllerId) return
    trafficError.value = ''
    mergeTraffic(recent)
  } catch (error) {
    if (token === trafficRequestToken && trafficControllerId.value === controllerId) {
      trafficError.value = toErrorMessage(error)
    }
  } finally {
    if (token === trafficRequestToken) trafficLoading.value = false
  }
}

// 在现有连接上订阅当前中控的实时报文流。
async function subscribeTraffic(connection: HubConnection) {
  const controllerId = trafficControllerId.value
  if (!controllerId) return
  try {
    await connection.invoke('SubscribeControllerTraffic', controllerId)
  } catch (error) {
    if (trafficControllerId.value === controllerId) trafficError.value = toErrorMessage(error)
  }
}

// 连接（重新）建立后必须先清空旧序号再回填缓存，服务端重启时序号会从头开始。
async function refreshTraffic(connection: HubConnection) {
  const controllerId = trafficControllerId.value
  if (!controllerId) return
  trafficEntries.value = []
  await subscribeTraffic(connection)
  await loadRecentTraffic(controllerId)
}

// 面板切换教室或关闭时调整订阅目标；关闭后不再保留任何通讯记录。
async function setTrafficTarget(controllerId: string) {
  if (controllerId === trafficControllerId.value) {
    if (controllerId) await loadRecentTraffic(controllerId)
    return
  }

  const previous = trafficControllerId.value
  trafficControllerId.value = controllerId
  trafficRequestToken += 1
  trafficEntries.value = []
  trafficError.value = ''
  trafficLoading.value = false

  const connection = hub
  const connected = connection !== null && hubState.value === 'connected'
  if (previous && connection && connected) {
    try {
      await connection.invoke('UnsubscribeControllerTraffic', previous)
    } catch {
      // 旧订阅随连接重建或面板关闭自然失效，不阻止切换目标。
    }
  }

  if (!controllerId) return
  // 先订阅再回填缓存，期间到达的推送会按序号与快照合并。
  if (connection && connected) await subscribeTraffic(connection)
  await loadRecentTraffic(controllerId)
}

// 登出或切换账号时清空通讯监视目标、缓存与请求令牌。
function resetTraffic() {
  trafficRequestToken += 1
  trafficControllerId.value = ''
  trafficEntries.value = []
  trafficLoading.value = false
  trafficError.value = ''
}

// 自动重连在若干次尝试后会放弃；这里继续按固定间隔重试，避免停机或休眠后一直收不到推送。
function scheduleHubReconnect() {
  if (hubRetryTimer !== undefined || !authenticated.value) return
  hubRetryTimer = setTimeout(() => {
    hubRetryTimer = undefined
    if (authenticated.value) void connectToRoomHub(rooms.value.map((room) => room.id))
  }, HUB_RETRY_MS)
}

// 建立（或重建）唯一的 SignalR 连接：订阅所有已加载房间，断线自动重连失败后按固定间隔重试。
async function connectToRoomHub(roomIds: string[]) {
  const token = (hubConnectToken += 1)
  clearHubRetry()
  const previous = hub
  hub = null
  await previous?.stop()
  if (!roomIds.length || !authenticated.value) {
    hubState.value = 'disconnected'
    return
  }

  hubState.value = 'connecting'
  // 单个连接订阅所有已加载房间；自动重连后必须重新加入 SignalR 分组。
  const connection = new HubConnectionBuilder().withUrl('/hubs/control').withAutomaticReconnect().build()
  connection.on('joinStateChanged', applyJoinUpdate)
  connection.on('controllerTraffic', receiveTraffic)
  connection.on(
    'controllerStatusChanged',
    (event: {
      controllerId: string
      roomId?: string
      isOnline: boolean
      lastError: string | null
      epoch?: string
      version?: number
    }) => {
      lastHubEventAt.value = new Date().toISOString()
      const room = rooms.value.find((item) =>
        event.roomId ? item.id === event.roomId : item.controller?.id === event.controllerId,
      )
      if (!room) return
      trackStateEvent(room, event.epoch ?? '', event.version ?? 0)
      const controller = room.controller
      if (controller?.id === event.controllerId) {
        // 中控从离线恢复在线时旧使能状态不可信，等后续 Join 回报刷新。
        if (event.isOnline && !controller.isOnline) {
          for (const join of controller.joins) join.enableSnapshot = null
        }
        controller.isOnline = event.isOnline
        controller.lastError = event.lastError
      }
    },
  )
  connection.onreconnecting(() => {
    if (token === hubConnectToken) hubState.value = 'connecting'
  })
  connection.onreconnected(async () => {
    if (token !== hubConnectToken) return
    hubState.value = 'connected'
    try {
      await Promise.all(roomIds.map((roomId) => connection.invoke('JoinRoom', roomId)))
    } catch {
      // 重新加入分组失败时按快照兜底，状态仍可校准。
    }
    // 断线期间的变化不会补发，重连并重新加入分组后按快照校准。
    await reconcileRooms()
    await refreshTraffic(connection)
  })
  connection.onclose(() => {
    if (token !== hubConnectToken) return
    hubState.value = 'disconnected'
    scheduleHubReconnect()
  })

  try {
    await connection.start()
    if (token !== hubConnectToken) {
      await connection.stop()
      return
    }
    await Promise.all(roomIds.map((roomId) => connection.invoke('JoinRoom', roomId)))
    if (token !== hubConnectToken) {
      await connection.stop()
      return
    }
    hub = connection
    hubState.value = 'connected'
    // 从读取快照到加入分组之间的推送已经错过，先用最新快照补齐。
    await reconcileRooms()
    if (token !== hubConnectToken) {
      await connection.stop()
      return
    }
    await refreshTraffic(connection)
  } catch {
    if (token === hubConnectToken) hubState.value = 'disconnected'
    await connection.stop().catch(() => undefined)
    scheduleHubReconnect()
  }
}

watch(
  () => `${authenticated.value}:${rooms.value.map((room) => room.id).join(',')}`,
  () => void connectToRoomHub(rooms.value.map((room) => room.id)),
)

onMounted(() => {
  initializeAppearance()
  loadStoredReceipts()
  stopBackendMonitor = monitorBackend((status) => {
    const previous = backendStatus.value
    backendStatus.value = status
    if (status === 'disconnected') {
      backendDisconnects += 1
      recoveryToken += 1
    }
    if (status !== 'connected') return
    if (checkingAuth.value || startupFailed.value) void bootstrap()
    else if (previous === 'disconnected') void restoreAfterReconnect()
  })
  clockInterval = setInterval(() => {
    currentDateTime.value = new Date()
  }, 1000)
  scheduleRefreshTimer = setInterval(refreshSchedulesInBackground, SCHEDULE_REFRESH_MS)
  mediaMtxRefreshTimer = setInterval(refreshMediaMtxStatus, 5_000)
  document.addEventListener('visibilitychange', handleScheduleVisibilityChange)
  window.addEventListener('keydown', handleGlobalKeydown)
  window.addEventListener('hashchange', handleHashChange)
})

onBeforeUnmount(() => {
  stopBackendMonitor?.()
  if (clockInterval !== undefined) clearInterval(clockInterval)
  if (scheduleRefreshTimer !== undefined) clearInterval(scheduleRefreshTimer)
  if (mediaMtxRefreshTimer !== undefined) clearInterval(mediaMtxRefreshTimer)
  clearHubRetry()
  document.removeEventListener('visibilitychange', handleScheduleVisibilityChange)
  window.removeEventListener('keydown', handleGlobalKeydown)
  window.removeEventListener('hashchange', handleHashChange)
  void hub?.stop()
})
</script>

<template>
  <div @contextmenu.prevent>
    <main v-if="backendStatus !== 'connected'" class="loading-screen connection-screen" role="status" aria-live="polite">
      <CanvasNest />
      <section class="connection-card">
        <div class="connection-mark"><span class="spinner"></span></div>
        <span class="connection-eyebrow">ROOM CONTROL · CONNECTION</span>
        <h1>正在连接平台</h1>
        <span>{{ backendStatus === 'disconnected' ? '暂时无法连接平台，正在自动重试。' : '正在检查平台服务，请稍候。' }}</span>
        <div class="connection-address">
          <span>平台访问地址</span>
          <strong>{{ platformAddress }}</strong>
        </div>
        <span class="connection-hint">连接成功后将自动返回，请保持此页面打开。</span>
      </section>
    </main>
    <div v-show="backendStatus === 'connected'">
    <!-- 启动状态、登录页和已登录主界面互斥显示。 -->
    <main v-if="checkingAuth || startupFailed" class="loading-screen">
      <div v-if="startupFailed" class="loading-failure" role="alert">
        <span class="empty-icon">
          <UiIcon name="alert" :size="22" />
        </span>
        <h2>无法恢复登录状态</h2>
        <span>{{ startupError }}</span>
        <button type="button" class="btn btn-primary" @click="bootstrap">重试连接</button>
      </div>
      <template v-else>
        <CanvasNest />
        <span class="spinner"></span>
        <span>正在连接控制平台…</span>
      </template>
    </main>

    <LoginScreen v-else-if="!authenticated" :branding="branding" @authenticated="handleAuthenticated" />

    <div v-else class="app-shell" :class="{ 'is-rail-open': railOpen, 'is-rail-collapsed': railCollapsed }">
      <header class="topbar">
        <div class="topbar-brand">
          <button type="button" class="btn btn-ghost btn-icon topbar-menu" :aria-label="railOpen ? '关闭任务导航' : '打开任务导航'"
            :aria-expanded="railOpen" @click="railOpen = !railOpen">
            <UiIcon name="menu" :size="18" />
          </button>
          <BrandLogo :logo-data-url="branding.logoDataUrl" :label="branding.displayName"
            :title="branding.displayName" />
          <span class="brand-copy">
            <strong>{{ branding.displayName }}</strong>
          </span>
        </div>
        <div class="topbar-context">
          <strong>{{ activeWorkspace.label }}</strong>
        </div>

        <div class="topbar-actions">

          <div class="topbar-theme">
            <SelectField v-model="theme" :options="themePickerOptions" label="主题" placeholder="选择主题" />
          </div>
          <div v-if="canOperate && rooms.length" class="topbar-search">
            <UiIcon class="search-icon" name="search" :size="14" />
            <input ref="searchInput" name="room-jump" v-model="roomJumpQuery" class="input" autocomplete="off"
              placeholder="教室名称，回车跳转" aria-label="跳转教室" @keydown.enter.prevent="jumpToRoom" />
            <kbd>Ctrl K</kbd>
          </div>

          <div class="topbar-clock">
            <strong>{{ clockTime }}</strong>
            <span>{{ clockDate }}</span>
          </div>
        </div>
      </header>

      <TaskRail :current-user="currentUser" :workspace="workspace" :room-count="rooms.length"
        :online-count="onlineRoomCount" :attention-count="attentionCount" :rail-collapsed="railCollapsed"
        @navigate="navigate" @logout="logout" @toggle-collapse="railCollapsed = !railCollapsed" />

      <button v-if="railOpen" type="button" class="rail-scrim" aria-label="关闭任务导航" @click="railOpen = false"></button>

      <section class="workspace">
        <div ref="workspaceScroll" class="workspace-scroll" :class="{ 'is-fill': workspace === 'audit' || workspace === 'recordings' }">
          <div v-if="snapshotError" class="banner is-danger workspace-alert" role="alert">
            <UiIcon name="alert" :size="16" />
            <div>
              <strong>无法读取最新站点数据</strong>
              <p>{{ snapshotError }}。当前显示的数据可能不是最新状态。</p>
            </div>
            <button type="button" class="btn btn-quiet btn-sm" :disabled="busy" @click="refreshData">重试</button>
          </div>

          <Transition name="swap" mode="out-in">
            <OverviewWorkspace v-if="workspace === 'overview'" :rooms="rooms" :schedules="schedules"
              :manual-tasks="manualTasks" :receipts="receipts" :current-user="currentUser" :now="currentDateTime"
              @select-room="openRoom" @send-command="sendDigitalPulse" @open-automation="openAutomation"
              @open-settings="openSettings" @notify="handleSettingsNotify" />

            <OperateWorkspace v-else-if="workspace === 'operate'" :rooms="rooms" :selected-room-id="selectedRoomId"
              :current-user="currentUser" :hub-state="hubState" :media-mtx-state="mediaMtxState"
              :last-hub-event-at="lastHubEventAt" :receipts="receipts"
              :schedules="schedules" :now="currentDateTime" :traffic-entries="trafficEntries"
              :traffic-loading="trafficLoading" :traffic-error="trafficError" @select-room="selectedRoomId = $event"
              @send-command="sendDigitalPulse" @schedule-command="scheduleCommand" @open-settings="openSettings"
              @clear-receipts="clearReceipts" @watch-traffic="setTrafficTarget" />

            <RecordingsPage v-else-if="workspace === 'recordings' && canAccessWorkspace('recordings', currentUser?.role)"
              :rooms="rooms" :current-user="currentUser"
              @select-room="selectedRoomId = $event" @open-room="openRoom" />

            <SettingsPage v-else-if="workspace === 'settings'" :rooms="rooms" :branding="branding" :theme="theme"
              :density="density" :motion="motion" :section="settingsSection" :current-user="currentUser"
              :focus-room-id="settingsFocusRoomId" :schedules="schedules" :manual-tasks="manualTasks"
              :selected-room-id="selectedRoomId" :automation-target="automationTarget" :now="currentDateTime"
              @rooms-changed="handleRoomsChanged" @branding-saved="handleBrandingSaved" @theme-changed="setTheme"
              @density-changed="density = $event" @motion-changed="motion = $event" @notify="handleSettingsNotify"
              @automation-changed="handleAutomationChanged" @manual-tasks-changed="handleManualTasksChanged"
              @section-changed="handleSettingsSection" @config-imported="handleConfigImported"
              @select-room="openRoom" />

            <LogsPage v-else-if="workspace === 'audit'" />
          </Transition>
        </div>
      </section>

      <footer class="statusbar" aria-label="系统状态">
        <span class="statusbar-item" :class="`is-${hubStateTone}`">
          <UiIcon name="connection" :size="11" />
          {{ hubStateLabel }}
        </span>
        <span class="statusbar-item" :class="mediaMtxState === 'available' ? 'is-success' : mediaMtxState === 'unavailable' ? 'is-danger' : 'is-warning'">
          MediaMTX：{{ mediaMtxState === 'available' ? '运行中' : mediaMtxState === 'unavailable' ? '不可用' : '状态未知' }}
        </span>
        <span class="statusbar-item">在线中控</span>
        <span class="mono">{{ onlineRoomCount }}/{{ configuredRoomCount }}</span>
        <span class="statusbar-item statusbar-optional">最近实时事件</span>
        <span class="mono">{{ lastHubEventLabel }}</span>
        <span class="statusbar-spacer"></span>
        <span class="statusbar-item">{{ currentUser?.username ?? '未登录' }}</span>
        <span class="statusbar-item">{{ branding.displayName }}</span>
      </footer>
    </div>

    <ToastHost />

    <ConfirmDialog />
    </div>
  </div>
</template>
