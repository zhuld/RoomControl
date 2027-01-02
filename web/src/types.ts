// 前端视图状态、API 数据结构和配置选项的共享类型定义。
import type { components } from './api-types'

// OpenAPI 生成类型中的 components.schemas 别名。
type Schemas = components['schemas']

// openapi-typescript 会把整数标记为 integer | string；界面始终按数字处理，这里收紧。
export type AuditLog =
  Omit<Schemas['AuditLogEntryResponse'], 'statusCode'> & { statusCode: number }

// 审计日志分页结果。
export type AuditLogPage =
  Omit<Schemas['AuditLogPageResponse'], 'items' | 'total' | 'limit' | 'offset'> & {
    // 当前页日志条目。
    items: AuditLog[]
    // 符合筛选条件的日志总数。
    total: number
    // 每页条数。
    limit: number
    // 已跳过的条目数。
    offset: number
  }

// 审计日志总条数与按分类统计的条数。
export type AuditLogCounts =
  Omit<Schemas['AuditLogCountsResponse'], 'total' | 'categories'> & {
    // 日志总条数。
    total: number
    // 各分类及其日志数量。
    categories: (Omit<Schemas['AuditLogCategoryCountResponse'], 'count'> & { count: number })[]
  }

// 定时任务重复方式：按周或一次性。
export type ScheduleKind = (typeof scheduleKinds)[number]['value']
// 工作区按操作员任务流划分，而不是按页面划分。
export type Workspace = (typeof workspaces)[number]['value']
// 界面显示密度：标准或紧凑。
export type Density = (typeof densityOptions)[number]['value']
// 提示、状态标签通用的语义色调。
export type FeedbackTone = 'success' | 'warning' | 'danger' | 'info' | 'neutral'
// MediaMTX 控制接口的可用性状态。
export type MediaMtxState = 'unknown' | 'available' | 'unavailable'
// 角色取值由 userRoles 单一定义推导，避免类型与选项两处维护。
export type UserRole = (typeof userRoles)[number]['value']
// 系统配置页中的步骤标识。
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
  // realtime 字段：实时状态宿主状态。
  realtime?: SystemServiceStatus
  // scheduler 字段：定时任务宿主状态。
  scheduler?: SystemServiceStatus
  // mediaMtx 字段：MediaMTX 控制接口的可用性、版本与是否由本服务托管。
  mediaMtx: { status: MediaMtxState; version: string | null; managed: boolean }
  // controllers 字段：中控在线数量；数据库不可用时为 null。
  controllers: { online: number | null; total: number | null }
}

// 从操作台或总览跳转定时任务时携带的上下文，token 用于重复触发同一目标。
export interface AutomationTarget {
  // 每次跳转递增的触发标记，值变化时页面重新定位到目标。
  token: number
  // 要定位的教室 ID。
  roomId?: string
  // 要定位的控制点映射 ID。
  joinId?: string
  // 要定位的定时任务 ID。
  scheduleId?: string
}

// 当前浏览器会话内命令回执的状态。
export type ReceiptStatus = (typeof receiptStatuses)[number]['value']

// 命令回执是当前浏览器会话内可追踪的操作记录，与后端审计日志互补。
export interface CommandReceipt {
  // 回执唯一标识，用于更新发送状态。
  id: string
  // 操作发生时间（ISO 时间字符串）。
  at: string
  // 目标教室 ID。
  roomId: string
  // 目标教室名称，便于在回执列表直接展示。
  roomName: string
  // 目标控制点映射 ID。
  joinId: string
  // 目标控制点名称。
  joinName: string
  // 当前发送状态。
  status: ReceiptStatus
  // 失败原因或补充提示；无则为 null。
  message: string | null
}

// 系统用户账号信息。
export interface User {
  // 用户唯一标识。
  id: string
  // 登录用户名。
  username: string
  // 角色标识。
  role: UserRole
  // 角色的中文显示名称。
  roleDisplayName: string
  // 账号是否启用。
  isActive: boolean
  // 账号创建时间（ISO 时间字符串）。
  createdAt: string
}

