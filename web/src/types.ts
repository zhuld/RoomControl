// 前端视图状态、API 数据结构和配置选项的共享类型定义。
import type { components } from './api-types'

type Schemas = components['schemas']

// openapi-typescript 会把整数标记为 integer | string；界面始终按数字处理，这里收紧。
export type AuditLog =
  Omit<Schemas['AuditLogEntryResponse'], 'statusCode'> & { statusCode: number }

export type AuditLogPage =
  Omit<Schemas['AuditLogPageResponse'], 'items' | 'total' | 'limit' | 'offset'> & {
    items: AuditLog[]
    total: number
    limit: number
    offset: number
  }

export type AuditLogCounts =
  Omit<Schemas['AuditLogCountsResponse'], 'total' | 'categories'> & {
    total: number
    categories: (Omit<Schemas['AuditLogCategoryCountResponse'], 'count'> & { count: number })[]
  }

export type ScheduleKind = (typeof scheduleKinds)[number]['value']
// 工作区按操作员任务流划分，而不是按页面划分。
export type Workspace = (typeof workspaces)[number]['value']
export type Density = (typeof densityOptions)[number]['value']
export type FeedbackTone = 'success' | 'warning' | 'danger' | 'info' | 'neutral'
export type MediaMtxState = 'unknown' | 'available' | 'unavailable'
// 角色取值由 userRoles 单一定义推导，避免类型与选项两处维护。
export type UserRole = (typeof userRoles)[number]['value']
export type SettingsSection = (typeof settingsSections)[number]['value']

// 从操作台或总览跳转定时任务时携带的上下文，token 用于重复触发同一目标。
export interface AutomationTarget {
  token: number
  roomId?: string
  joinId?: string
  scheduleId?: string
}

export type ReceiptStatus = (typeof receiptStatuses)[number]['value']

// 命令回执是当前浏览器会话内可追踪的操作记录，与后端审计日志互补。
export interface CommandReceipt {
  id: string
  at: string
  roomId: string
  roomName: string
  joinId: string
  joinName: string
  status: ReceiptStatus
  message: string | null
}

export interface User {
  id: string
  username: string
  role: UserRole
  roleDisplayName: string
  isActive: boolean
  createdAt: string
}

export interface CurrentUser {
  username: string
  role: UserRole
}

export interface AuditLogDayCount {
  date: string
  count: number
}

// 角色的唯一定义来源：新增或调整角色只需修改这里。
export const userRoles = [
  {
    value: 'admin',
    label: '管理员',
    description: '拥有全部权限，可管理用户、站点配置与教室中控。',
  },
  {
    value: 'operator',
    label: '操作员',
    description: '仅可查看状态并发送控制指令，不可进入配置页管理用户。',
  },
  {
    value: 'viewer',
    label: '观看员',
    description: '仅可查看教室状态与中控在线情况，不可发送指令或修改配置。',
  },
] as const

// 用户权限定义：使用数组形式，每个角色对应可访问的工作区列表
// operate: 教室操作权限
// audit: 查看操作记录权限
// settings: 站点配置权限（包含子权限：branding, locations, rooms, controllers, automation, manual-tasks, users, appearance）
// overview: 系统总览权限（所有用户均可访问）
// settings 还需该角色在 settingsSubPermissions 中至少有一个可访问步骤，否则入口不显示。
export const userPermissions: Record<UserRole, Workspace[]> = {
  admin: ['operate', 'recordings', 'audit', 'settings', 'overview'],
  operator: ['operate', 'recordings', 'audit', 'settings', 'overview'],
  viewer: ['settings', 'overview'],
}

