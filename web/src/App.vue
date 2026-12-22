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
const checkingAuth = ref(true)
const backendStatus = ref<BackendStatus>('connecting')
const platformAddress = window.location.host
let stopBackendMonitor: (() => void) | undefined
let bootstrapStarted = false
let backendDisconnects = 0
let recoveryToken = 0
const startupFailed = ref(false)
const startupError = ref('')
const busy = ref(false)
const rooms = ref<Room[]>([])
const schedules = ref<Schedule[]>([])
const manualTasks = ref<ManualTask[]>([])
const selectedRoomId = ref('')
const { preferences, loadUiPreferences } = useUiPreferences()
const snapshotError = ref('')
const currentUser = ref<CurrentUser | null>(null)
const workspace = ref<Workspace>('overview')
const settingsSection = ref<SettingsSection>('branding')
const settingsFocusRoomId = ref('')
const automationTarget = ref<AutomationTarget | null>(null)
const branding = ref<Branding>({ ...defaultBranding })
const webVersion = __APP_VERSION__
const apiVersion = ref('…')
const railOpen = ref(false)
const railCollapsed = ref(false)
const workspaceScroll = ref<HTMLElement | null>(null)
const roomJumpQuery = ref('')
const searchInput = ref<HTMLInputElement | null>(null)
let automationToken = 0

const canOperate = computed(() => currentUser.value?.role !== 'viewer')

const activeWorkspace = computed(() => workspaceMeta[workspace.value])

const { theme, density, motion, themePickerOptions, initializeAppearance, setTheme } = useAppearance()
// 各工作区的页头操作统一传送到顶部栏。
const actionSlot = ref<HTMLElement | null>(null)
provide(actionSlotKey, actionSlot)
const currentDateTime = ref(new Date())
let clockInterval: ReturnType<typeof setInterval> | undefined
// 定时任务在后台执行后没有推送事件；轮询计划数据以清除过期的逾期提示。
const SCHEDULE_REFRESH_MS = 15_000
let scheduleRefreshTimer: ReturnType<typeof setInterval> | undefined
let mediaMtxRefreshTimer: ReturnType<typeof setInterval> | undefined
const mediaMtxState = ref<MediaMtxState>('unknown')
const mediaMtxVersion = ref('未知')
let mediaMtxRefreshing = false
let mediaMtxSession = 0

const hubState = ref<'connecting' | 'connected' | 'disconnected'>('disconnected')
const lastHubEventAt = ref<string | null>(null)
// 实时事件带 epoch + version；跳号或服务端重启后按单房间快照补齐。
const stateEpoch = ref('')
const roomStateVersions = new Map<string, number>()
const pendingStateRefresh = new Set<string>()
let hub: HubConnection | null = null
// SignalR 自动重连放弃后由这里继续重试；令牌让旧连接的回调不再影响当前状态。
const HUB_RETRY_MS = 5_000
let hubRetryTimer: ReturnType<typeof setTimeout> | undefined
let hubConnectToken = 0

const { receipts, loadStoredReceipts, clearReceipts, addReceipt, updateReceipt, createReceiptId } =
  useCommandReceipts()

// 管理员通讯监视：只保留单个中控的最近记录，关闭面板立即退订。
const TRAFFIC_MAX_ENTRIES = 400
const trafficControllerId = ref('')
const trafficEntries = ref<ControllerTrafficEntry[]>([])
const trafficLoading = ref(false)
const trafficError = ref('')
let trafficRequestToken = 0

const confirmAction = useConfirm()

const configuredRoomCount = computed(() => rooms.value.filter((room) => room.controller).length)
const onlineRoomCount = computed(
  () => rooms.value.filter((room) => room.controller?.isOnline).length,
)
const offlineRoomCount = computed(
  () => rooms.value.filter((room) => room.controller && !room.controller.isOnline).length,
)
const unconfiguredRoomCount = computed(() => rooms.value.filter((room) => !room.controller).length)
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
const attentionCount = computed(
  () => offlineRoomCount.value + unconfiguredRoomCount.value + overdueScheduleCount.value,
)

