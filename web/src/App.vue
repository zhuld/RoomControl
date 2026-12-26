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
  // AutomationTarget 类型：限定Automation Target可用的数据形状或取值。
  type AutomationTarget,
  // Branding 类型：限定Branding可用的数据形状或取值。
  type Branding,
  // CommandReceipt 类型：限定Command Receipt可用的数据形状或取值。
  type CommandReceipt,
  // ControllerTrafficEntry 类型：限定Controller Traffic Entry可用的数据形状或取值。
  type ControllerTrafficEntry,
  // CurrentUser 类型：限定Current User可用的数据形状或取值。
  type CurrentUser,
  // JoinMapping 类型：限定Join Mapping可用的数据形状或取值。
  type JoinMapping,
  // ManualTask 类型：限定Manual Task可用的数据形状或取值。
  type ManualTask,
  // MediaMtxState 类型：限定Media Mtx State可用的数据形状或取值。
  type MediaMtxState,
  // Room 类型：限定Room可用的数据形状或取值。
  type Room,
  // RoomStateSnapshot 类型：限定Room State Snapshot可用的数据形状或取值。
  type RoomStateSnapshot,
  // Schedule 类型：限定Schedule可用的数据形状或取值。
  type Schedule,
  // SettingsSection 类型：限定Settings Section可用的数据形状或取值。
  type SettingsSection,
  // Workspace 类型：限定Workspace可用的数据形状或取值。
  type Workspace,
} from './types'

// 根组件维护会话、连接、当前工作区与命令回执；页面只负责各自任务流。
const authenticated = ref(false)
// checkingAuth 常量：记录身份验证状态，登录流程据此决定页面与权限。
const checkingAuth = ref(true)
// backendStatus 常量：保存平台或实时连接的当前状态。
const backendStatus = ref<BackendStatus>('connecting')
// platformAddress 常量：保存浏览器主机地址，供界面展示或请求拼接。
const platformAddress = window.location.host
// stopBackendMonitor 变量：保存stop Backend Monitor的当前状态或计算值。
let stopBackendMonitor: (() => void) | undefined
// bootstrapStarted 变量：防止应用启动流程被重复执行。
let bootstrapStarted = false
// backendDisconnects 变量：保存backend Disconnects的当前状态或计算值。
let backendDisconnects = 0
// recoveryToken 变量：标识异步批次，忽略过期回调或响应。
let recoveryToken = 0
// startupFailed 常量：表示对应条件是否成立或功能是否启用。
const startupFailed = ref(false)
// startupError 常量：保存当前操作或请求的错误提示。
const startupError = ref('')
// busy 常量：表示对应条件是否成立或功能是否启用。
const busy = ref(false)
// rooms 常量：保存待展示或处理的对象集合。
const rooms = ref<Room[]>([])
// schedules 常量：保存待展示或处理的对象集合。
const schedules = ref<Schedule[]>([])
// manualTasks 常量：保存待展示或处理的对象集合。
const manualTasks = ref<ManualTask[]>([])
// selectedRoomId 常量：保存关联对象的唯一标识。
const selectedRoomId = ref('')
// preferences、loadUiPreferences 常量：分别保存解构或声明所得的字段或状态。
const { preferences, loadUiPreferences } = useUiPreferences()
// snapshotError 常量：保存当前操作或请求的错误提示。
const snapshotError = ref('')
// currentUser 常量：保存当前选中项或应用状态。
const currentUser = ref<CurrentUser | null>(null)
// workspace 常量：保存当前选中项或应用状态。
const workspace = ref<Workspace>('overview')
// settingsSection 常量：保存当前选中项或应用状态。
const settingsSection = ref<SettingsSection>('branding')
// settingsFocusRoomId 常量：保存关联对象的唯一标识。
const settingsFocusRoomId = ref('')
// automationTarget 常量：保存automation Target的响应式界面状态。
const automationTarget = ref<AutomationTarget | null>(null)
// branding 常量：保存branding的响应式界面状态。
const branding = ref<Branding>({ ...defaultBranding })
// webVersion 常量：保存web Version的当前状态或计算值。
const webVersion = __APP_VERSION__
// apiVersion 常量：保存api Version的响应式界面状态。
const apiVersion = ref('…')
// railOpen 常量：表示对应条件是否成立或功能是否启用。
const railOpen = ref(false)
// railCollapsed 常量：表示对应条件是否成立或功能是否启用。
const railCollapsed = ref(false)
// workspaceScroll 常量：保存当前选中项或应用状态。
const workspaceScroll = ref<HTMLElement | null>(null)
// roomJumpQuery 常量：保存用户输入的筛选条件。
const roomJumpQuery = ref('')
// searchInput 常量：保存search Input的响应式界面状态。
const searchInput = ref<HTMLInputElement | null>(null)
// automationToken 变量：标识异步批次，忽略过期回调或响应。
let automationToken = 0

// canOperate 常量：表示对应条件是否成立或功能是否启用。
const canOperate = computed(() => currentUser.value?.role !== 'viewer')

// activeWorkspace 常量：保存当前选中项或应用状态。
const activeWorkspace = computed(() => workspaceMeta[workspace.value])