// 当前登录用户的身份信息。
export interface CurrentUser {
  // 登录用户名。
  username: string
  // 当前用户角色。
  role: UserRole
}

// 审计日志按日期汇总的条数。
export interface AuditLogDayCount {
  // 日期（YYYY-MM-DD）。
  date: string
  // 当日日志条数。
  count: number
}

// 角色的唯一定义来源：新增或调整角色只需修改这里。
export const userRoles = [
  {
    // 角色标识，与后端权限判断一致。
    value: 'admin',
    // 界面展示的角色名称。
    label: '管理员',
    // 角色权限说明。
    description: '拥有全部权限，可管理用户、站点配置与教室中控。',
  },
  {
    // 角色标识，与后端权限判断一致。
    value: 'operator',
    // 界面展示的角色名称。
    label: '操作员',
    // 角色权限说明。
    description: '可查看状态、发送控制指令并管理定时任务、手动任务与外观偏好，不可管理用户和站点配置。',
  },
  {
    // 角色标识，与后端权限判断一致。
    value: 'viewer',
    // 界面展示的角色名称。
    label: '观看员',
    // 角色权限说明。
    description: '仅可查看教室状态与中控在线情况，不可发送指令或修改配置。',
  },
] as const

// 用户权限定义：使用数组形式，每个角色对应可访问的工作区列表
// operate: 教室操作权限
// audit: 查看操作记录权限
// settings: 站点配置权限（包含子权限：branding, locations, rooms, controllers, automation, manual-tasks, users, appearance, status, api）
// overview: 系统总览权限（所有用户均可访问）
// settings 还需该角色在 settingsSubPermissions 中至少有一个可访问步骤，否则入口不显示。
export const userPermissions: Record<UserRole, Workspace[]> = {
  // 管理员可访问全部工作区。
  admin: ['operate', 'recordings', 'audit', 'settings', 'overview'],
  // 操作员可操作教室、查看录像/审计并进入部分配置页。
  operator: ['operate', 'recordings', 'audit', 'settings', 'overview'],
  // 观看员仅可进入总览和有权限的配置步骤，不能操作教室。
  viewer: ['settings', 'overview'],
}

