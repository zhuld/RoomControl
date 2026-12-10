<script setup lang="ts">
import { HubConnectionBuilder, type HubConnection } from '@microsoft/signalr'
import { computed, nextTick, onBeforeUnmount, onMounted, provide, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from './api'
import LoginScreen from './components/LoginScreen.vue'
import CanvasNest from './components/ui/CanvasNest.vue'
import LogsPage from './components/LogsPage.vue'
import OperateWorkspace from './components/OperateWorkspace.vue'
import OverviewWorkspace from './components/OverviewWorkspace.vue'
import SettingsPage from './components/SettingsPage.vue'
import TaskRail from './components/TaskRail.vue'
import ConfirmHost from './components/ui/ConfirmHost.vue'
import ToastHost from './components/ui/ToastHost.vue'
import UiIcon from './components/ui/UiIcon.vue'
import SelectField from './components/ui/SelectField.vue'
import { useConfirmDialog } from './lib/confirm'
import { isOverdue } from './lib/format'
import { actionSlotKey } from './lib/layout'
import { roomLocationLabel } from './lib/rooms'
import { dismissToasts, showToast } from './lib/toast'
import {
  canAccessSettingsSection,
  canAccessWorkspace,
  defaultSettingsSection,
} from './lib/settings'
import BrandLogo from './components/ui/BrandLogo.vue'
import {
  defaultBranding,
  resolveMotionPreference,
  resolveThemeName,
  themeOptions,
  workspaceMeta,
  type AutomationTarget,
  type Branding,
  type CommandReceipt,
  type ControllerTrafficEntry,
  type CurrentUser,
  type Density,
  type JoinMapping,
  type ManualTask,
  type MotionPreference,
  type Room,
  type Schedule,
  type SettingsSection,
  type ThemeName,
  type UserRole,
  type Workspace,
} from './types'

// 根组件维护会话、连接、当前工作区与命令回执；页面只负责各自任务流。
const authenticated = ref(false)
const checkingAuth = ref(true)
const apiReady = ref(false)
const startupFailed = ref(false)
const busy = ref(false)
const rooms = ref<Room[]>([])
const schedules = ref<Schedule[]>([])
const manualTasks = ref<ManualTask[]>([])
const selectedRoomId = ref('')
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
const railCollapsed = ref(localStorage.getItem('roomcontrol.rail.collapsed') === '1')
const workspaceScroll = ref<HTMLElement | null>(null)
const roomJumpQuery = ref('')
const searchInput = ref<HTMLInputElement | null>(null)
let automationToken = 0

const canOperate = computed(() => currentUser.value?.role !== 'viewer')

const activeWorkspace = computed(() => workspaceMeta[workspace.value])

const theme = ref<ThemeName>('pine')
const density = ref<Density>('comfortable')
const motion = ref<MotionPreference>('auto')
const themePickerOptions = themeOptions.map(({ value, label, swatch }) => ({ value, label, swatch }))
// 各工作区的页头操作统一传送到顶部栏。
const actionSlot = ref<HTMLElement | null>(null)
provide(actionSlotKey, actionSlot)
const currentDateTime = ref(new Date())
let clockInterval: ReturnType<typeof setInterval> | undefined
// 自动任务在后台执行后没有推送事件；轮询计划数据以清除过期的逾期提示。
const SCHEDULE_REFRESH_MS = 15_000
let scheduleRefreshTimer: ReturnType<typeof setInterval> | undefined

const hubState = ref<'connecting' | 'connected' | 'disconnected'>('disconnected')
const lastHubEventAt = ref<string | null>(null)
let hub: HubConnection | null = null
// SignalR 自动重连放弃后由这里继续重试；令牌让旧连接的回调不再影响当前状态。
const HUB_RETRY_MS = 5_000
let hubRetryTimer: ReturnType<typeof setTimeout> | undefined
let hubConnectToken = 0

const receipts = ref<CommandReceipt[]>([])
const RECEIPT_STORAGE_KEY = 'roomcontrol.receipts'

// 管理员通讯监视：只保留单个中控的最近记录，关闭面板立即退订。
const TRAFFIC_MAX_ENTRIES = 400
const trafficControllerId = ref('')
const trafficEntries = ref<ControllerTrafficEntry[]>([])
const trafficLoading = ref(false)
const trafficError = ref('')
let trafficRequestToken = 0

const { confirmation, confirmAction, resolveConfirmation } = useConfirmDialog()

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

function applyTheme() {
  document.documentElement.setAttribute('data-theme', theme.value)
  const meta = document.querySelector<HTMLMetaElement>('meta[name="theme-color"]')
  if (meta) {
    meta.content = getComputedStyle(document.documentElement).getPropertyValue('--rail').trim()
  }
}

function applyDensity() {
  document.documentElement.setAttribute('data-density', density.value)
}

// 跟随系统时不写属性，交给样式表的媒体查询决定；显式选择才写 on/off。
function applyMotion() {
  if (motion.value === 'auto') {
    document.documentElement.removeAttribute('data-motion')
    return
  }
  document.documentElement.setAttribute('data-motion', motion.value)
}

watch(
  theme,
  (newTheme) => {
    localStorage.setItem('theme', newTheme)
    applyTheme()
  },
)

watch(
  density,
  (newDensity) => {
    localStorage.setItem('roomcontrol.density', newDensity)
    applyDensity()
  },
)

watch(
  motion,
  (newMotion) => {
    localStorage.setItem('roomcontrol.motion', newMotion)
    applyMotion()
  },
)

watch(workspace, (value) => {
  localStorage.setItem('roomcontrol.workspace', value)
  railOpen.value = false
  // 切换到总览或配置页时立即同步一次计划，避免显示已执行任务的旧时间。
  if (value === 'overview' || value === 'settings') void refreshSchedulesInBackground()
})

watch(railCollapsed, (collapsed) => {
  localStorage.setItem('roomcontrol.rail.collapsed', collapsed ? '1' : '0')
})

watch(selectedRoomId, (roomId) => {
  if (roomId) localStorage.setItem('roomcontrol.room', roomId)
})

// 回执只保留当前会话；刷新后仍可核对最近的发送结果。
watch(
  receipts,
  (value) => {
    try {
      sessionStorage.setItem(RECEIPT_STORAGE_KEY, JSON.stringify(value))
    } catch {
      // 存储不可用时仍保留内存中的回执。
    }
  },
  { deep: true },
)

watch(currentUser, (user) => {
  if (!user) return
  // 角色变化后离开该角色无权访问的工作区（如观看员不再有配置入口）。
  if (!canAccessWorkspace(workspace.value, user.role)) {
    workspace.value = 'overview'
  }
  // 角色变化后把当前配置步骤收敛到该角色可访问的步骤。
  if (!canAccessSettingsSection(settingsSection.value, user.role)) {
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

function loadStoredReceipts() {
  try {
    const parsed = JSON.parse(sessionStorage.getItem(RECEIPT_STORAGE_KEY) ?? '[]') as CommandReceipt[]
    receipts.value = parsed
      .filter((receipt) => receipt && (receipt.status === 'sent' || receipt.status === 'failed'))
      .slice(0, 50)
  } catch {
    receipts.value = []
  }
}

function clearReceipts() {
  receipts.value = []
  try {
    sessionStorage.removeItem(RECEIPT_STORAGE_KEY)
  } catch {
    // 忽略存储失败。
  }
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
  ensureSelectedRoom()
}

function ensureSelectedRoom() {
  if (rooms.value.some((room) => room.id === selectedRoomId.value)) return
  const storedRoom = localStorage.getItem('roomcontrol.room') ?? ''
  selectedRoomId.value =
    rooms.value.find((room) => room.id === storedRoom)?.id ?? rooms.value[0]?.id ?? ''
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
    ensureSelectedRoom()
    return
  }

  for (const room of rooms.value) {
    const controller = room.controller
    const latestController = latest.find((item) => item.id === room.id)?.controller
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
  // 页面长时间隐藏时推送可能已中断，回到前台先校准一次。
  void reconcileRooms()
}

async function loadCurrentUser() {
  try {
    const me = await readJson<{ username: string; role: UserRole }>('/api/auth/me')
    currentUser.value = { username: me.username, role: me.role }
  } catch {
    currentUser.value = null
  }
}

// 后端未完成启动（含数据库迁移与初始化）前保持启动提示，轮询健康检查。
async function waitForBackend() {
  let attempts = 0
  while (!apiReady.value) {
    attempts += 1
    try {
      const response = await fetch('/health', { cache: 'no-store', signal: AbortSignal.timeout(5_000) })
      if (response.ok) {
        apiReady.value = true
        return
      }
    } catch {
      // 后端尚未监听端口，稍后重试。
    }
    if (attempts >= 12) return
    await new Promise((resolve) => setTimeout(resolve, 2_000))
  }
}

async function bootstrap() {
  checkingAuth.value = true
  startupFailed.value = false
  apiReady.value = false
  await waitForBackend()
  if (!apiReady.value) {
    startupFailed.value = true
    checkingAuth.value = false
    return
  }

  await loadBranding()
  await loadApiVersion()
  try {
    await loadCurrentUser()
    authenticated.value = !!currentUser.value
    if (authenticated.value) {
      try {
        await loadSnapshot()
      } catch (error) {
        showError(error)
      }
      const stored = localStorage.getItem('roomcontrol.workspace')
      // 只恢复当前存在且有权访问的工作区，避免使用过期或无效的存储值。
      if (stored && stored in workspaceMeta && canAccessWorkspace(stored as Workspace, currentUser.value?.role)) {
        workspace.value = stored as Workspace
      }
    }
  } catch {
    authenticated.value = false
  } finally {
    checkingAuth.value = false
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
  authenticated.value = true
  dismissToasts()
  try {
    await loadSnapshot()
  } catch (error) {
    showError(error)
  }
  clearReceipts()
  resetTraffic()
  workspace.value = 'overview'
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
    clearReceipts()
    resetTraffic()
    dismissToasts()
  }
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

function handleThemeChanged(newTheme: ThemeName) {
  theme.value = newTheme
}

function handleSettingsNotify(payload: { message: string; isError: boolean }) {
  showToast(payload.message, payload.isError)
}

function updateReceipt(id: string, patch: Partial<CommandReceipt>) {
  receipts.value = receipts.value.map((receipt) =>
    receipt.id === id ? { ...receipt, ...patch } : receipt,
  )
}

function createReceiptId() {
  return typeof crypto !== 'undefined' && 'randomUUID' in crypto
    ? crypto.randomUUID()
    : `${Date.now()}-${Math.random().toString(16).slice(2)}`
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
  receipts.value = [receipt, ...receipts.value].slice(0, 50)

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
  joinNumber: number
  value: boolean
  lastReportedAtUtc: string
}) {
  // 一个上报 Join 可能同时被映射为状态 Join 和使能 Join。
  lastHubEventAt.value = event.lastReportedAtUtc || new Date().toISOString()
  const controller = rooms.value.find((room) => room.controller?.id === event.controllerId)?.controller
  if (!controller) return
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
      isOnline: boolean
      lastError: string | null
    }) => {
      lastHubEventAt.value = new Date().toISOString()
      const controller = rooms.value.find((room) => room.controller?.id === event.controllerId)?.controller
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
    hub = connection
    hubState.value = 'connected'
    // 从读取快照到加入分组之间的推送已经错过，先用最新快照补齐。
    await reconcileRooms()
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
  // 主题与密度先应用，避免登录页出现闪烁。
  theme.value = resolveThemeName(localStorage.getItem('theme'))
  density.value = localStorage.getItem('roomcontrol.density') === 'compact' ? 'compact' : 'comfortable'
  motion.value = resolveMotionPreference(localStorage.getItem('roomcontrol.motion'))
  applyTheme()
  applyDensity()
  applyMotion()
  loadStoredReceipts()
  void bootstrap()
  clockInterval = setInterval(() => {
    currentDateTime.value = new Date()
  }, 1000)
  scheduleRefreshTimer = setInterval(refreshSchedulesInBackground, SCHEDULE_REFRESH_MS)
  document.addEventListener('visibilitychange', handleScheduleVisibilityChange)
  window.addEventListener('keydown', handleGlobalKeydown)
})

onBeforeUnmount(() => {
  if (clockInterval !== undefined) clearInterval(clockInterval)
  if (scheduleRefreshTimer !== undefined) clearInterval(scheduleRefreshTimer)
  clearHubRetry()
  document.removeEventListener('visibilitychange', handleScheduleVisibilityChange)
  window.removeEventListener('keydown', handleGlobalKeydown)
  void hub?.stop()
})
</script>

<template>
  <!-- 启动状态、登录页和已登录主界面互斥显示。 -->
  <main v-if="!apiReady || checkingAuth" class="loading-screen">
    <div v-if="startupFailed" class="loading-failure" role="alert">
      <span class="empty-icon">
        <UiIcon name="alert" :size="22" />
      </span>
      <h2>无法连接服务器</h2>
      <span>请确认 RoomControl 服务已启动、网络可达，然后重试。启动后会自动完成数据库检查。</span>
      <button type="button" class="btn btn-primary" @click="bootstrap">重试连接</button>
    </div>
    <template v-else>
      <CanvasNest />
      <span class="spinner"></span>
      <span>{{ apiReady ? '正在连接控制平台…' : '系统启动中…' }}</span>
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
        <BrandLogo :logo-data-url="branding.logoDataUrl" :label="branding.displayName" :title="branding.displayName" />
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
      :online-count="onlineRoomCount" :attention-count="attentionCount"
      :rail-collapsed="railCollapsed" @navigate="navigate" @logout="logout"
      @toggle-collapse="railCollapsed = !railCollapsed" />

    <button v-if="railOpen" type="button" class="rail-scrim" aria-label="关闭任务导航" @click="railOpen = false"></button>

    <section class="workspace">
      <div ref="workspaceScroll" class="workspace-scroll" :class="{ 'is-fill': workspace === 'audit' }">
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
            :manual-tasks="manualTasks" :current-user="currentUser" :now="currentDateTime" @select-room="openRoom"
            @open-automation="openAutomation" @open-settings="openSettings" @notify="handleSettingsNotify" />

          <OperateWorkspace v-else-if="workspace === 'operate'" :rooms="rooms" :selected-room-id="selectedRoomId"
            :current-user="currentUser" :hub-state="hubState" :last-hub-event-at="lastHubEventAt" :receipts="receipts"
            :schedules="schedules" :now="currentDateTime" :traffic-entries="trafficEntries"
            :traffic-loading="trafficLoading" :traffic-error="trafficError" @select-room="selectedRoomId = $event"
            @send-command="sendDigitalPulse" @schedule-command="scheduleCommand" @open-settings="openSettings"
            @clear-receipts="clearReceipts" @watch-traffic="setTrafficTarget" />

          <SettingsPage v-else-if="workspace === 'settings'" :rooms="rooms" :branding="branding" :theme="theme"
            :density="density" :motion="motion" :section="settingsSection" :current-user="currentUser"
            :focus-room-id="settingsFocusRoomId" :schedules="schedules" :manual-tasks="manualTasks"
            :selected-room-id="selectedRoomId" :automation-target="automationTarget" :now="currentDateTime"
            @rooms-changed="handleRoomsChanged" @branding-saved="handleBrandingSaved"
            @theme-changed="handleThemeChanged" @density-changed="density = $event" @motion-changed="motion = $event"
            @notify="handleSettingsNotify" @automation-changed="handleAutomationChanged"
            @manual-tasks-changed="handleManualTasksChanged" @section-changed="handleSettingsSection"
            @config-imported="handleConfigImported" />

          <LogsPage v-else-if="workspace === 'audit'" />
        </Transition>
      </div>
    </section>

    <footer class="statusbar" aria-label="系统状态">
      <span class="statusbar-item" :class="`is-${hubStateTone}`">
        <UiIcon name="connection" :size="11" />
        {{ hubStateLabel }}
      </span>
      <span class="statusbar-item">在线中控</span>
      <span class="mono">{{ onlineRoomCount }}/{{ configuredRoomCount }}</span>
      <span class="statusbar-item statusbar-optional">最近实时事件</span>
      <span class="mono">{{ lastHubEventLabel }}</span>
      <span class="statusbar-spacer"></span>
      <span class="statusbar-item">{{ currentUser?.username ?? '未登录' }}</span>
      <span class="statusbar-item">{{ branding.displayName }}</span>
      <span class="statusbar-item">Web v{{ webVersion }} / API v{{ apiVersion }}</span>
    </footer>
  </div>

  <ToastHost />

  <ConfirmHost :confirmation="confirmation" @resolve="resolveConfirmation" />
</template>