// theme、density、motion、themePickerOptions、initializeAppearance、setTheme 常量：分别保存解构或声明所得的字段或状态。
const { theme, density, motion, themePickerOptions, initializeAppearance, setTheme } = useAppearance()
// 各工作区的页头操作统一传送到顶部栏。
const actionSlot = ref<HTMLElement | null>(null)
// provide 方法：执行该对象的provide操作并更新或返回所需状态。
provide(actionSlotKey, actionSlot)
// currentDateTime 常量：保存相关事件或状态的时间值。
const currentDateTime = ref(new Date())
// clockInterval 变量：保存定时器句柄，用于启动或清理。
let clockInterval: ReturnType<typeof setInterval> | undefined
// 定时任务在后台执行后没有推送事件；轮询计划数据以清除过期的逾期提示。
const SCHEDULE_REFRESH_MS = 15_000
// scheduleRefreshTimer 变量：保存定时器句柄，用于启动或清理。
let scheduleRefreshTimer: ReturnType<typeof setInterval> | undefined
// mediaMtxRefreshTimer 变量：保存定时器句柄，用于启动或清理。
let mediaMtxRefreshTimer: ReturnType<typeof setInterval> | undefined
// mediaMtxState 常量：保存media Mtx State的响应式界面状态。
const mediaMtxState = ref<MediaMtxState>('unknown')
// mediaMtxVersion 常量：保存media Mtx Version的响应式界面状态。
const mediaMtxVersion = ref('未知')
// mediaMtxRefreshing 变量：指示相应异步操作是否正在进行。
let mediaMtxRefreshing = false
// mediaMtxSession 变量：保存media Mtx Session的当前状态或计算值。
let mediaMtxSession = 0

// hubState 常量：保存平台或实时连接的当前状态。
const hubState = ref<'connecting' | 'connected' | 'disconnected'>('disconnected')
// lastHubEventAt 常量：保存相关事件或状态的时间值。
const lastHubEventAt = ref<string | null>(null)
// 实时事件带 epoch + version；跳号或服务端重启后按单房间快照补齐。
const stateEpoch = ref('')
// roomStateVersions 常量：保存room State Versions的当前状态或计算值。
const roomStateVersions = new Map<string, number>()
// pendingStateRefresh 常量：保存pending State Refresh的当前状态或计算值。
const pendingStateRefresh = new Set<string>()
// hub 变量：保存hub的当前状态或计算值。
let hub: HubConnection | null = null
// SignalR 自动重连放弃后由这里继续重试；令牌让旧连接的回调不再影响当前状态。
const HUB_RETRY_MS = 5_000
// hubRetryTimer 变量：保存定时器句柄，用于启动或清理。
let hubRetryTimer: ReturnType<typeof setTimeout> | undefined
// hubConnectToken 变量：标识异步批次，忽略过期回调或响应。
let hubConnectToken = 0

// receipts、loadStoredReceipts、clearReceipts、addReceipt、updateReceipt、createReceiptId 常量：分别保存解构或声明所得的字段或状态。
const { receipts, loadStoredReceipts, clearReceipts, addReceipt, updateReceipt, createReceiptId } =
  // useCommandReceipts 方法：执行该对象的use Command Receipts操作并更新或返回所需状态。
  useCommandReceipts()

// 管理员通讯监视：只保留单个中控的最近记录，关闭面板立即退订。
const TRAFFIC_MAX_ENTRIES = 400
// trafficControllerId 常量：保存关联对象的唯一标识。
const trafficControllerId = ref('')
// trafficEntries 常量：保存待展示或处理的对象集合。
const trafficEntries = ref<ControllerTrafficEntry[]>([])
// trafficLoading 常量：指示相应异步操作是否正在进行。
const trafficLoading = ref(false)
// trafficError 常量：保存当前操作或请求的错误提示。
const trafficError = ref('')
// trafficRequestToken 变量：标识异步批次，忽略过期回调或响应。
let trafficRequestToken = 0

// confirmAction 常量：保存confirm Action的当前状态或计算值。
const confirmAction = useConfirm()

// configuredRoomCount 常量：保存筛选或汇总后的数量。
const configuredRoomCount = computed(() => rooms.value.filter((room) => room.controller).length)
// onlineRoomCount 常量：保存筛选或汇总后的数量。
const onlineRoomCount = computed(
  () => rooms.value.filter((room) => room.controller?.isOnline).length,
)
// offlineRoomCount 常量：保存筛选或汇总后的数量。
const offlineRoomCount = computed(
  () => rooms.value.filter((room) => room.controller && !room.controller.isOnline).length,
)
// unconfiguredRoomCount 常量：保存筛选或汇总后的数量。
const unconfiguredRoomCount = computed(() => rooms.value.filter((room) => !room.controller).length)
// overdueScheduleCount 常量：保存筛选或汇总后的数量。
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
// attentionCount 常量：保存筛选或汇总后的数量。
const attentionCount = computed(
  () => offlineRoomCount.value + unconfiguredRoomCount.value + overdueScheduleCount.value,
)

// clockDate 常量：保存相关事件或状态的时间值。
const clockDate = computed(() =>
  currentDateTime.value.toLocaleDateString('zh-CN', { month: 'long', day: 'numeric', weekday: 'short' }),
)
// clockTime 常量：保存相关事件或状态的时间值。
const clockTime = computed(() => currentDateTime.value.toLocaleTimeString('zh-CN', { hour12: false }))