// 配置步骤的唯一定义来源：数组顺序即侧栏顺序，新增或调整步骤只需修改这里。
export const settingsSections = [
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'branding',
    // 步骤分组上方的小标题。
    eyebrow: '站点设置',
    // 步骤主标题。
    title: '站点设置',
    // 步骤图标的名称。
    icon: 'globe',
    // 步骤功能说明。
    description: '维护站点信息、日志设置及配置导入导出。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'locations',
    // 步骤分组上方的小标题。
    eyebrow: '教室层级',
    // 步骤主标题。
    title: '楼栋与楼层',
    // 步骤图标的名称。
    icon: 'building',
    // 步骤功能说明。
    description: '先定义楼栋与楼层，教室只能从已配置项中选择；重命名会同步更新已有教室。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'rooms',
    // 步骤分组上方的小标题。
    eyebrow: '教室',
    // 步骤主标题。
    title: '教室管理',
    // 步骤图标的名称。
    icon: 'room',
    // 步骤功能说明。
    description: '维护教室名称与所在位置。定时任务按服务器本地时间执行。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'controllers',
    // 步骤分组上方的小标题。
    eyebrow: '教室设备',
    // 步骤主标题。
    title: '教室设备',
    // 步骤图标的名称。
    icon: 'connection',
    // 步骤功能说明。
    description: '为教室接入中控并配置数字 Join 映射；保存后后台会自动重连并同步状态。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'automation',
    // 步骤分组上方的小标题。
    eyebrow: '定时任务',
    // 步骤主标题。
    title: '定时任务',
    // 步骤图标的名称。
    icon: 'automation',
    // 步骤功能说明。
    description: '一次任务可覆盖多间教室的同名控制点，也可随时修改时间、范围与目标。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'manual-tasks',
    // 步骤分组上方的小标题。
    eyebrow: '手动任务',
    // 步骤主标题。
    title: '手动任务',
    // 步骤图标的名称。
    icon: 'play',
    // 步骤功能说明。
    description: '把多间教室的同名控制点聚合为一个按钮，显示在系统总览，点击即批量下发；拖动任务名称可调整总览按钮顺序。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'users',
    // 步骤分组上方的小标题。
    eyebrow: '用户与权限',
    // 步骤主标题。
    title: '用户与权限',
    // 步骤图标的名称。
    icon: 'users',
    // 步骤功能说明。
    description: '管理员可管理配置与账号，操作员可下发指令，观看员仅可查看状态。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'appearance',
    // 步骤分组上方的小标题。
    eyebrow: '显示偏好',
    // 步骤主标题。
    title: '外观与显示',
    // 步骤图标的名称。
    icon: 'palette',
    // 步骤功能说明。
    description: '调整主题、显示密度与界面偏好；自动保存到当前账号，管理员、操作员和观看员均可修改。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'status',
    // 步骤分组上方的小标题。
    eyebrow: '运行状态',
    // 步骤主标题。
    title: '服务状态',
    // 步骤图标的名称。
    icon: 'activity',
    // 步骤功能说明。
    description: '查看 Web、API、数据库、媒体服务、CIP 网关与 MediaMTX 的运行状态和版本号。',
  },
  {
    // 步骤唯一标识，用于路由 hash 与权限判断。
    value: 'api',
    // 步骤分组上方的小标题。
    eyebrow: '开发者',
    // 步骤主标题。
    title: 'API 接口',
    // 步骤图标的名称。
    icon: 'terminal',
    // 步骤功能说明。
    description: '完整浏览 OpenAPI 文档中的全部对外接口，查看方法、路径、权限、参数、请求体、响应与中文注释。',
  },
] as const

// Settings 的子权限定义：决定 settings 页面中哪个步骤是可见的
export const settingsSubPermissions: Record<UserRole, SettingsSection[]> = {
  // 管理员可访问全部配置步骤。
  admin: settingsSections.map((section) => section.value),
  // 操作员只能访问自动化、手动任务与外观显示步骤。
  operator: ['automation', 'manual-tasks', 'appearance'],
  // 观看员没有可见的配置步骤，因此不显示配置入口。
  viewer: [],
}
// 按步骤标识索引的配置步骤定义，便于按 value 查找标题与图标。
export const settingsSectionMeta = Object.fromEntries(
  settingsSections.map((section) => [section.value, section] as const),
) as Record<SettingsSection, (typeof settingsSections)[number]>

// 工作区的唯一定义来源：数组顺序即侧栏顺序。
export interface WorkspaceDefinition {
  // 工作区标识。
  readonly value: string
  // 侧栏显示名称。
  readonly label: string
  // 侧栏图标名称。
  readonly icon: string
}

// 工作区列表（顺序即侧栏顺序）。
export const workspaces = [
  { value: 'overview', label: '系统总览', icon: 'overview' },
  { value: 'operate', label: '教室操作', icon: 'operate' },
  { value: 'settings', label: '系统配置', icon: 'settings' },
  { value: 'recordings', label: '视频录像', icon: 'video' },
  { value: 'audit', label: '操作记录', icon: 'audit' },
] as const satisfies readonly WorkspaceDefinition[]

// 按工作区标识索引的工作区定义。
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

// 总览页教室列表的显示方式：网格或列表。
export type OverviewRoomView = (typeof overviewRoomViews)[number]['value']

// 界面动效的唯一定义来源：默认跟随系统，也可以按站点显式覆盖。
export const motionOptions = [
  { value: 'auto', label: '跟随系统' },
  { value: 'on', label: '始终播放' },
  { value: 'off', label: '关闭动效' },
] as const

