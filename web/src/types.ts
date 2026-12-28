// 前端视图状态、API 数据结构和配置选项的共享类型定义。
import type { components } from './api-types'

// Schemas 类型：限定Schemas可用的数据形状或取值。
type Schemas = components['schemas']

// openapi-typescript 会把整数标记为 integer | string；界面始终按数字处理，这里收紧。
export type AuditLog =
  Omit<Schemas['AuditLogEntryResponse'], 'statusCode'> & { statusCode: number }

// AuditLogPage 类型：限定Audit Log Page可用的数据形状或取值。
export type AuditLogPage =
  Omit<Schemas['AuditLogPageResponse'], 'items' | 'total' | 'limit' | 'offset'> & {
    // items 字段：存放供界面展示或处理的集合。
    items: AuditLog[]
    // total 字段：存放筛选或汇总后的数量。
    total: number
    // limit 字段：存放limit对应的状态、配置或业务数据。
    limit: number
    // offset 字段：存放offset对应的状态、配置或业务数据。
    offset: number
  }

// AuditLogCounts 类型：限定Audit Log Counts可用的数据形状或取值。
export type AuditLogCounts =
  Omit<Schemas['AuditLogCountsResponse'], 'total' | 'categories'> & {
    // total 字段：存放筛选或汇总后的数量。
    total: number
    // categories 字段：存放categories对应的状态、配置或业务数据。
    categories: (Omit<Schemas['AuditLogCategoryCountResponse'], 'count'> & { count: number })[]
  }

// ScheduleKind 类型：限定Schedule Kind可用的数据形状或取值。
export type ScheduleKind = (typeof scheduleKinds)[number]['value']
// 工作区按操作员任务流划分，而不是按页面划分。
export type Workspace = (typeof workspaces)[number]['value']
// Density 类型：限定Density可用的数据形状或取值。
export type Density = (typeof densityOptions)[number]['value']
// FeedbackTone 类型：限定Feedback Tone可用的数据形状或取值。
export type FeedbackTone = 'success' | 'warning' | 'danger' | 'info' | 'neutral'
// MediaMtxState 类型：限定Media Mtx State可用的数据形状或取值。
export type MediaMtxState = 'unknown' | 'available' | 'unavailable'
// 角色取值由 userRoles 单一定义推导，避免类型与选项两处维护。
export type UserRole = (typeof userRoles)[number]['value']
// SettingsSection 类型：限定Settings Section可用的数据形状或取值。
export type SettingsSection = (typeof settingsSections)[number]['value']

// SystemServiceStatus 接口：约束独立或进程内服务模块的状态、模式与版本。
export interface SystemServiceStatus {
  // mode 字段：InProcess 表示随 API 进程运行，Remote 表示独立进程。
  mode: string
  // status 字段：ok 表示可用，unavailable 表示不可用。
  status: string
  // version 字段：服务版本号；不可用时为 null。
  version: string | null
  // uptimeSeconds 字段：服务进程运行时长；不可用时为 null。
  uptimeSeconds: number | null
  // detail 字段：不可用时的补充说明。
  detail: string | null
}

// SystemDatabaseStatus 接口：约束数据库连通性与文件所在磁盘空间。
export interface SystemDatabaseStatus {
  // status 字段：ok 表示可用，unavailable 表示不可用。
  status: string
  // sizeBytes 字段：数据库文件大小；不可用或内存库为 null。
  sizeBytes: number | null
  // freeDiskBytes 字段：数据库文件所在磁盘剩余空间；无法判断时为 null。
  freeDiskBytes: number | null
}

// SystemStatus 接口：约束设置页状态子页面展示的服务模块状态与版本。
export interface SystemStatus {
  // api 字段：API 进程版本、运行时长与日志目录。
  api: { version: string; uptimeSeconds: number; logDirectory: string }
  // database 字段：核心数据库连通性与文件所在磁盘空间。
  database: SystemDatabaseStatus
  // mediaDatabase 字段：媒体数据库连通性与文件所在磁盘空间。
  mediaDatabase: SystemDatabaseStatus
  // media 字段：媒体服务状态。
  media: SystemServiceStatus
  // controllerGateway 字段：CIP 网关状态。
  controllerGateway: SystemServiceStatus
  // mediaMtx 字段：MediaMTX 控制接口的可用性、版本与是否由本服务托管。
  mediaMtx: { status: MediaMtxState; version: string | null; managed: boolean }
  // controllers 字段：中控在线数量；数据库不可用时为 null。
  controllers: { online: number | null; total: number | null }
}