// 配置步骤的唯一定义来源：数组顺序即侧栏顺序，新增或调整步骤只需修改这里。
export const settingsSections = [
  {
    value: 'branding',
    eyebrow: '站点设置',
    title: '站点设置',
    icon: 'globe',
    description: '维护站点信息、日志设置及配置导入导出。',
  },
  {
    value: 'locations',
    eyebrow: '教室层级',
    title: '楼栋与楼层',
    icon: 'building',
    description: '先定义楼栋与楼层，教室只能从已配置项中选择；重命名会同步更新已有教室。',
  },
  {
    value: 'rooms',
    eyebrow: '教室',
    title: '教室管理',
    icon: 'room',
    description: '维护教室名称与所在位置。定时任务按服务器本地时间执行。',
  },
  {
    value: 'controllers',
    eyebrow: '教室设备',
    title: '教室设备',
    icon: 'connection',
    description: '为教室接入中控并配置数字 Join 映射；保存后后台会自动重连并同步状态。',
  },
  {
    value: 'automation',
    eyebrow: '定时任务',
    title: '定时任务',
    icon: 'automation',
    description: '一次任务可覆盖多间教室的同名控制点，也可随时修改时间、范围与目标。',
  },
  {
    value: 'manual-tasks',
    eyebrow: '手动任务',
    title: '手动任务',
    icon: 'play',
    description: '把多间教室的同名控制点聚合为一个按钮，显示在系统总览，点击即批量下发；拖动任务名称可调整总览按钮顺序。',
  },
  {
    value: 'users',
    eyebrow: '用户与权限',
    title: '用户与权限',
    icon: 'users',
    description: '管理员可管理配置与账号，操作员可下发指令，观看员仅可查看状态。',
  },
  {
    value: 'appearance',
    eyebrow: '显示偏好',
    title: '外观与显示',
    icon: 'palette',
    description: '调整主题、显示密度与界面偏好；自动保存到当前账号，管理员、操作员和观看员均可修改。',
  },
] as const

// Settings 的子权限定义：决定 settings 页面中哪个步骤是可见的
export const settingsSubPermissions: Record<UserRole, SettingsSection[]> = {
  admin: settingsSections.map((section) => section.value),
  operator: ['automation', 'manual-tasks', 'appearance'],
  viewer: [],
}
export const settingsSectionMeta = Object.fromEntries(
  settingsSections.map((section) => [section.value, section] as const),
) as Record<SettingsSection, (typeof settingsSections)[number]>

// 工作区的唯一定义来源：数组顺序即侧栏顺序。
export interface WorkspaceDefinition {
  readonly value: string
  readonly label: string
  readonly icon: string
}

export const workspaces = [
  { value: 'overview', label: '系统总览', icon: 'overview' },
  { value: 'operate', label: '教室操作', icon: 'operate' },
  { value: 'settings', label: '系统配置', icon: 'settings' },
  { value: 'recordings', label: '视频录像', icon: 'video' },
  { value: 'audit', label: '操作记录', icon: 'audit' },
] as const satisfies readonly WorkspaceDefinition[]

export const workspaceMeta = Object.fromEntries(
  workspaces.map((item) => [item.value, item] as const),
) as Record<Workspace, WorkspaceDefinition>

// 重复方式的唯一定义来源。
export const scheduleKinds = [
  { value: 'Weekly', label: '每周重复' },
  { value: 'Once', label: '一次性' },
] as const

// 显示密度的唯一定义来源。
export const densityOptions = [
  { value: 'comfortable', label: '标准' },
  { value: 'compact', label: '紧凑' },
] as const

// 总览教室列表显示方式的唯一定义来源。
export const overviewRoomViews = [
  { value: 'grid', label: '网格', icon: 'grid' },
  { value: 'list', label: '列表', icon: 'list' },
] as const

export type OverviewRoomView = (typeof overviewRoomViews)[number]['value']

// 界面动效的唯一定义来源：默认跟随系统，也可以按站点显式覆盖。
export const motionOptions = [
  { value: 'auto', label: '跟随系统' },
  { value: 'on', label: '始终播放' },
  { value: 'off', label: '关闭动效' },
] as const

export type MotionPreference = (typeof motionOptions)[number]['value']