// 界面动效偏好：跟随系统、始终播放或关闭。
export type MotionPreference = (typeof motionOptions)[number]['value']

// 判断值是否为合法的动效偏好选项。
function isMotionPreference(value: string | null): value is MotionPreference {
  return value !== null && motionOptions.some((option) => option.value === value)
}

// 将存储或接口返回的动效偏好规范化为合法取值；未知或缺失时回退到始终播放。
export function resolveMotionPreference(value: string | null): MotionPreference {
  return isMotionPreference(value) ? value : 'on'
}

// 命令回执状态的唯一定义来源：文案与色调都在这里维护。
export const receiptStatuses = [
  { value: 'sending', label: '发送中', tone: 'info' },
  { value: 'sent', label: '已发送', tone: 'success' },
  { value: 'failed', label: '发送失败', tone: 'danger' },
] as const satisfies readonly { value: string; label: string; tone: FeedbackTone }[]

// 主题的唯一定义来源。
export const themeOptions = [
  { value: 'pine', label: '天际青', swatch: 'var(--swatch-pine)' },
  { value: 'sand', label: '暖阳沙', swatch: 'var(--swatch-sand)' },
  { value: 'ghibli', label: '吉卜力', swatch: 'var(--swatch-ghibli)' },
  { value: 'midnight', label: '星夜蓝', swatch: 'var(--swatch-midnight)' },
  { value: 'graphite', label: '幽墨石', swatch: 'var(--swatch-graphite)' },
] as const

// 可选主题名称。
export type ThemeName = (typeof themeOptions)[number]['value']

// 判断值是否为合法的主题名称。
function isThemeName(value: string | null): value is ThemeName {
  return value !== null && themeOptions.some((option) => option.value === value)
}

// 将存储或接口返回的主题名规范化为合法取值；未知或缺失时回退到默认主题 ghibli。
export function resolveThemeName(value: string | null): ThemeName {
  return isThemeName(value) ? value : 'ghibli'
}

// 单个数字 Join 的实时值快照。
export interface JoinSnapshot {
  // 数字 Join 当前是否为高电平。
  digitalValue: boolean
  // 最近一次设备上报时间（UTC ISO 字符串）；尚未上报时为 null。
  lastReportedAtUtc: string | null
}

// 控制点（数字 Join）映射配置及其实时状态。
export interface JoinMapping {
  // 映射唯一标识。
  id: string
  // 控制点显示名称，多教室任务按此名称对齐。
  name: string
  // 下发指令使用的 Join 编号。
  sendJoinNumber: number
  // 查询状态使用的 Join 编号。
  stateJoinNumber: number
  // 查询使能状态使用的 Join 编号。
  enableJoinNumber: number
  // 状态 Join 的当前快照。
  stateSnapshot: JoinSnapshot
  // 使能 Join 的当前快照；未配置时为 null。
  enableSnapshot: JoinSnapshot | null
  // 发送前是否弹出二次确认弹窗。
  showConfirmationPopup: boolean
  // 乐观锁版本号，用于检测配置并发修改。
  version: number
}

// 教室内中控设备的连接配置与运行状态。
export interface ControllerInfo {
  // 中控唯一标识。
  id: string
  // 中控显示名称。
  name: string
  // 适配器类型（对应后端支持的协议实现）。
  adapterType: string
  // 中控主机地址。
  host: string
  // 中控端口号。
  port: number
  // CIP 设备的 IPID。
  ipid: number
  // 是否启用该中控连接。
  enabled: boolean
  // 当前是否已连接在线。
  isOnline: boolean
  // 最近一次连接或通信错误；正常时为 null。
  lastError: string | null
  // 该中控下配置的控制点映射。
  joins: JoinMapping[]
}