// 从操作台或总览跳转定时任务时携带的上下文，token 用于重复触发同一目标。
export interface AutomationTarget {
  // token 字段：存放token对应的状态、配置或业务数据。
  token: number
  // roomId 字段：存放关联对象的唯一标识。
  roomId?: string
  // joinId 字段：存放关联对象的唯一标识。
  joinId?: string
  // scheduleId 字段：存放关联对象的唯一标识。
  scheduleId?: string
}

// ReceiptStatus 类型：限定Receipt Status可用的数据形状或取值。
export type ReceiptStatus = (typeof receiptStatuses)[number]['value']

// 命令回执是当前浏览器会话内可追踪的操作记录，与后端审计日志互补。
export interface CommandReceipt {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // at 字段：存放相关事件或状态的时间。
  at: string
  // roomId 字段：存放关联对象的唯一标识。
  roomId: string
  // roomName 字段：存放room Name对应的状态、配置或业务数据。
  roomName: string
  // joinId 字段：存放关联对象的唯一标识。
  joinId: string
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: string
  // status 字段：存放status对应的状态、配置或业务数据。
  status: ReceiptStatus
  // message 字段：存放操作失败信息或提示文本。
  message: string | null
}

// User 接口：约束User所需的数据结构及字段类型。
export interface User {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // username 字段：存放username对应的状态、配置或业务数据。
  username: string
  // role 字段：存放role对应的状态、配置或业务数据。
  role: UserRole
  // roleDisplayName 字段：存放role Display Name对应的状态、配置或业务数据。
  roleDisplayName: string
  // isActive 字段：表示对应条件是否成立或功能是否启用。
  isActive: boolean
  // createdAt 字段：存放相关事件或状态的时间。
  createdAt: string
}

// CurrentUser 接口：约束Current User所需的数据结构及字段类型。
export interface CurrentUser {
  // username 字段：存放username对应的状态、配置或业务数据。
  username: string
  // role 字段：存放role对应的状态、配置或业务数据。
  role: UserRole
}

// AuditLogDayCount 接口：约束Audit Log Day Count所需的数据结构及字段类型。
export interface AuditLogDayCount {
  // date 字段：存放相关事件或状态的时间。
  date: string
  // count 字段：存放筛选或汇总后的数量。
  count: number
}

// 角色的唯一定义来源：新增或调整角色只需修改这里。
export const userRoles = [
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'admin',
    // label 字段：存放label对应的状态、配置或业务数据。
    label: '管理员',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '拥有全部权限，可管理用户、站点配置与教室中控。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'operator',
    // label 字段：存放label对应的状态、配置或业务数据。
    label: '操作员',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '仅可查看状态并发送控制指令，不可进入配置页管理用户。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'viewer',
    // label 字段：存放label对应的状态、配置或业务数据。
    label: '观看员',
    // description 字段：存放description对应的状态、配置或业务数据。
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
  // admin 字段：存放admin对应的状态、配置或业务数据。
  admin: ['operate', 'recordings', 'audit', 'settings', 'overview'],
  // operator 字段：存放operator对应的状态、配置或业务数据。
  operator: ['operate', 'recordings', 'audit', 'settings', 'overview'],
  // viewer 字段：存放viewer对应的状态、配置或业务数据。
  viewer: ['settings', 'overview'],
}