const clockDate = computed(() =>
  currentDateTime.value.toLocaleDateString('zh-CN', { month: 'long', day: 'numeric', weekday: 'short' }),
)
const clockTime = computed(() => currentDateTime.value.toLocaleTimeString('zh-CN', { hour12: false }))

const hubStateLabel = computed(() => {
  if (hubState.value === 'connected') return '平台已连接'
  if (hubState.value === 'connecting') return '平台连接中'
  return '实时通道已断开'
})

const hubStateTone = computed(() => {
  if (hubState.value === 'connected') return 'success'
  if (hubState.value === 'connecting') return 'warning'
  return 'danger'
})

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

function navigate(target: Workspace) {
  if (!canAccessWorkspace(target, currentUser.value?.role)) return
  if (target === 'settings' || target === 'audit') settingsFocusRoomId.value = ''
  if (target === 'settings' && !canAccessSettingsSection(settingsSection.value, currentUser.value?.role)) {
    settingsSection.value = defaultSettingsSection(currentUser.value?.role)
  }
  workspace.value = target
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

function openRoom(roomId: string) {
  if (!canOperate.value) return
  selectedRoomId.value = roomId
  navigate('operate')
}

function openSettings(section: SettingsSection, roomId = '') {
  if (!canAccessSettingsSection(section, currentUser.value?.role)) return
  settingsSection.value = section
  settingsFocusRoomId.value = roomId
  workspace.value = 'settings'
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

function openAutomation(target?: { roomId?: string; joinId?: string; scheduleId?: string }) {
  if (!canOperate.value) return
  automationToken += 1
  automationTarget.value = { ...target, token: automationToken }
  settingsSection.value = 'automation'
  workspace.value = 'settings'
  void nextTick(() => workspaceScroll.value?.scrollTo({ top: 0 }))
}

function scheduleCommand(room: Room, join: JoinMapping) {
  openAutomation({ roomId: room.id, joinId: join.id })
}

function handleAutomationChanged() {
  void loadSnapshot()
}

function handleManualTasksChanged() {
  void loadManualTasks()
}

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

function showError(error: unknown) {
  showToast(toErrorMessage(error), true)
}

function showSuccess(message: string) {
  showToast(message, false)
}

async function loadBranding() {
  try {
    branding.value = await readJson<Branding>('/api/branding')
  } catch {
    branding.value = { ...defaultBranding }
  }
  applyBrandingTitle()
}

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

async function loadSchedules() {
  schedules.value = await readJson<Schedule[]>('/api/schedules')
}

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

function handleScheduleVisibilityChange() {
  if (document.hidden) return
  void refreshSchedulesInBackground()
  void refreshMediaMtxStatus()
  // 页面长时间隐藏时推送可能已中断，回到前台先校准一次。
  void reconcileRooms()
}

async function refreshMediaMtxStatus() {
  if (!authenticated.value || document.hidden || mediaMtxRefreshing) return
  mediaMtxRefreshing = true
  const session = mediaMtxSession
  try {
    const response = await fetch('/health/mediamtx', { cache: 'no-store', signal: AbortSignal.timeout(5_000) })
    if (session === mediaMtxSession) {
      mediaMtxState.value = response.ok ? 'available' : response.status === 503 ? 'unavailable' : 'unknown'
    }
    if (response.ok && session === mediaMtxSession) {
      try {
        const versionResponse = await fetch('/api/mediamtx/version', {
          cache: 'no-store',
          signal: AbortSignal.timeout(5_000),
        })
        if (!versionResponse.ok) throw new Error(`HTTP ${versionResponse.status}`)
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

async function loadCurrentUser() {
  currentUser.value = await readCurrentUser()
}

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
  await loadApiVersion()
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

function handleBrandingSaved(saved: Branding) {
  branding.value = saved
  applyBrandingTitle()
}

function handleSettingsNotify(payload: { message: string; isError: boolean }) {
  showToast(payload.message, payload.isError)
}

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

function receiveTraffic(entry: ControllerTrafficEntry) {
  if (entry.controllerId !== trafficControllerId.value) return
  lastHubEventAt.value = entry.timestampUtc || new Date().toISOString()
  mergeTraffic([entry])
}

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