// 管理员通讯监视看到的记录；direction 与后端一致，in 为设备上报，out 为服务端下发，event 为连接生命周期事件。
export interface ControllerTrafficEntry {
  // 产生该记录的中控 ID。
  controllerId: string
  // 该中控连接内的递增序号。
  sequence: number
  // 记录时间（UTC ISO 字符串）。
  timestampUtc: string
  // 通信方向：in 为设备上报，out 为服务端下发，event 为连接生命周期事件。
  direction: 'in' | 'out' | 'event'
  // 便于阅读的概要说明。
  summary: string
  // 原始报文的十六进制内容。
  hex: string
}

// RTSP 摄像头的连接参数；接口不返回密码，画面由 MediaMTX 以 WebRTC 提供。
export interface RoomCamera {
  // 摄像头唯一标识（旧版兼容数据可能为空）。
  id?: string
  // 摄像头显示名称（同一教室内唯一；旧版兼容数据可能为空）。
  name?: string
  // 摄像头 RTSP 地址（仅管理员返回，其他角色为空串）。
  cameraRtspUrl: string
  // 摄像头认证用户名（仅管理员返回，其他角色为空串）。
  cameraUsername: string
  // 同源 WHEP 播放代理地址。
  cameraWebRtcUrl: string
}

// 单个录像分段文件。
export type CameraRecordingSegment =
  Omit<Schemas['CameraRecordingSegmentResponse'], 'sizeBytes'> & { sizeBytes: number }

// 回收站中的录像分段文件。
export type TrashedRecordingSegment =
  Omit<Schemas['TrashedRecordingSegmentResponse'], 'sizeBytes'> & { sizeBytes: number }

// 一次摄像头录像及其分段。
export type CameraRecording =
  Omit<Schemas['CameraRecordingResponse'], 'sizeBytes' | 'segments'> & {
    // 录像总大小（字节）。
    sizeBytes: number
    // 录像包含的分段文件。
    segments: CameraRecordingSegment[]
  }

// 当前正在进行的录像与最近录像列表。
export interface CameraRecordingStatus {
  // 是否正在录像。
  isRecording: boolean
  // 正在写入的录像 ID；未录像时为 null。
  activeRecordingId: string | null
  // 当前录像开始时间（UTC ISO 字符串）；未录像时为 null。
  startedAtUtc: string | null
  // 最近的录像记录。
  items: CameraRecording[]
}

// 录像列表中的一条记录及其完整录像详情。
export type CameraRecordingListItem =
  Omit<Schemas['CameraRecordingListItemResponse'], 'recording'> & { recording: CameraRecording }

// 教室及其中控、摄像头配置与实时状态。
export interface Room {
  // 教室唯一标识。
  id: string
  // 教室名称。
  name: string
  // 所在楼栋名称。
  building: string
  // 楼栋排序号，数值越小越靠前。
  buildingSortOrder: number
  // 所在楼层名称。
  floor: string
  // 配置版本号，用于并发更新校验。
  version: number
  // 旧数据或测试夹具可能不带实时版本字段；缺失时客户端按首次事件初始化。
  stateEpoch?: string
  // 当前实时推送的状态版本号。
  stateVersion?: number
  // 首个摄像头配置；未接入时为 null（兼容旧版接口字段）。
  camera: RoomCamera | null
  // 教室内接入的全部摄像头；旧版接口或测试数据可能不含该字段。
  cameras?: RoomCamera[]
  // 中控配置与实时状态；未接入时为 null。
  controller: ControllerInfo | null
}

// 单房间状态快照；epoch 变化或事件版本跳号时用于补齐实时推送。
export interface RoomStateSnapshot {
  // 所属教室 ID。
  roomId: string
  // 状态流纪元标识，变化表示服务端状态被重建。
  epoch: string
  // 该房间状态的事件版本号。
  version: number
  // 中控状态快照；教室未配置中控时为 null。
  controller: {
    // 中控 ID。
    id: string
    // 中控是否在线。
    isOnline: boolean
    // 最近一次连接或通信错误；正常时为 null。
    lastError: string | null
    // 状态更新时间（UTC ISO 字符串）。
    updatedAtUtc: string
    // 该中控下各控制点的当前状态。
    joins: JoinMapping[]
  } | null
}