// 配置步骤的唯一定义来源：数组顺序即侧栏顺序，新增或调整步骤只需修改这里。
export const settingsSections = [
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'branding',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '站点设置',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '站点设置',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'globe',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '维护站点信息、日志设置及配置导入导出。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'locations',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '教室层级',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '楼栋与楼层',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'building',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '先定义楼栋与楼层，教室只能从已配置项中选择；重命名会同步更新已有教室。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'rooms',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '教室',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '教室管理',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'room',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '维护教室名称与所在位置。定时任务按服务器本地时间执行。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'controllers',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '教室设备',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '教室设备',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'connection',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '为教室接入中控并配置数字 Join 映射；保存后后台会自动重连并同步状态。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'automation',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '定时任务',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '定时任务',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'automation',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '一次任务可覆盖多间教室的同名控制点，也可随时修改时间、范围与目标。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'manual-tasks',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '手动任务',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '手动任务',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'play',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '把多间教室的同名控制点聚合为一个按钮，显示在系统总览，点击即批量下发；拖动任务名称可调整总览按钮顺序。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'users',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '用户与权限',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '用户与权限',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'users',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '管理员可管理配置与账号，操作员可下发指令，观看员仅可查看状态。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'appearance',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '显示偏好',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '外观与显示',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'palette',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '调整主题、显示密度与界面偏好；自动保存到当前账号，管理员、操作员和观看员均可修改。',
  },
  {
    // value 字段：存放value对应的状态、配置或业务数据。
    value: 'status',
    // eyebrow 字段：存放eyebrow对应的状态、配置或业务数据。
    eyebrow: '运行状态',
    // title 字段：存放title对应的状态、配置或业务数据。
    title: '服务状态',
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: 'activity',
    // description 字段：存放description对应的状态、配置或业务数据。
    description: '查看 Web、API、数据库、媒体服务、CIP 网关与 MediaMTX 的运行状态和版本号。',
  },
] as const

// Settings 的子权限定义：决定 settings 页面中哪个步骤是可见的
export const settingsSubPermissions: Record<UserRole, SettingsSection[]> = {
  // admin 字段：存放admin对应的状态、配置或业务数据。
  admin: settingsSections.map((section) => section.value),
  // operator 字段：存放operator对应的状态、配置或业务数据。
  operator: ['automation', 'manual-tasks', 'appearance'],
  // viewer 字段：存放viewer对应的状态、配置或业务数据。
  viewer: [],
}
// settingsSectionMeta 常量：保存当前选中项或应用状态。
export const settingsSectionMeta = Object.fromEntries(
  settingsSections.map((section) => [section.value, section] as const),
) as Record<SettingsSection, (typeof settingsSections)[number]>

// 工作区的唯一定义来源：数组顺序即侧栏顺序。
export interface WorkspaceDefinition {
  // value 字段：存放value对应的状态、配置或业务数据。
  readonly value: string
  // label 字段：存放label对应的状态、配置或业务数据。
  readonly label: string
  // icon 字段：存放icon对应的状态、配置或业务数据。
  readonly icon: string
}

// workspaces 常量：保存当前选中项或应用状态。
export const workspaces = [
  { value: 'overview', label: '系统总览', icon: 'overview' },
  { value: 'operate', label: '教室操作', icon: 'operate' },
  { value: 'settings', label: '系统配置', icon: 'settings' },
  { value: 'recordings', label: '视频录像', icon: 'video' },
  { value: 'audit', label: '操作记录', icon: 'audit' },
] as const satisfies readonly WorkspaceDefinition[]

// workspaceMeta 常量：保存当前选中项或应用状态。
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

// OverviewRoomView 类型：限定Overview Room View可用的数据形状或取值。
export type OverviewRoomView = (typeof overviewRoomViews)[number]['value']

// 界面动效的唯一定义来源：默认跟随系统，也可以按站点显式覆盖。
export const motionOptions = [
  { value: 'auto', label: '跟随系统' },
  { value: 'on', label: '始终播放' },
  { value: 'off', label: '关闭动效' },
] as const

// MotionPreference 类型：限定Motion Preference可用的数据形状或取值。
export type MotionPreference = (typeof motionOptions)[number]['value']

// 未知或缺失的动效偏好回退到始终播放。
function isMotionPreference(value: string | null): value is MotionPreference {
  return value !== null && motionOptions.some((option) => option.value === value)
}

// resolveMotionPreference：处理与resolve Motion Preference相关的输入并更新或返回调用方所需状态。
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

// ThemeName 类型：限定Theme Name可用的数据形状或取值。
export type ThemeName = (typeof themeOptions)[number]['value']

// 未知或缺失的主题名回退到默认主题。
function isThemeName(value: string | null): value is ThemeName {
  return value !== null && themeOptions.some((option) => option.value === value)
}