// 未知或缺失的动效偏好回退到始终播放。
function isMotionPreference(value: string | null): value is MotionPreference {
  return value !== null && motionOptions.some((option) => option.value === value)
}

export function resolveMotionPreference(value: string | null): MotionPreference {
  return isMotionPreference(value) ? value : 'on'
}

// 命令回执状态的唯一定义来源：文案与色调都在这里维护。
export const receiptStatuses = [
  { value: 'sending', label: '发送中', tone: 'info' },
  { value: 'sent', label: '已发送', tone: 'success' },
  { value: 'failed', label: '发送失败', tone: 'danger' },
] as const satisfies readonly { value: string; label: string; tone: FeedbackTone }[]

// 主题的唯一定义来源：新增或调整主题只需修改这里。
// 每个主题包含评分，用于主题配色评分排名
// 移除低分主题（score <= 2），保留评分前3名的主题
export const themeOptions = [
  { value: 'pine', label: '天际青', swatch: 'var(--swatch-pine)', score: 5 },
  { value: 'ocean', label: '紫藤梦', swatch: 'var(--swatch-ocean)', score: 5 },
  { value: 'midnight', label: '星夜蓝', swatch: 'var(--swatch-midnight)', score: 5 },
  { value: 'sand', label: '暖阳沙', swatch: 'var(--swatch-sand)', score: 4 },
  { value: 'iris', label: '深海蓝', swatch: 'var(--swatch-iris)', score: 4 },
  { value: 'graphite', label: '幽墨石', swatch: 'var(--swatch-graphite)', score: 4 },

] as const

export type ThemeName = (typeof themeOptions)[number]['value']

// 未知或缺失的主题名回退到默认主题。
function isThemeName(value: string | null): value is ThemeName {
  return value !== null && themeOptions.some((option) => option.value === value)
}

export function resolveThemeName(value: string | null): ThemeName {
  return isThemeName(value) ? value : 'pine'
}

export interface JoinSnapshot {
  digitalValue: boolean
  lastReportedAtUtc: string | null
}

export interface JoinMapping {
  id: string
  name: string
  sendJoinNumber: number
  stateJoinNumber: number
  enableJoinNumber: number
  stateSnapshot: JoinSnapshot
  enableSnapshot: JoinSnapshot | null
  showConfirmationPopup: boolean
  version: number
}

export interface ControllerInfo {
  id: string
  name: string
  adapterType: string
  host: string
  port: number
  ipid: number
  enabled: boolean
  isOnline: boolean
  lastError: string | null
  joins: JoinMapping[]
}

// 管理员通讯监视看到的记录；direction 与后端一致，in 为设备上报，out 为服务端下发，event 为连接生命周期事件。
export interface ControllerTrafficEntry {
  controllerId: string
  sequence: number
  timestampUtc: string
  direction: 'in' | 'out' | 'event'
  summary: string
  hex: string
}

// RTSP 摄像头的连接参数；接口不返回密码，画面由 MediaMTX 以 WebRTC 提供。
export interface RoomCamera {
  cameraRtspUrl: string
  cameraUsername: string
  cameraWebRtcUrl: string
}

export type CameraRecordingSegment =
  Omit<Schemas['CameraRecordingSegmentResponse'], 'sizeBytes'> & { sizeBytes: number }

export type TrashedRecordingSegment =
  Omit<Schemas['TrashedRecordingSegmentResponse'], 'sizeBytes'> & { sizeBytes: number }

export type CameraRecording =
  Omit<Schemas['CameraRecordingResponse'], 'sizeBytes' | 'segments'> & {
    sizeBytes: number
    segments: CameraRecordingSegment[]
  }

export interface CameraRecordingStatus {
  isRecording: boolean
  activeRecordingId: string | null
  startedAtUtc: string | null
  items: CameraRecording[]
}

export type CameraRecordingListItem =
  Omit<Schemas['CameraRecordingListItemResponse'], 'recording'> & { recording: CameraRecording }