// hubStateLabel 常量：保存平台或实时连接的当前状态。
const hubStateLabel = computed(() => {
  if (hubState.value === 'connected') return '平台已连接'
  if (hubState.value === 'connecting') return '平台连接中'
  return '实时通道已断开'
})

// hubStateTone 常量：保存平台或实时连接的当前状态。
const hubStateTone = computed(() => {
  if (hubState.value === 'connected') return 'success'
  if (hubState.value === 'connecting') return 'warning'
  return 'danger'
})

// lastHubEventLabel 常量：根据依赖状态实时派生last Hub Event Label。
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
  // path 常量：保存path的当前状态或计算值。
  const path = new URL(import.meta.env.BASE_URL || '/', window.location.href).pathname
  return path.endsWith('/') ? path : `${path}/`
})()

// buildAddress：根据输入参数构造供后续流程使用的数据。
function buildAddress(hash = '') {
  return `${APP_ROOT}${hash}`
}

// 地址栏只保留「入口路径 + 规范地址」；多余的路径、查询参数和非法 hash 一律重置。
function syncAddress(hash = formatWorkspaceHash(workspace.value, settingsSection.value)) {
  // target 常量：保存target的当前状态或计算值。
  const target = buildAddress(hash)
  // current 常量：保存当前选中项或应用状态。
  const current = `${window.location.pathname}${window.location.search}${window.location.hash}`
  if (current !== target) {
    window.history.replaceState(null, '', target)
  }
}

// 未登录时地址栏不应保留指向工作区的路径。
function clearAddress() {
  // syncAddress 方法：执行该对象的sync Address操作并更新或返回所需状态。
  syncAddress('')
}

// 工作区与配置步骤写入 hash，刷新或分享链接后可回到同一页面。
watch([workspace, settingsSection], () => {
  if (authenticated.value) {
    preferences.settingsSection = settingsSection.value
    // syncAddress 方法：执行该对象的sync Address操作并更新或返回所需状态。
    syncAddress()
  }
})