// resolveThemeName：处理与resolve Theme Name相关的输入并更新或返回调用方所需状态。
export function resolveThemeName(value: string | null): ThemeName {
  return isThemeName(value) ? value : 'pine'
}

// JoinSnapshot 接口：约束Join Snapshot所需的数据结构及字段类型。
export interface JoinSnapshot {
  // digitalValue 字段：存放digital Value对应的状态、配置或业务数据。
  digitalValue: boolean
  // lastReportedAtUtc 字段：存放last Reported At Utc对应的状态、配置或业务数据。
  lastReportedAtUtc: string | null
}

// JoinMapping 接口：约束Join Mapping所需的数据结构及字段类型。
export interface JoinMapping {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
  // sendJoinNumber 字段：存放send Join Number对应的状态、配置或业务数据。
  sendJoinNumber: number
  // stateJoinNumber 字段：存放state Join Number对应的状态、配置或业务数据。
  stateJoinNumber: number
  // enableJoinNumber 字段：存放enable Join Number对应的状态、配置或业务数据。
  enableJoinNumber: number
  // stateSnapshot 字段：存放state Snapshot对应的状态、配置或业务数据。
  stateSnapshot: JoinSnapshot
  // enableSnapshot 字段：存放enable Snapshot对应的状态、配置或业务数据。
  enableSnapshot: JoinSnapshot | null
  // showConfirmationPopup 字段：存放show Confirmation Popup对应的状态、配置或业务数据。
  showConfirmationPopup: boolean
  // version 字段：存放version对应的状态、配置或业务数据。
  version: number
}

// ControllerInfo 接口：约束Controller Info所需的数据结构及字段类型。
export interface ControllerInfo {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
  // adapterType 字段：存放adapter Type对应的状态、配置或业务数据。
  adapterType: string
  // host 字段：存放host对应的状态、配置或业务数据。
  host: string
  // port 字段：存放port对应的状态、配置或业务数据。
  port: number
  // ipid 字段：存放关联对象的唯一标识。
  ipid: number
  // enabled 字段：表示对应条件是否成立或功能是否启用。
  enabled: boolean
  // isOnline 字段：表示对应条件是否成立或功能是否启用。
  isOnline: boolean
  // lastError 字段：存放操作失败信息或提示文本。
  lastError: string | null
  // joins 字段：存放joins对应的状态、配置或业务数据。
  joins: JoinMapping[]
}

// 管理员通讯监视看到的记录；direction 与后端一致，in 为设备上报，out 为服务端下发，event 为连接生命周期事件。
export interface ControllerTrafficEntry {
  // controllerId 字段：存放关联对象的唯一标识。
  controllerId: string
  // sequence 字段：存放sequence对应的状态、配置或业务数据。
  sequence: number
  // timestampUtc 字段：存放timestamp Utc对应的状态、配置或业务数据。
  timestampUtc: string
  // direction 字段：存放direction对应的状态、配置或业务数据。
  direction: 'in' | 'out' | 'event'
  // summary 字段：存放summary对应的状态、配置或业务数据。
  summary: string
  // hex 字段：存放hex对应的状态、配置或业务数据。
  hex: string
}

// RTSP 摄像头的连接参数；接口不返回密码，画面由 MediaMTX 以 WebRTC 提供。
export interface RoomCamera {
  // cameraRtspUrl 字段：存放camera Rtsp Url对应的状态、配置或业务数据。
  cameraRtspUrl: string
  // cameraUsername 字段：存放camera Username对应的状态、配置或业务数据。
  cameraUsername: string
  // cameraWebRtcUrl 字段：存放camera Web Rtc Url对应的状态、配置或业务数据。
  cameraWebRtcUrl: string
}

// CameraRecordingSegment 类型：限定Camera Recording Segment可用的数据形状或取值。
export type CameraRecordingSegment =
  Omit<Schemas['CameraRecordingSegmentResponse'], 'sizeBytes'> & { sizeBytes: number }

// TrashedRecordingSegment 类型：限定Trashed Recording Segment可用的数据形状或取值。
export type TrashedRecordingSegment =
  Omit<Schemas['TrashedRecordingSegmentResponse'], 'sizeBytes'> & { sizeBytes: number }