export interface Room {
  id: string
  name: string
  building: string
  buildingSortOrder: number
  floor: string
  version: number
  // 旧数据或测试夹具可能不带实时版本字段；缺失时客户端按首次事件初始化。
  stateEpoch?: string
  stateVersion?: number
  camera: RoomCamera | null
  controller: ControllerInfo | null
}

// 单房间状态快照；epoch 变化或事件版本跳号时用于补齐实时推送。
export interface RoomStateSnapshot {
  roomId: string
  epoch: string
  version: number
  controller: {
    id: string
    isOnline: boolean
    lastError: string | null
    updatedAtUtc: string
    joins: JoinMapping[]
  } | null
}

export interface Schedule {
  id: string
  groupId: string | null
  joinMappingId: string | null
  roomId: string | null
  name: string
  kind: ScheduleKind
  enabled: boolean
  roomName: string
  joinName: string
  runAtUtc: string | null
  weekdayMask: number
  localTime: string
  nextRunAtUtc: string | null
  joinMapping: Pick<JoinMapping, 'id' | 'name'> | null
}

export interface ScheduleExecution {
  id: string
  scheduleId: string
  scheduledAtUtc: string
  completedAtUtc: string | null
  status: string
  error: string | null
}

export interface ManualTaskTarget {
  id: string
  joinMappingId: string | null
  roomId: string | null
  roomName: string
  joinName: string
  controllerId: string | null
  isOnline: boolean
}

export interface ManualTask {
  id: string
  name: string
  joinName: string
  confirmBeforeRun: boolean
  sortOrder: number
  version: number
  targets: ManualTaskTarget[]
}

export interface ManualTaskRunTargetResult {
  targetId: string
  roomName: string
  joinName: string
  status: string
  error: string | null
}

export interface ManualTaskRunResult {
  runId: string
  taskName: string
  startedAtUtc: string
  completedAtUtc: string
  succeededCount: number
  failedCount: number
  targets: ManualTaskRunTargetResult[]
}

export interface ManualTaskExecution {
  id: string
  manualTaskId: string
  startedAtUtc: string
  completedAtUtc: string | null
  succeededCount: number
  failedCount: number
  status: string
  error: string | null
}

export interface Branding {
  displayName: string
  subtitle: string
  logoDataUrl: string | null
  /** 站点时区 ID；任务时间按此时区解释。 */
  timeZoneId?: string
}

export interface FloorOption {
  id: string
  name: string
}

export interface BuildingOption {
  id: string
  name: string
  sortOrder: number
  floors: FloorOption[]
}

export interface ControllerTypeOption {
  key: string
  displayName: string
  description: string
  defaultHost: string
  defaultPort: number
  defaultIpid: number
}

/** 与后端 Limits 对应的前端校验上限，避免各表单各写一份。 */
export const MAX_AUTO_FLOORS = 100
export const MIN_JOIN_NUMBER = 1
export const MAX_JOIN_NUMBER = 32768
export const MAX_LOGO_BYTES = 200 * 1024
export const MAX_LOG_RETENTION_DAYS = 3650
export const DEFAULT_LOG_RETENTION_DAYS = 60
export const MAX_NAME_LENGTH = 120
export const MAX_LOCATION_NAME_LENGTH = 60
export const MAX_HOST_LENGTH = 255
export const MAX_DISPLAY_NAME_LENGTH = 60
export const MAX_SUBTITLE_LENGTH = 80
export const MAX_USERNAME_LENGTH = 60
export const MIN_PASSWORD_LENGTH = 8
export const MIN_ADMIN_PASSWORD_LENGTH = 12
export const MAX_PASSWORD_LENGTH = 128
export const MAX_CAMERA_USERNAME_LENGTH = 120
export const MAX_CAMERA_PASSWORD_LENGTH = 200
export const MAX_CAMERA_RTSP_URL_LENGTH = 2048

export const defaultBranding: Branding = {
  displayName: 'RoomControl',
  subtitle: '教室中控平台',
  logoDataUrl: null,
  timeZoneId: '',
}