// 定时任务目标：一条记录对应一间教室的一个控制点。
export interface Schedule {
  // 任务目标唯一标识。
  id: string
  // 同一批量任务共享的分组 ID；单独创建时为 null。
  groupId: string | null
  // 目标控制点映射 ID。
  joinMappingId: string | null
  // 目标教室 ID。
  roomId: string | null
  // 任务名称。
  name: string
  // 重复方式：按周或一次性。
  kind: ScheduleKind
  // 该目标是否启用。
  enabled: boolean
  // 目标教室名称（列表展示用）。
  roomName: string
  // 目标控制点名称。
  joinName: string
  // 一次性任务的执行时间（UTC ISO 字符串）；按周任务为 null。
  runAtUtc: string | null
  // 按周任务的星期位掩码。
  weekdayMask: number
  // 按周任务的本地执行时刻（HH:mm）。
  localTime: string
  // 下次执行时间（UTC ISO 字符串）；未排期时为 null。
  nextRunAtUtc: string | null
  // 目标控制点的简要信息。
  joinMapping: Pick<JoinMapping, 'id' | 'name'> | null
}

// 定时任务的一次执行记录。
export interface ScheduleExecution {
  // 执行记录唯一标识。
  id: string
  // 所属定时任务目标 ID。
  scheduleId: string
  // 计划执行时间（UTC ISO 字符串）。
  scheduledAtUtc: string
  // 实际完成时间（UTC ISO 字符串）；未完成时为 null。
  completedAtUtc: string | null
  // 执行结果状态。
  status: string
  // 失败原因；成功时为 null。
  error: string | null
}

// 手动任务的一个下发目标（某间教室的某个控制点）。
export interface ManualTaskTarget {
  // 目标记录唯一标识。
  id: string
  // 关联的控制点映射 ID。
  joinMappingId: string | null
  // 目标教室 ID。
  roomId: string | null
  // 目标教室名称。
  roomName: string
  // 目标控制点名称。
  joinName: string
  // 关联的中控 ID。
  controllerId: string | null
  // 目标中控当前是否在线。
  isOnline: boolean
}

// 把多间教室同名控制点聚合为一键下发的手动任务。
export interface ManualTask {
  // 手动任务唯一标识。
  id: string
  // 任务名称，同时作为总览按钮文案。
  name: string
  // 聚合的目标控制点名称。
  joinName: string
  // 执行前是否需要确认弹窗。
  confirmBeforeRun: boolean
  // 在系统总览中的按钮排序号。
  sortOrder: number
  // 乐观锁版本号。
  version: number
  // 任务包含的教室目标。
  targets: ManualTaskTarget[]
}

// 手动任务单次执行中某个目标的执行结果。
export interface ManualTaskRunTargetResult {
  // 对应目标记录 ID。
  targetId: string
  // 目标教室名称。
  roomName: string
  // 目标控制点名称。
  joinName: string
  // 该目标的执行结果状态。
  status: string
  // 失败原因；成功时为 null。
  error: string | null
}

// 一次手动任务的执行结果汇总。
export interface ManualTaskRunResult {
  // 本次执行记录 ID。
  runId: string
  // 执行的任务名称。
  taskName: string
  // 开始时间（UTC ISO 字符串）。
  startedAtUtc: string
  // 完成时间（UTC ISO 字符串）。
  completedAtUtc: string
  // 成功下发的目标数量。
  succeededCount: number
  // 下发失败的目标数量。
  failedCount: number
  // 各目标的执行结果。
  targets: ManualTaskRunTargetResult[]
}