// CameraRecording 类型：限定Camera Recording可用的数据形状或取值。
export type CameraRecording =
  Omit<Schemas['CameraRecordingResponse'], 'sizeBytes' | 'segments'> & {
    // sizeBytes 字段：存放size Bytes对应的状态、配置或业务数据。
    sizeBytes: number
    // segments 字段：存放segments对应的状态、配置或业务数据。
    segments: CameraRecordingSegment[]
  }

// CameraRecordingStatus 接口：约束Camera Recording Status所需的数据结构及字段类型。
export interface CameraRecordingStatus {
  // isRecording 字段：表示对应条件是否成立或功能是否启用。
  isRecording: boolean
  // activeRecordingId 字段：表示对应条件是否成立或功能是否启用。
  activeRecordingId: string | null
  // startedAtUtc 字段：存放started At Utc对应的状态、配置或业务数据。
  startedAtUtc: string | null
  // items 字段：存放供界面展示或处理的集合。
  items: CameraRecording[]
}

// CameraRecordingListItem 类型：限定Camera Recording List Item可用的数据形状或取值。
export type CameraRecordingListItem =
  Omit<Schemas['CameraRecordingListItemResponse'], 'recording'> & { recording: CameraRecording }

// Room 接口：约束Room所需的数据结构及字段类型。
export interface Room {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
  // building 字段：存放building对应的状态、配置或业务数据。
  building: string
  // buildingSortOrder 字段：存放building Sort Order对应的状态、配置或业务数据。
  buildingSortOrder: number
  // floor 字段：存放floor对应的状态、配置或业务数据。
  floor: string
  // version 字段：存放version对应的状态、配置或业务数据。
  version: number
  // 旧数据或测试夹具可能不带实时版本字段；缺失时客户端按首次事件初始化。
  stateEpoch?: string
  // stateVersion 字段：存放state Version对应的状态、配置或业务数据。
  stateVersion?: number
  // camera 字段：存放camera对应的状态、配置或业务数据。
  camera: RoomCamera | null
  // controller 字段：存放controller对应的状态、配置或业务数据。
  controller: ControllerInfo | null
}

// 单房间状态快照；epoch 变化或事件版本跳号时用于补齐实时推送。
export interface RoomStateSnapshot {
  // roomId 字段：存放关联对象的唯一标识。
  roomId: string
  // epoch 字段：存放epoch对应的状态、配置或业务数据。
  epoch: string
  // version 字段：存放version对应的状态、配置或业务数据。
  version: number
  // controller 字段：存放controller对应的状态、配置或业务数据。
  controller: {
    // id 字段：存放关联对象的唯一标识。
    id: string
    // isOnline 字段：表示对应条件是否成立或功能是否启用。
    isOnline: boolean
    // lastError 字段：存放操作失败信息或提示文本。
    lastError: string | null
    // updatedAtUtc 字段：存放updated At Utc对应的状态、配置或业务数据。
    updatedAtUtc: string
    // joins 字段：存放joins对应的状态、配置或业务数据。
    joins: JoinMapping[]
  } | null
}

// Schedule 接口：约束Schedule所需的数据结构及字段类型。
export interface Schedule {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // groupId 字段：存放关联对象的唯一标识。
  groupId: string | null
  // joinMappingId 字段：存放关联对象的唯一标识。
  joinMappingId: string | null
  // roomId 字段：存放关联对象的唯一标识。
  roomId: string | null
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
  // kind 字段：存放kind对应的状态、配置或业务数据。
  kind: ScheduleKind
  // enabled 字段：表示对应条件是否成立或功能是否启用。
  enabled: boolean
  // roomName 字段：存放room Name对应的状态、配置或业务数据。
  roomName: string
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: string
  // runAtUtc 字段：存放run At Utc对应的状态、配置或业务数据。
  runAtUtc: string | null
  // weekdayMask 字段：存放weekday Mask对应的状态、配置或业务数据。
  weekdayMask: number
  // localTime 字段：存放相关事件或状态的时间。
  localTime: string
  // nextRunAtUtc 字段：存放next Run At Utc对应的状态、配置或业务数据。
  nextRunAtUtc: string | null
  // joinMapping 字段：存放join Mapping对应的状态、配置或业务数据。
  joinMapping: Pick<JoinMapping, 'id' | 'name'> | null
}