// 非法地址不再停留在当前页，直接跳回总览首页并重置地址。
function redirectToOverview() {
  workspace.value = 'overview'
  // syncAddress 方法：执行该对象的sync Address操作并更新或返回所需状态。
  syncAddress()
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// 浏览器前进/后退或手动改地址栏时，按新 hash 同步界面；
// 未登录退回登录页，非法路径跳回总览首页。
function handleHashChange() {
  if (!authenticated.value) {
    // clearAddress 方法：执行该对象的clear Address操作并更新或返回所需状态。
    clearAddress()
    return
  }
  // role 常量：保存role的当前状态或计算值。
  const role = currentUser.value?.role
  // parsed 常量：保存parsed的当前状态或计算值。
  const parsed = parseWorkspaceHash(window.location.hash, role)
  if (!parsed) {
    // redirectToOverview 方法：执行该对象的redirect To Overview操作并更新或返回所需状态。
    redirectToOverview()
    return
  }
  workspace.value = parsed.workspace
  if (parsed.section) settingsSection.value = parsed.section
  if (parsed.workspace === 'settings' && !canAccessSettingsSection(settingsSection.value, role)) {
    settingsSection.value = defaultSettingsSection(role)
  }
  // syncAddress 方法：执行该对象的sync Address操作并更新或返回所需状态。
  syncAddress()
}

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

// navigate：处理与navigate相关的输入并更新或返回调用方所需状态。
function navigate(target: Workspace) {
  if (!canAccessWorkspace(target, currentUser.value?.role)) return
  if (target === 'settings' || target === 'audit') settingsFocusRoomId.value = ''
  if (target === 'settings' && !canAccessSettingsSection(settingsSection.value, currentUser.value?.role)) {
    settingsSection.value = defaultSettingsSection(currentUser.value?.role)
  }
  workspace.value = target
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// openRoom：处理与open Room相关的输入并更新或返回调用方所需状态。
function openRoom(roomId: string) {
  if (!canOperate.value) return
  selectedRoomId.value = roomId
  // navigate 方法：执行该对象的navigate操作并更新或返回所需状态。
  navigate('operate')
}

// openSettings：处理与open Settings相关的输入并更新或返回调用方所需状态。
function openSettings(section: SettingsSection, roomId = '') {
  if (!canAccessSettingsSection(section, currentUser.value?.role)) return
  settingsSection.value = section
  settingsFocusRoomId.value = roomId
  workspace.value = 'settings'
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// openAutomation：处理与open Automation相关的输入并更新或返回调用方所需状态。
function openAutomation(target?: { roomId?: string; joinId?: string; scheduleId?: string }) {
  if (!canOperate.value) return
  automationToken += 1
  automationTarget.value = { ...target, token: automationToken }
  settingsSection.value = 'automation'
  workspace.value = 'settings'
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// scheduleCommand：处理与schedule Command相关的输入并更新或返回调用方所需状态。
function scheduleCommand(room: Room, join: JoinMapping) {
  // openAutomation 方法：执行该对象的open Automation操作并更新或返回所需状态。
  openAutomation({ roomId: room.id, joinId: join.id })
}

// handleAutomationChanged：响应对应事件并同步应用状态。
function handleAutomationChanged() {
  void loadSnapshot()
}

// handleManualTasksChanged：响应对应事件并同步应用状态。
function handleManualTasksChanged() {
  void loadManualTasks()
}

// handleSettingsSection：响应对应事件并同步应用状态。
function handleSettingsSection(section: SettingsSection) {
  settingsSection.value = canAccessSettingsSection(section, currentUser.value?.role)
    ? section
    : defaultSettingsSection(currentUser.value?.role)
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

// 顶栏搜索框不提供候选列表：按完整路径、教室名精确匹配优先，再做包含匹配。
function jumpToRoom() {
  // query 常量：保存用户输入的筛选条件。
  const query = roomJumpQuery.value.trim().toLocaleLowerCase()
  if (!query) return
  // text 常量：保存text的当前状态或计算值。
  const text = (room: Room) => roomLocationLabel(room, ' / ').toLocaleLowerCase()
  // room 常量：保存room的当前状态或计算值。
  const room =
    rooms.value.find((item) => text(item) === query) ??
    rooms.value.find((item) => item.name.toLocaleLowerCase() === query) ??
    rooms.value.find((item) => text(item).includes(query)) ??
    rooms.value.find((item) => item.name.toLocaleLowerCase().includes(query))
  if (!room) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`未找到匹配「${roomJumpQuery.value.trim()}」的教室。`, true)
    return
  }
  roomJumpQuery.value = ''
  // openRoom 方法：执行该对象的open Room操作并更新或返回所需状态。
  openRoom(room.id)
}

// showError：处理与show Error相关的输入并更新或返回调用方所需状态。
function showError(error: unknown) {
  // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
  showToast(toErrorMessage(error), true)
}

// showSuccess：处理与show Success相关的输入并更新或返回调用方所需状态。
function showSuccess(message: string) {
  // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
  showToast(message, false)
}

// loadBranding：读取所需数据并返回调用方需要的结果。
async function loadBranding() {
  try {
    branding.value = await readJson<Branding>('/api/branding')
  } catch {
    branding.value = { ...defaultBranding }
  }
  // applyBrandingTitle 方法：执行该对象的apply Branding Title操作并更新或返回所需状态。
  applyBrandingTitle()
}

// applyBrandingTitle：处理与apply Branding Title相关的输入并更新或返回调用方所需状态。
function applyBrandingTitle() {
  document.title = branding.value.subtitle
    ? `${branding.value.displayName} · ${branding.value.subtitle}`
    : branding.value.displayName
}

// API 版本与前端版本独立维护，失败时保留占位符，不影响主流程。
async function loadApiVersion() {
  try {
    apiVersion.value = (await readJson<{ version: string }>('/api/version')).version
  } catch {
    apiVersion.value = '未知'
  }
}

// loadRooms：读取所需数据并返回调用方需要的结果。
async function loadRooms() {
  rooms.value = await readJson<Room[]>('/api/rooms')
  // rememberRoomStateVersions 方法：执行该对象的remember Room State Versions操作并更新或返回所需状态。
  rememberRoomStateVersions(rooms.value)
  // ensureSelectedRoom 方法：执行该对象的ensure Selected Room操作并更新或返回所需状态。
  ensureSelectedRoom()
}

// 服务端随 /api/rooms 返回当前 epoch 与每个房间的最新版本。
function rememberRoomStateVersions(list: Room[]) {
  // epoch 常量：保存epoch的当前状态或计算值。
  const epoch = list.find((room) => room.stateEpoch)?.stateEpoch ?? ''
  if (epoch) stateEpoch.value = epoch
  for (const room of list) {
    if (typeof room.stateVersion === 'number') {
      roomStateVersions.set(room.id, room.stateVersion)
    }
  }
}

// ensureSelectedRoom：校验并修正选择范围，确保仍只包含有效对象。
function ensureSelectedRoom() {
  if (rooms.value.some((room) => room.id === selectedRoomId.value)) return
  selectedRoomId.value =
    rooms.value.find((room) => room.id === preferences.room)?.id ?? rooms.value[0]?.id ?? ''
}

// 实时推送只覆盖变化：握手、重连或断流期间的推送会丢失，
// 因此按接口快照校准中控在线状态与控制点状态，保证界面最终与数据库一致。
async function reconcileRooms() {
  if (!authenticated.value) return
  // latest 变量：保存latest的当前状态或计算值。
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
    // rememberRoomStateVersions 方法：执行该对象的remember Room State Versions操作并更新或返回所需状态。
    rememberRoomStateVersions(latest)
    // ensureSelectedRoom 方法：执行该对象的ensure Selected Room操作并更新或返回所需状态。
    ensureSelectedRoom()
    return
  }

  // rememberRoomStateVersions 方法：执行该对象的remember Room State Versions操作并更新或返回所需状态。
  rememberRoomStateVersions(latest)
  for (const room of rooms.value) {
    // controller 常量：保存controller的当前状态或计算值。
    const controller = room.controller
    // latestRoom 常量：保存latest Room的当前状态或计算值。
    const latestRoom = latest.find((item) => item.id === room.id)
    // latestController 常量：保存latest Controller的当前状态或计算值。
    const latestController = latestRoom?.controller
    if (latestRoom) room.stateVersion = latestRoom.stateVersion
    if (!controller || !latestController) continue
    controller.isOnline = latestController.isOnline
    controller.lastError = latestController.lastError
    // latestJoins 常量：保存latest Joins的当前状态或计算值。
    const latestJoins = new Map(latestController.joins.map((join) => [join.id, join]))
    for (const join of controller.joins) {
      // latestJoin 常量：保存latest Join的当前状态或计算值。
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
  // known 常量：保存known的当前状态或计算值。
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
    // snapshot 常量：保存snapshot的当前状态或计算值。
    const snapshot = await readJson<RoomStateSnapshot>(`/api/rooms/${room.id}/state`)
    if (snapshot.epoch !== stateEpoch.value) {
      await reconcileRooms()
      return
    }
    // applyRoomState 方法：执行该对象的apply Room State操作并更新或返回所需状态。
    applyRoomState(room, snapshot)
  } catch {
    // 补齐失败时保留现有数据，下一次事件或重连校准会继续尝试。
  } finally {
    pendingStateRefresh.delete(room.id)
  }
}

// applyRoomState：处理与apply Room State相关的输入并更新或返回调用方所需状态。
function applyRoomState(room: Room, snapshot: RoomStateSnapshot) {
  roomStateVersions.set(room.id, snapshot.version)
  room.stateVersion = snapshot.version
  if (!snapshot.controller) {
    room.controller = null
    return
  }

  // controller 常量：保存controller的当前状态或计算值。
  const controller = room.controller
  if (!controller || controller.id !== snapshot.controller.id) {
    // 中控被替换或新增时控制点集合也变了，整体校准更可靠。
    void reconcileRooms()
    return
  }

  controller.isOnline = snapshot.controller.isOnline
  controller.lastError = snapshot.controller.lastError
  // latestJoins 常量：保存latest Joins的当前状态或计算值。
  const latestJoins = new Map(snapshot.controller.joins.map((join) => [join.id, join]))
  for (const join of controller.joins) {
    // latest 常量：保存latest的当前状态或计算值。
    const latest = latestJoins.get(join.id)
    if (!latest) continue
    join.stateSnapshot = latest.stateSnapshot
    join.enableSnapshot = latest.enableSnapshot
  }
}

// loadSchedules：读取所需数据并返回调用方需要的结果。
async function loadSchedules() {
  schedules.value = await readJson<Schedule[]>('/api/schedules')
}

// loadManualTasks：读取所需数据并返回调用方需要的结果。
async function loadManualTasks() {
  manualTasks.value = await readJson<ManualTask[]>('/api/manual-tasks')
}

// 计划任务与手动任务由后台或他人修改时前端没有事件；定期刷新以同步任务按钮与逾期状态。
// 空闲时额外校准中控状态：断线期间没有推送，靠快照保持界面与实际连接一致。
async function refreshSchedulesInBackground() {
  if (!authenticated.value || document.hidden) return
  // tasks 常量：保存待展示或处理的对象集合。
  const tasks: Promise<void>[] = [loadSchedules(), loadManualTasks()]
  if (hubState.value !== 'connected') tasks.push(reconcileRooms())
  try {
    await Promise.all(tasks)
  } catch {
    // 后台刷新失败时保留现有数据，下一次轮询继续重试。
  }
}

// handleScheduleVisibilityChange：响应对应事件并同步应用状态。
function handleScheduleVisibilityChange() {
  if (document.hidden) return
  void refreshSchedulesInBackground()
  void refreshMediaMtxStatus()
  // 页面长时间隐藏时推送可能已中断，回到前台先校准一次。
  void reconcileRooms()
}

// refreshMediaMtxStatus：重新读取相关状态并刷新界面或缓存。
async function refreshMediaMtxStatus() {
  if (!authenticated.value || document.hidden || mediaMtxRefreshing) return
  mediaMtxRefreshing = true
  // session 常量：保存session的当前状态或计算值。
  const session = mediaMtxSession
  try {
    // response 常量：保存response的当前状态或计算值。
    const response = await fetch('/health/mediamtx', { cache: 'no-store', signal: AbortSignal.timeout(5_000) })
    if (session === mediaMtxSession) {
      mediaMtxState.value = response.ok ? 'available' : response.status === 503 ? 'unavailable' : 'unknown'
    }
    if (response.ok && session === mediaMtxSession) {
      try {
        // versionResponse 常量：保存version Response的当前状态或计算值。
        const versionResponse = await fetch('/api/mediamtx/version', {
          // cache 字段：存放cache对应的状态、配置或业务数据。
          cache: 'no-store',
          // signal 字段：存放signal对应的状态、配置或业务数据。
          signal: AbortSignal.timeout(5_000),
        })
        if (!versionResponse.ok) throw new Error(`HTTP ${versionResponse.status}`)
        // data 常量：保存data的当前状态或计算值。
        const data: { version?: unknown } = await versionResponse.json()
        if (typeof data.version !== 'string' || !data.version.trim()) throw new Error('Invalid MediaMTX version')
        if (session === mediaMtxSession) mediaMtxVersion.value = data.version
      } catch {
        if (session === mediaMtxSession) mediaMtxVersion.value = '未知'
      }
    } else if (session === mediaMtxSession) {
      mediaMtxVersion.value = '未知'
    }
  } catch {
    if (session === mediaMtxSession) {
      mediaMtxState.value = 'unknown'
      mediaMtxVersion.value = '未知'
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
    mediaMtxVersion.value = '未知'
  }
})

// loadCurrentUser：读取所需数据并返回调用方需要的结果。
async function loadCurrentUser() {
  currentUser.value = await readCurrentUser()
}

// bootstrap：处理与bootstrap相关的输入并更新或返回调用方所需状态。
async function bootstrap() {
  if (bootstrapStarted) return
  bootstrapStarted = true
  // disconnectsAtStart 常量：保存disconnects At Start的当前状态或计算值。
  const disconnectsAtStart = backendDisconnects
  checkingAuth.value = true
  startupFailed.value = false
  startupError.value = ''
  // 入口路径以外的地址在首屏立即重置，并按「非法地址回总览」处理。
  if (!isAppRootPath(window.location.pathname, APP_ROOT) || window.location.search) {
    window.history.replaceState(null, '', buildAddress('#overview'))
  }
  await loadBranding()
  await loadApiVersion()
  try {
    await loadCurrentUser()
    if (currentUser.value) {
      try {
        await loadUiPreferences()
      } catch (error) {
        // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
        showError(error)
      }
      // initializeAppearance 方法：执行该对象的initialize Appearance操作并更新或返回所需状态。
      initializeAppearance(preferences)
      railCollapsed.value = preferences.railCollapsed
      selectedRoomId.value = preferences.room
      authenticated.value = true
      try {
        await loadSnapshot()
      } catch (error) {
        // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
        showError(error)
      }
      // 地址栏带路径时以它为准：合法则进入该工作区，非法则跳回总览；
      // 没有路径时恢复账号上次访问且当前角色仍可用的工作区。
      const role = currentUser.value?.role
      // parsedHash 常量：保存parsed Hash的当前状态或计算值。
      const parsedHash = parseWorkspaceHash(window.location.hash, role)
      // requested 常量：保存requested的当前状态或计算值。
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
      // syncAddress 方法：执行该对象的sync Address操作并更新或返回所需状态。
      syncAddress()
    } else {
      // clearAddress 方法：执行该对象的clear Address操作并更新或返回所需状态。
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

// restoreAfterReconnect：处理与restore After Reconnect相关的输入并更新或返回调用方所需状态。
async function restoreAfterReconnect() {
  if (!authenticated.value) return
  // token 常量：标识异步批次，忽略过期回调或响应。
  const token = ++recoveryToken
  try {
    // user 常量：保存user的当前状态或计算值。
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

// loadSnapshot：读取所需数据并返回调用方需要的结果。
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
    // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
    showError(error)
  }
  // initializeAppearance 方法：执行该对象的initialize Appearance操作并更新或返回所需状态。
  initializeAppearance(preferences)
  railCollapsed.value = preferences.railCollapsed
  selectedRoomId.value = preferences.room
  authenticated.value = true
  // dismissToasts 方法：执行该对象的dismiss Toasts操作并更新或返回所需状态。
  dismissToasts()
  try {
    await loadSnapshot()
  } catch (error) {
    // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
    showError(error)
  }
  // clearReceipts 方法：执行该对象的clear Receipts操作并更新或返回所需状态。
  clearReceipts()
  // resetTraffic 方法：执行该对象的reset Traffic操作并更新或返回所需状态。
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
      // title 字段：存放title对应的状态、配置或业务数据。
      title: '退出登录',
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '确认退出',
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'danger',
    }))
  ) {
    return
  }

  try {
    await request('/api/auth/logout', { method: 'POST' })
  } catch (error) {
    // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
    showError(error)
  } finally {
    await clearSession()
  }
}

// clearSession：清空相应状态、选择或提示。
async function clearSession() {
  recoveryToken += 1
  hubConnectToken += 1
  // clearHubRetry 方法：执行该对象的clear Hub Retry操作并更新或返回所需状态。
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
  // clearAddress 方法：执行该对象的clear Address操作并更新或返回所需状态。
  clearAddress()
  // clearReceipts 方法：执行该对象的clear Receipts操作并更新或返回所需状态。
  clearReceipts()
  // resetTraffic 方法：执行该对象的reset Traffic操作并更新或返回所需状态。
  resetTraffic()
  // dismissToasts 方法：执行该对象的dismiss Toasts操作并更新或返回所需状态。
  dismissToasts()
}

// refreshData：重新读取相关状态并刷新界面或缓存。
async function refreshData() {
  busy.value = true
  try {
    await loadSnapshot()
    // showSuccess 方法：执行该对象的show Success操作并更新或返回所需状态。
    showSuccess('状态已刷新')
  } catch (error) {
    // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
    showError(error)
  } finally {
    busy.value = false
  }
}

// handleRoomsChanged：响应对应事件并同步应用状态。
async function handleRoomsChanged() {
  try {
    await loadSnapshot()
  } catch (error) {
    // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
    showError(error)
  }
}

// 导入会同时替换站点品牌与全部位置、教室和任务，需要刷新整个快照。
async function handleConfigImported() {
  await loadBranding()
  await handleRoomsChanged()
}

// handleBrandingSaved：响应对应事件并同步应用状态。
function handleBrandingSaved(saved: Branding) {
  branding.value = saved
  // applyBrandingTitle 方法：执行该对象的apply Branding Title操作并更新或返回所需状态。
  applyBrandingTitle()
}

// handleSettingsNotify：响应对应事件并同步应用状态。
function handleSettingsNotify(payload: { message: string; isError: boolean }) {
  // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
  showToast(payload.message, payload.isError)
}

// sendDigitalPulse：处理与send Digital Pulse相关的输入并更新或返回调用方所需状态。
async function sendDigitalPulse(room: Room, join: JoinMapping) {
  // 控制点开启确认弹窗时先征得确认；关闭则直接下发指令。
  if (join.showConfirmationPopup !== false) {
    // confirmed 常量：保存confirmed的当前状态或计算值。
    const confirmed = await confirmAction(`确认向「${room.name}」发送「${join.name}」指令？`, {
      // title 字段：存放title对应的状态、配置或业务数据。
      title: '确认发送指令',
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '确认发送',
    })
    if (!confirmed) return
  }

  // receipt 常量：保存receipt的当前状态或计算值。
  const receipt: CommandReceipt = {
    // id 字段：存放关联对象的唯一标识。
    id: createReceiptId(),
    // at 字段：存放相关事件或状态的时间。
    at: new Date().toISOString(),
    // roomId 字段：存放关联对象的唯一标识。
    roomId: room.id,
    // roomName 字段：存放room Name对应的状态、配置或业务数据。
    roomName: room.name,
    // joinId 字段：存放关联对象的唯一标识。
    joinId: join.id,
    // joinName 字段：存放join Name对应的状态、配置或业务数据。
    joinName: join.name,
    // status 字段：存放status对应的状态、配置或业务数据。
    status: 'sending',
    // message 字段：存放操作失败信息或提示文本。
    message: null,
  }
  // addReceipt 方法：执行该对象的add Receipt操作并更新或返回所需状态。
  addReceipt(receipt)

  try {
    await request(`/api/joins/${join.id}/pulse`, { method: 'POST' })
    // updateReceipt 方法：执行该对象的update Receipt操作并更新或返回所需状态。
    updateReceipt(receipt.id, { status: 'sent', at: new Date().toISOString() })
    // showSuccess 方法：执行该对象的show Success操作并更新或返回所需状态。
    showSuccess(`已发送：${join.name}`)
  } catch (error) {
    // message 常量：保存当前操作或请求的错误提示。
    const message = toErrorMessage(error)
    // updateReceipt 方法：执行该对象的update Receipt操作并更新或返回所需状态。
    updateReceipt(receipt.id, { status: 'failed', message, at: new Date().toISOString() })
    // showError 方法：执行该对象的show Error操作并更新或返回所需状态。
    showError(error)
  }
}

// applyJoinUpdate：处理与apply Join Update相关的输入并更新或返回调用方所需状态。
function applyJoinUpdate(event: {
  // controllerId 字段：存放关联对象的唯一标识。
  controllerId: string
  // roomId 字段：存放关联对象的唯一标识。
  roomId?: string
  // joinNumber 字段：存放join Number对应的状态、配置或业务数据。
  joinNumber: number
  // value 字段：存放value对应的状态、配置或业务数据。
  value: boolean
  // lastReportedAtUtc 字段：存放last Reported At Utc对应的状态、配置或业务数据。
  lastReportedAtUtc: string
  // epoch 字段：存放epoch对应的状态、配置或业务数据。
  epoch?: string
  // version 字段：存放version对应的状态、配置或业务数据。
  version?: number
}) {
  // 一个上报 Join 可能同时被映射为状态 Join 和使能 Join。
  lastHubEventAt.value = event.lastReportedAtUtc || new Date().toISOString()
  // room 常量：保存room的当前状态或计算值。
  const room = rooms.value.find((item) =>
    event.roomId ? item.id === event.roomId : item.controller?.id === event.controllerId,
  )
  if (!room) return
  // trackStateEvent 方法：执行该对象的track State Event操作并更新或返回所需状态。
  trackStateEvent(room, event.epoch ?? '', event.version ?? 0)
  // controller 常量：保存controller的当前状态或计算值。
  const controller = room.controller
  if (!controller || controller.id !== event.controllerId) return
  // snapshot 常量：保存snapshot的当前状态或计算值。
  const snapshot = {
    // digitalValue 字段：存放digital Value对应的状态、配置或业务数据。
    digitalValue: event.value,
    // lastReportedAtUtc 字段：存放last Reported At Utc对应的状态、配置或业务数据。
    lastReportedAtUtc: event.lastReportedAtUtc,
  }
  for (const join of controller.joins) {
    if (join.stateJoinNumber === event.joinNumber) join.stateSnapshot = snapshot
    if (join.enableJoinNumber === event.joinNumber) join.enableSnapshot = snapshot
  }
}

// clearHubRetry：清空相应状态、选择或提示。
function clearHubRetry() {
  if (hubRetryTimer !== undefined) {
    // clearTimeout 方法：执行该对象的clear Timeout操作并更新或返回所需状态。
    clearTimeout(hubRetryTimer)
    hubRetryTimer = undefined
  }
}

// 快照与实时推送可能交错到达；按全局序号合并，保证顺序一致且不重复。
function mergeTraffic(entries: ControllerTrafficEntry[]) {
  if (!entries.length) return
  // map 常量：按对象键保存查找或聚合状态。
  const map = new Map<number, ControllerTrafficEntry>()
  for (const entry of trafficEntries.value) map.set(entry.sequence, entry)
  for (const entry of entries) {
    if (entry.controllerId === trafficControllerId.value) map.set(entry.sequence, entry)
  }
  trafficEntries.value = [...map.values()]
    .sort((left, right) => left.sequence - right.sequence)
    .slice(-TRAFFIC_MAX_ENTRIES)
}

// receiveTraffic：处理与receive Traffic相关的输入并更新或返回调用方所需状态。
function receiveTraffic(entry: ControllerTrafficEntry) {
  if (entry.controllerId !== trafficControllerId.value) return
  lastHubEventAt.value = entry.timestampUtc || new Date().toISOString()
  // mergeTraffic 方法：执行该对象的merge Traffic操作并更新或返回所需状态。
  mergeTraffic([entry])
}

// loadRecentTraffic：读取所需数据并返回调用方需要的结果。
async function loadRecentTraffic(controllerId: string) {
  // token 常量：标识异步批次，忽略过期回调或响应。
  const token = (trafficRequestToken += 1)
  trafficLoading.value = true
  try {
    // recent 常量：保存recent的当前状态或计算值。
    const recent = await readJson<ControllerTrafficEntry[]>(`/api/controllers/${controllerId}/traffic`)
    if (token !== trafficRequestToken || trafficControllerId.value !== controllerId) return
    trafficError.value = ''
    // mergeTraffic 方法：执行该对象的merge Traffic操作并更新或返回所需状态。
    mergeTraffic(recent)
  } catch (error) {
    if (token === trafficRequestToken && trafficControllerId.value === controllerId) {
      trafficError.value = toErrorMessage(error)
    }
  } finally {
    if (token === trafficRequestToken) trafficLoading.value = false
  }
}

// subscribeTraffic：处理与subscribe Traffic相关的输入并更新或返回调用方所需状态。
async function subscribeTraffic(connection: HubConnection) {
  // controllerId 常量：保存关联对象的唯一标识。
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
  // controllerId 常量：保存关联对象的唯一标识。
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

  // previous 常量：保存previous的当前状态或计算值。
  const previous = trafficControllerId.value
  trafficControllerId.value = controllerId
  trafficRequestToken += 1
  trafficEntries.value = []
  trafficError.value = ''
  trafficLoading.value = false

  // connection 常量：保存connection的当前状态或计算值。
  const connection = hub
  // connected 常量：保存connected的当前状态或计算值。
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

// resetTraffic：处理与reset Traffic相关的输入并更新或返回调用方所需状态。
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

// connectToRoomHub：处理与connect To Room Hub相关的输入并更新或返回调用方所需状态。
async function connectToRoomHub(roomIds: string[]) {
  // token 常量：标识异步批次，忽略过期回调或响应。
  const token = (hubConnectToken += 1)
  // clearHubRetry 方法：执行该对象的clear Hub Retry操作并更新或返回所需状态。
  clearHubRetry()
  // previous 常量：保存previous的当前状态或计算值。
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
      // controllerId 字段：存放关联对象的唯一标识。
      controllerId: string
      // roomId 字段：存放关联对象的唯一标识。
      roomId?: string
      // isOnline 字段：表示对应条件是否成立或功能是否启用。
      isOnline: boolean
      // lastError 字段：存放操作失败信息或提示文本。
      lastError: string | null
      // epoch 字段：存放epoch对应的状态、配置或业务数据。
      epoch?: string
      // version 字段：存放version对应的状态、配置或业务数据。
      version?: number
    }) => {
      lastHubEventAt.value = new Date().toISOString()
      // room 常量：保存room的当前状态或计算值。
      const room = rooms.value.find((item) =>
        event.roomId ? item.id === event.roomId : item.controller?.id === event.controllerId,
      )
      if (!room) return
      // trackStateEvent 方法：执行该对象的track State Event操作并更新或返回所需状态。
      trackStateEvent(room, event.epoch ?? '', event.version ?? 0)
      // controller 常量：保存controller的当前状态或计算值。
      const controller = room.controller
      if (controller?.id === event.controllerId) {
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
    // scheduleHubReconnect 方法：执行该对象的schedule Hub Reconnect操作并更新或返回所需状态。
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
    // scheduleHubReconnect 方法：执行该对象的schedule Hub Reconnect操作并更新或返回所需状态。
    scheduleHubReconnect()
  }
}

watch(
  () => `${authenticated.value}:${rooms.value.map((room) => room.id).join(',')}`,
  () => void connectToRoomHub(rooms.value.map((room) => room.id)),
)

onMounted(() => {
  // initializeAppearance 方法：执行该对象的initialize Appearance操作并更新或返回所需状态。
  initializeAppearance()
  // loadStoredReceipts 方法：执行该对象的load Stored Receipts操作并更新或返回所需状态。
  loadStoredReceipts()
  stopBackendMonitor = monitorBackend((status) => {
    // previous 常量：保存previous的当前状态或计算值。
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
  // clearHubRetry 方法：执行该对象的clear Hub Retry操作并更新或返回所需状态。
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
              :rooms="rooms" :selected-room-id="selectedRoomId" :current-user="currentUser"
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
        <span class="statusbar-item">Web v{{ webVersion }} / API v{{ apiVersion }} / MediaMTX {{ mediaMtxVersion }}</span>
      </footer>
    </div>

    <ToastHost />

    <ConfirmDialog />
    </div>
  </div>
</template>