// 一条持久化的手动任务执行记录。
export interface ManualTaskExecution {
  // 执行记录唯一标识。
  id: string
  // 所属手动任务 ID。
  manualTaskId: string
  // 开始时间（UTC ISO 字符串）。
  startedAtUtc: string
  // 完成时间（UTC ISO 字符串）；未完成时为 null。
  completedAtUtc: string | null
  // 成功下发的目标数量。
  succeededCount: number
  // 下发失败的目标数量。
  failedCount: number
  // 执行结果状态。
  status: string
  // 失败原因；成功时为 null。
  error: string | null
}

// 站点品牌配置：名称、副标题与 Logo。
export interface Branding {
  // 站点显示名称。
  displayName: string
  // 站点副标题。
  subtitle: string
  // Logo 的 Data URL；未设置时为 null。
  logoDataUrl: string | null
  /** 站点时区 ID；任务时间按此时区解释。 */
  timeZoneId?: string
}

// 楼层选项。
export interface FloorOption {
  // 楼层 ID。
  id: string
  // 楼层名称。
  name: string
}

// 楼栋及其下属楼层选项。
export interface BuildingOption {
  // 楼栋 ID。
  id: string
  // 楼栋名称。
  name: string
  // 楼栋排序号。
  sortOrder: number
  // 楼栋下的楼层列表。
  floors: FloorOption[]
}

// 可选的中控适配器类型及新建时的默认连接参数。
export interface ControllerTypeOption {
  // 适配器类型标识。
  key: string
  // 适配器显示名称。
  displayName: string
  // 适配器说明。
  description: string
  // 默认主机地址。
  defaultHost: string
  // 默认端口号。
  defaultPort: number
  // 默认 IPID。
  defaultIpid: number
}

/** 与后端 Limits 对应的前端校验上限，避免各表单各写一份。 */
export const MAX_AUTO_FLOORS = 100
// 数字 Join 编号允许的最小值。
export const MIN_JOIN_NUMBER = 1
// 数字 Join 编号允许的最大值。
export const MAX_JOIN_NUMBER = 32768
// 站点 Logo 上传大小上限（字节）。
export const MAX_LOGO_BYTES = 200 * 1024
// 审计日志保留天数上限。
export const MAX_LOG_RETENTION_DAYS = 3650
// 审计日志默认保留天数。
export const DEFAULT_LOG_RETENTION_DAYS = 60
// 名称类字段的最大字符数。
export const MAX_NAME_LENGTH = 120
// 楼栋/楼层名称的最大字符数。
export const MAX_LOCATION_NAME_LENGTH = 60
// 主机地址的最大字符数。
export const MAX_HOST_LENGTH = 255
// 站点显示名称的最大字符数。
export const MAX_DISPLAY_NAME_LENGTH = 60
// 站点副标题的最大字符数。
export const MAX_SUBTITLE_LENGTH = 80
// 用户名的最大字符数。
export const MAX_USERNAME_LENGTH = 60
// 普通账号密码的最小长度。
export const MIN_PASSWORD_LENGTH = 8
// 管理员账号密码的最小长度。
export const MIN_ADMIN_PASSWORD_LENGTH = 12
// 密码的最大长度。
export const MAX_PASSWORD_LENGTH = 128
// 摄像头用户名的最大字符数。
export const MAX_CAMERA_USERNAME_LENGTH = 120
// 摄像头密码的最大字符数。
export const MAX_CAMERA_PASSWORD_LENGTH = 200
// 摄像头 RTSP 地址的最大字符数。
export const MAX_CAMERA_RTSP_URL_LENGTH = 2048

// 未保存站点设置时使用的默认品牌信息。
export const defaultBranding: Branding = {
  // 默认站点名称。
  displayName: 'RoomControl',
  // 默认站点副标题。
  subtitle: '教室中控平台',
  // 默认不设置 Logo。
  logoDataUrl: null,
  // 未指定时区时留空，由后端按服务器本地时区处理。
  timeZoneId: '',
}