// ScheduleExecution 接口：约束Schedule Execution所需的数据结构及字段类型。
export interface ScheduleExecution {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // scheduleId 字段：存放关联对象的唯一标识。
  scheduleId: string
  // scheduledAtUtc 字段：存放scheduled At Utc对应的状态、配置或业务数据。
  scheduledAtUtc: string
  // completedAtUtc 字段：存放completed At Utc对应的状态、配置或业务数据。
  completedAtUtc: string | null
  // status 字段：存放status对应的状态、配置或业务数据。
  status: string
  // error 字段：存放操作失败信息或提示文本。
  error: string | null
}

// ManualTaskTarget 接口：约束Manual Task Target所需的数据结构及字段类型。
export interface ManualTaskTarget {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // joinMappingId 字段：存放关联对象的唯一标识。
  joinMappingId: string | null
  // roomId 字段：存放关联对象的唯一标识。
  roomId: string | null
  // roomName 字段：存放room Name对应的状态、配置或业务数据。
  roomName: string
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: string
  // controllerId 字段：存放关联对象的唯一标识。
  controllerId: string | null
  // isOnline 字段：表示对应条件是否成立或功能是否启用。
  isOnline: boolean
}

// ManualTask 接口：约束Manual Task所需的数据结构及字段类型。
export interface ManualTask {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: string
  // confirmBeforeRun 字段：存放confirm Before Run对应的状态、配置或业务数据。
  confirmBeforeRun: boolean
  // sortOrder 字段：存放sort Order对应的状态、配置或业务数据。
  sortOrder: number
  // version 字段：存放version对应的状态、配置或业务数据。
  version: number
  // targets 字段：存放targets对应的状态、配置或业务数据。
  targets: ManualTaskTarget[]
}

// ManualTaskRunTargetResult 接口：约束Manual Task Run Target Result所需的数据结构及字段类型。
export interface ManualTaskRunTargetResult {
  // targetId 字段：存放关联对象的唯一标识。
  targetId: string
  // roomName 字段：存放room Name对应的状态、配置或业务数据。
  roomName: string
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: string
  // status 字段：存放status对应的状态、配置或业务数据。
  status: string
  // error 字段：存放操作失败信息或提示文本。
  error: string | null
}

// ManualTaskRunResult 接口：约束Manual Task Run Result所需的数据结构及字段类型。
export interface ManualTaskRunResult {
  // runId 字段：存放关联对象的唯一标识。
  runId: string
  // taskName 字段：存放task Name对应的状态、配置或业务数据。
  taskName: string
  // startedAtUtc 字段：存放started At Utc对应的状态、配置或业务数据。
  startedAtUtc: string
  // completedAtUtc 字段：存放completed At Utc对应的状态、配置或业务数据。
  completedAtUtc: string
  // succeededCount 字段：存放筛选或汇总后的数量。
  succeededCount: number
  // failedCount 字段：表示对应条件是否成立或功能是否启用。
  failedCount: number
  // targets 字段：存放targets对应的状态、配置或业务数据。
  targets: ManualTaskRunTargetResult[]
}

// ManualTaskExecution 接口：约束Manual Task Execution所需的数据结构及字段类型。
export interface ManualTaskExecution {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // manualTaskId 字段：存放关联对象的唯一标识。
  manualTaskId: string
  // startedAtUtc 字段：存放started At Utc对应的状态、配置或业务数据。
  startedAtUtc: string
  // completedAtUtc 字段：存放completed At Utc对应的状态、配置或业务数据。
  completedAtUtc: string | null
  // succeededCount 字段：存放筛选或汇总后的数量。
  succeededCount: number
  // failedCount 字段：表示对应条件是否成立或功能是否启用。
  failedCount: number
  // status 字段：存放status对应的状态、配置或业务数据。
  status: string
  // error 字段：存放操作失败信息或提示文本。
  error: string | null
}

// Branding 接口：约束Branding所需的数据结构及字段类型。
export interface Branding {
  // displayName 字段：存放display Name对应的状态、配置或业务数据。
  displayName: string
  // subtitle 字段：存放subtitle对应的状态、配置或业务数据。
  subtitle: string
  // logoDataUrl 字段：存放logo Data Url对应的状态、配置或业务数据。
  logoDataUrl: string | null
  /** 站点时区 ID；任务时间按此时区解释。 */
  timeZoneId?: string
}

// FloorOption 接口：约束Floor Option所需的数据结构及字段类型。
export interface FloorOption {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
}

// BuildingOption 接口：约束Building Option所需的数据结构及字段类型。
export interface BuildingOption {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // name 字段：存放name对应的状态、配置或业务数据。
  name: string
  // sortOrder 字段：存放sort Order对应的状态、配置或业务数据。
  sortOrder: number
  // floors 字段：存放floors对应的状态、配置或业务数据。
  floors: FloorOption[]
}

// ControllerTypeOption 接口：约束Controller Type Option所需的数据结构及字段类型。
export interface ControllerTypeOption {
  // key 字段：存放key对应的状态、配置或业务数据。
  key: string
  // displayName 字段：存放display Name对应的状态、配置或业务数据。
  displayName: string
  // description 字段：存放description对应的状态、配置或业务数据。
  description: string
  // defaultHost 字段：存放default Host对应的状态、配置或业务数据。
  defaultHost: string
  // defaultPort 字段：存放default Port对应的状态、配置或业务数据。
  defaultPort: number
  // defaultIpid 字段：存放关联对象的唯一标识。
  defaultIpid: number
}

/** 与后端 Limits 对应的前端校验上限，避免各表单各写一份。 */
export const MAX_AUTO_FLOORS = 100
// MIN_JOIN_NUMBER 常量：保存MIN JOIN NUMBER的当前状态或计算值。
export const MIN_JOIN_NUMBER = 1
// MAX_JOIN_NUMBER 常量：保存MAX JOIN NUMBER的当前状态或计算值。
export const MAX_JOIN_NUMBER = 32768
// MAX_LOGO_BYTES 常量：保存MAX LOGO BYTES的当前状态或计算值。
export const MAX_LOGO_BYTES = 200 * 1024
// MAX_LOG_RETENTION_DAYS 常量：保存MAX LOG RETENTION DAYS的当前状态或计算值。
export const MAX_LOG_RETENTION_DAYS = 3650
// DEFAULT_LOG_RETENTION_DAYS 常量：保存DEFAULT LOG RETENTION DAYS的当前状态或计算值。
export const DEFAULT_LOG_RETENTION_DAYS = 60
// MAX_NAME_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_NAME_LENGTH = 120
// MAX_LOCATION_NAME_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_LOCATION_NAME_LENGTH = 60
// MAX_HOST_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_HOST_LENGTH = 255
// MAX_DISPLAY_NAME_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_DISPLAY_NAME_LENGTH = 60
// MAX_SUBTITLE_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_SUBTITLE_LENGTH = 80
// MAX_USERNAME_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_USERNAME_LENGTH = 60
// MIN_PASSWORD_LENGTH 常量：保存筛选或汇总后的数量。
export const MIN_PASSWORD_LENGTH = 8
// MIN_ADMIN_PASSWORD_LENGTH 常量：保存筛选或汇总后的数量。
export const MIN_ADMIN_PASSWORD_LENGTH = 12
// MAX_PASSWORD_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_PASSWORD_LENGTH = 128
// MAX_CAMERA_USERNAME_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_CAMERA_USERNAME_LENGTH = 120
// MAX_CAMERA_PASSWORD_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_CAMERA_PASSWORD_LENGTH = 200
// MAX_CAMERA_RTSP_URL_LENGTH 常量：保存筛选或汇总后的数量。
export const MAX_CAMERA_RTSP_URL_LENGTH = 2048

// defaultBranding 常量：保存default Branding的当前状态或计算值。
export const defaultBranding: Branding = {
  // displayName 字段：存放display Name对应的状态、配置或业务数据。
  displayName: 'RoomControl',
  // subtitle 字段：存放subtitle对应的状态、配置或业务数据。
  subtitle: '教室中控平台',
  // logoDataUrl 字段：存放logo Data Url对应的状态、配置或业务数据。
  logoDataUrl: null,
  // timeZoneId 字段：存放关联对象的唯一标识。
  timeZoneId: '',
}
