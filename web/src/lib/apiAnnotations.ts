// OpenAPI 接口的中文注释：按「方法 + 路径」索引，为自动生成的接口补充分组、说明与权限。
// 后端 OpenAPI 文档仅包含少量端点摘要，其余说明集中维护在这里，供 API 接口页展示。

// 接口分组标识：决定 API 接口页中的分组顺序与筛选标签。
export type ApiGroupId =
  | 'auth'
  | 'system'
  | 'branding'
  | 'users'
  | 'locations'
  | 'controllers'
  | 'joins'
  | 'rooms'
  | 'camera'
  | 'automation'
  | 'manual-tasks'
  | 'logs'
  | 'config'
  | 'other'

// 接口分组定义：数组顺序即页面中的展示顺序。
export interface ApiGroupDefinition {
  // 分组唯一标识。
  id: ApiGroupId
  // 分组显示名称。
  label: string
  // 分组说明，用于帮助理解该组接口的职责。
  description: string
}

// 分组清单：全部接口都会归入其中一组，未知新增接口回退到 other。
export const apiGroups: ApiGroupDefinition[] = [
  { id: 'auth', label: '认证与会话', description: '登录退出、当前账号与账号级界面偏好。' },
  { id: 'system', label: '运行状态与维护', description: '健康检查、运行诊断、模块启停与数据库备份。' },
  { id: 'branding', label: '站点与品牌', description: '站点名称、副标题、Logo 与站点时区。' },
  { id: 'users', label: '用户与权限', description: '管理员维护管理员、操作员与观看员账号。' },
  { id: 'locations', label: '楼栋与楼层', description: '教室位置使用的楼栋、楼层及排序。' },
  { id: 'controllers', label: '中控设备', description: '教室中控接入配置、连接参数与通讯诊断。' },
  { id: 'joins', label: '控制点与指令', description: '数字、模拟、串口控制点配置与指令下发。' },
  { id: 'rooms', label: '教室管理', description: '教室增删改查、状态快照与摄像头配置。' },
  { id: 'camera', label: '摄像头与录像', description: '云台控制、WebRTC 预览、录像片段与回收站。' },
  { id: 'automation', label: '定时任务', description: '定时任务组的创建、启停、执行与记录。' },
  { id: 'manual-tasks', label: '手动任务', description: '批量下发按钮任务及其执行记录。' },
  { id: 'logs', label: '操作日志', description: '审计日志查询、统计与保留策略。' },
  { id: 'config', label: '配置迁移', description: '业务配置的导出与导入。' },
  { id: 'other', label: '其他接口', description: 'OpenAPI 文档中尚未归类的接口。' },
]

// 单个接口的中文注释：summary 与 description 缺省时使用 OpenAPI 文档中的原文。
export interface ApiAnnotation {
  // 所属分组。
  group: ApiGroupId
  // 接口一句话说明。
  summary: string
  // 接口用途、行为与注意事项说明。
  description: string
  // 访问权限说明，例如匿名、已登录、operator / admin、admin。
  permission: string
}

// 全部 OpenAPI 接口的中文注释；键名为「大写方法 + 空格 + 路径」。
export const apiAnnotations: Record<string, ApiAnnotation> = {
  // ---------- 认证与会话 ----------
  'POST /api/auth/login': {
    group: 'auth',
    summary: '登录并建立会话',
    description: '校验用户名与密码后写入 HttpOnly 会话 Cookie；失败统一返回 401，来源 IP 限流 20 次/分钟。',
    permission: '匿名（限流 20/分钟/IP）',
  },
  'POST /api/auth/logout': {
    group: 'auth',
    summary: '退出登录',
    description: '清除当前会话 Cookie，并使本次登录会话立即失效。',
    permission: '已登录',
  },
  'GET /api/auth/me': {
    group: 'auth',
    summary: '读取当前账号',
    description: '返回当前登录用户名与角色；未登录或会话失效时返回 401。',
    permission: '已登录',
  },
  'GET /api/auth/ui-preferences': {
    group: 'auth',
    summary: '读取界面偏好',
    description: '读取当前账号保存的主题、密度、工作区与设置页步骤等界面偏好。',
    permission: '已登录',
  },
  'PUT /api/auth/ui-preferences': {
    group: 'auth',
    summary: '保存界面偏好',
    description: '保存当前账号的界面偏好，仅影响本人登录后的界面显示。',
    permission: '已登录',
  },
  'POST /api/auth/change-password': {
    group: 'auth',
    summary: '修改登录密码',
    description: '校验原密码后设置新密码，并轮换安全戳使其他会话失效。',
    permission: '已登录',
  },

  // ---------- 运行状态与维护 ----------
  'GET /health': {
    group: 'system',
    summary: '兼容健康检查',
    description: '数据库连通性检查，与 /health/ready 一致，保留用于兼容旧探针地址。',
    permission: '匿名',
  },
  'GET /health/live': {
    group: 'system',
    summary: '进程存活探针',
    description: '仅确认 API 进程可响应，不访问数据库。',
    permission: '匿名',
  },
  'GET /health/ready': {
    group: 'system',
    summary: '数据库就绪探针',
    description: '检查数据库连通性与磁盘剩余空间，不可用时返回 503。',
    permission: '匿名',
  },
  'GET /health/mediamtx': {
    group: 'system',
    summary: 'MediaMTX 探针',
    description: '探测 MediaMTX 控制接口是否可用，不可用时返回 503；不影响其他健康检查。',
    permission: '匿名',
  },
  'GET /api/version': {
    group: 'system',
    summary: '读取后端版本号',
    description: '返回 API 进程版本号，供安装脚本与外部探针检查。',
    permission: '匿名',
  },
  'GET /api/mediamtx/version': {
    group: 'system',
    summary: '读取 MediaMTX 版本',
    description: '返回当前 MediaMTX 控制接口的版本号；服务不可达时返回 503。',
    permission: '已登录',
  },
  'GET /api/diagnostics': {
    group: 'system',
    summary: '读取运行诊断',
    description: '返回运行时长、中控在线数、脉冲计数、数据库文件大小与日志目录，用于现场排查。',
    permission: 'admin',
  },
  'GET /api/system/status': {
    group: 'system',
    summary: '读取服务模块状态',
    description: '汇总 Web、API、数据库、媒体服务、CIP 网关、MediaMTX 与中控设备的运行状态和版本号。',
    permission: 'admin',
  },
  'POST /api/system/modules/{moduleId}/control': {
    group: 'system',
    summary: '控制服务模块',
    description: '对 api、media、controller-gateway 或 mediamtx 执行 start、stop、restart；异步操作返回 202。',
    permission: 'admin',
  },
  'POST /api/backups': {
    group: 'system',
    summary: '创建数据库备份',
    description: '立即对核心库与媒体库执行一致性快照，并返回备份文件名、大小与创建时间。',
    permission: 'admin',
  },
  'GET /api/backups': {
    group: 'system',
    summary: '列出数据库备份',
    description: '按时间倒序列出已有备份文件及其大小、创建时间。',
    permission: 'admin',
  },

  // ---------- 站点与品牌 ----------
  'GET /api/branding': {
    group: 'branding',
    summary: '读取站点品牌',
    description: '返回站点名称、副标题、Logo 与站点时区；登录页与界面头部在认证前即可读取。',
    permission: '匿名',
  },
  'PUT /api/branding': {
    group: 'branding',
    summary: '保存站点品牌',
    description: '更新站点名称、副标题与 Logo；Logo 仅接受 data:image/ 开头的图片数据。',
    permission: 'admin',
  },

  // ---------- 用户与权限 ----------
  'GET /api/users': {
    group: 'users',
    summary: '查询账号列表',
    description: '返回全部账号的用户名、角色、启用状态与创建时间。',
    permission: 'admin',
  },
  'POST /api/users': {
    group: 'users',
    summary: '创建账号',
    description: '新建管理员、操作员或观看员账号并设置初始密码。',
    permission: 'admin',
  },
  'PUT /api/users/{id}': {
    group: 'users',
    summary: '更新账号',
    description: '修改指定账号的角色、启用状态或重置密码；密码变更会使该账号现有会话失效。',
    permission: 'admin',
  },
  'DELETE /api/users/{id}': {
    group: 'users',
    summary: '删除账号',
    description: '删除指定账号并使该账号的现有会话立即失效。',
    permission: 'admin',
  },

  // ---------- 楼栋与楼层 ----------
  'GET /api/buildings': {
    group: 'locations',
    summary: '查询楼栋与楼层',
    description: '返回楼栋及其楼层树，供教室位置选择与筛选使用。',
    permission: '已登录',
  },
  'POST /api/buildings': {
    group: 'locations',
    summary: '创建楼栋',
    description: '新建楼栋，并可按 floorCount 初始化楼层。',
    permission: 'admin',
  },
  'PUT /api/buildings/{buildingId}': {
    group: 'locations',
    summary: '重命名楼栋',
    description: '修改楼栋名称，引用该楼栋的教室会同步使用新名称。',
    permission: 'admin',
  },
  'DELETE /api/buildings/{buildingId}': {
    group: 'locations',
    summary: '删除楼栋',
    description: '删除指定楼栋及其楼层；仍有教室引用时由业务层拒绝。',
    permission: 'admin',
  },
  'PUT /api/buildings/order': {
    group: 'locations',
    summary: '调整楼栋顺序',
    description: '按 buildingIds 给出的顺序重排楼栋。',
    permission: 'admin',
  },
  'POST /api/buildings/{buildingId}/floors': {
    group: 'locations',
    summary: '创建楼层',
    description: '在指定楼栋下新增楼层。',
    permission: 'admin',
  },
  'PUT /api/floors/{floorId}': {
    group: 'locations',
    summary: '重命名楼层',
    description: '修改楼层名称，引用该楼层的教室会同步使用新名称。',
    permission: 'admin',
  },
  'DELETE /api/floors/{floorId}': {
    group: 'locations',
    summary: '删除楼层',
    description: '删除指定楼层；仍有教室引用时由业务层拒绝。',
    permission: 'admin',
  },

  // ---------- 中控设备 ----------
  'GET /api/controller-types': {
    group: 'controllers',
    summary: '查询中控类型',
    description: '返回支持的中控适配器类型及默认地址、端口与 IPID。',
    permission: '已登录',
  },
  'POST /api/rooms/{roomId}/controller': {
    group: 'controllers',
    summary: '为教室接入中控',
    description: '为指定教室创建中控连接配置；每个教室最多接入一台中控。',
    permission: 'admin',
  },
  'PUT /api/controllers/{controllerId}': {
    group: 'controllers',
    summary: '更新中控配置',
    description: '修改中控适配器、地址、端口、IPID 与启用状态，并通知网关重建连接。',
    permission: 'admin',
  },
  'DELETE /api/controllers/{controllerId}': {
    group: 'controllers',
    summary: '删除中控',
    description: '删除指定中控及其控制点配置，并通知网关停止连接。',
    permission: 'admin',
  },
  'GET /api/controllers/{controllerId}/traffic': {
    group: 'controllers',
    summary: '读取通讯报文',
    description: '返回该中控最近缓存的原始通讯报文，用于协议与连接诊断。',
    permission: 'admin',
  },
  'DELETE /api/controllers/{controllerId}/traffic': {
    group: 'controllers',
    summary: '清空通讯报文',
    description: '清除该中控在内存中缓存的通讯历史记录。',
    permission: 'admin',
  },
  'GET /api/controllers/{controllerId}/joins': {
    group: 'controllers',
    summary: '查询控制点列表',
    description: '列出该中控下全部数字、模拟与串口控制点映射及当前状态。',
    permission: 'admin',
  },

  // ---------- 控制点与指令 ----------
  'POST /api/controllers/{controllerId}/joins': {
    group: 'joins',
    summary: '创建控制点',
    description: '在指定中控下新增数字、模拟或串口 Join 映射。',
    permission: 'admin',
  },
  'PUT /api/joins/{mappingId}': {
    group: 'joins',
    summary: '更新控制点',
    description: '修改控制点名称、Join 编号、类型与确认弹窗等配置。',
    permission: 'admin',
  },
  'DELETE /api/joins/{mappingId}': {
    group: 'joins',
    summary: '删除控制点',
    description: '删除指定控制点映射；可通过 version 做并发校验。',
    permission: 'admin',
  },
  'GET /api/joins/{mappingId}/state': {
    group: 'joins',
    summary: '读取控制点状态',
    description: '返回指定数字、模拟或串口控制点的最新快照状态。',
    permission: '已登录',
  },
  'POST /api/joins/{mappingId}/copy': {
    group: 'joins',
    summary: '复制单个控制点',
    description: '将指定控制点复制到 controllerIds 对应的其他中控（教室）。',
    permission: 'admin',
  },
  'POST /api/controllers/{controllerId}/joins/copy-all': {
    group: 'joins',
    summary: '复制全部控制点',
    description: '将该中控下的全部控制点复制到 controllerIds 指定的其他中控。',
    permission: 'admin',
  },
  'PUT /api/controllers/{controllerId}/joins/order': {
    group: 'joins',
    summary: '保存控制点顺序',
    description: '按 mappingIds 给出的顺序重排该中控下的控制点。',
    permission: 'admin',
  },
  'POST /api/joins/{mappingId}/pulse': {
    group: 'joins',
    summary: '发送一次脉冲',
    description: '向数字控制点发送一次脉冲指令，操作会记入操作日志。',
    permission: 'operator / admin',
  },
  'POST /api/joins/{mappingId}/analog': {
    group: 'joins',
    summary: '设置模拟量',
    description: '向模拟控制点写入 0–65535 范围内的数值。',
    permission: 'operator / admin',
  },
  'POST /api/joins/{mappingId}/serial': {
    group: 'joins',
    summary: '设置串口文本',
    description: '向串口控制点发送文本内容。',
    permission: 'operator / admin',
  },

  // ---------- 教室管理 ----------
  'GET /api/rooms': {
    group: 'rooms',
    summary: '查询教室列表',
    description: '返回教室、中控与控制点状态快照，包含 stateEpoch 与 stateVersion。',
    permission: '已登录',
  },
  'POST /api/rooms': {
    group: 'rooms',
    summary: '创建教室',
    description: '新建教室并指定所属楼栋与楼层。',
    permission: 'admin',
  },
  'GET /api/rooms/{roomId}/state': {
    group: 'rooms',
    summary: '读取教室状态快照',
    description: '返回单个教室的中控与控制点最新状态，用于实时事件跳号或重连后补齐。',
    permission: '已登录',
  },
  'PUT /api/rooms/{roomId}': {
    group: 'rooms',
    summary: '更新教室',
    description: '修改教室名称与所属楼栋、楼层。',
    permission: 'admin',
  },
  'DELETE /api/rooms/{roomId}': {
    group: 'rooms',
    summary: '删除教室',
    description: '删除教室及其关联的中控配置；可通过 version 做并发校验。',
    permission: 'admin',
  },
  'PUT /api/rooms/{roomId}/camera': {
    group: 'rooms',
    summary: '配置教室摄像头',
    description: '兼容旧版单摄像头入口：保存或清除教室首个摄像头的 RTSP 地址、用户名与密码。',
    permission: 'admin',
  },
  'POST /api/rooms/{roomId}/cameras': {
    group: 'rooms',
    summary: '添加教室摄像头',
    description: '为指定教室新增一路网络摄像头，校验名称唯一并注册 MediaMTX 路径。',
    permission: 'admin',
  },
  'PUT /api/rooms/{roomId}/cameras/{cameraId}': {
    group: 'rooms',
    summary: '更新教室摄像头',
    description: '更新指定摄像头的名称、RTSP 地址与登录凭据；密码留空表示沿用已保存密码。',
    permission: 'admin',
  },
  'DELETE /api/rooms/{roomId}/cameras/{cameraId}': {
    group: 'rooms',
    summary: '删除教室摄像头',
    description: '删除指定摄像头配置并删除 MediaMTX 路径；教室其他摄像头不受影响。',
    permission: 'admin',
  },

  // ---------- 摄像头与录像 ----------
  'GET /api/rooms/{roomId}/camera/ptz-capability': {
    group: 'camera',
    summary: '检测摄像头 PTZ 能力',
    description: '优先检测 ONVIF PTZ，失败或不支持时尝试海康 ISAPI PTZ；检测结果不缓存。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/camera/ptz': {
    group: 'camera',
    summary: '控制摄像头云台',
    description: '按 direction 移动摄像头或停止移动；摄像头不支持 PTZ 时停止请求静默返回 204。',
    permission: 'operator / admin',
  },
  'PUT /api/rooms/{roomId}/camera/ptz/presets/{presetId}': {
    group: 'camera',
    summary: '保存摄像头预置位',
    description: '将摄像头当前位置保存到 1–6 号预置位。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall': {
    group: 'camera',
    summary: '调用摄像头预置位',
    description: '调用摄像头 1–6 号预置位。',
    permission: 'operator / admin',
  },
  'GET /api/rooms/{roomId}/cameras/{cameraId}/ptz-capability': {
    group: 'camera',
    summary: '检测指定摄像头 PTZ 能力',
    description: '检测教室中指定摄像头是否支持 ONVIF 或海康 ISAPI PTZ；检测结果不缓存。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/cameras/{cameraId}/ptz': {
    group: 'camera',
    summary: '控制指定摄像头云台',
    description: '按 direction 移动指定摄像头或停止移动；摄像头不支持 PTZ 时停止请求静默返回 204。',
    permission: 'operator / admin',
  },
  'PUT /api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}': {
    group: 'camera',
    summary: '保存指定摄像头预置位',
    description: '将指定摄像头当前位置保存到 1–6 号预置位。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}/recall': {
    group: 'camera',
    summary: '调用指定摄像头预置位',
    description: '调用指定摄像头 1–6 号预置位。',
    permission: 'operator / admin',
  },
  'GET /api/camera/recording-rooms': {
    group: 'camera',
    summary: '查询正在录像的教室',
    description: '返回当前正在录像的教室 ID 数组。',
    permission: '已登录',
  },
  'GET /api/camera/recordings': {
    group: 'camera',
    summary: '查询录像列表',
    description: '按楼栋、楼层、教室与录像开始时间筛选录像；不传筛选条件时返回全部录像。',
    permission: 'operator / admin',
  },
  'GET /api/camera/recordings/trash': {
    group: 'camera',
    summary: '查询录像回收站',
    description: '操作员可查看全部记录，但只能恢复自己删除的录像。',
    permission: 'operator / admin',
  },
  'DELETE /api/camera/recordings/trash': {
    group: 'camera',
    summary: '清空录像回收站',
    description: '永久删除回收站中的所有录像；失败或中断时部分文件可能已删除。',
    permission: 'admin',
  },
  'GET /api/camera/recordings/trash/settings': {
    group: 'camera',
    summary: '查询回收站保留天数',
    description: '返回录像回收站当前配置的保留天数。',
    permission: 'admin',
  },
  'PUT /api/camera/recordings/trash/settings': {
    group: 'camera',
    summary: '更新回收站保留天数',
    description: '更新录像回收站保留天数，超出允许范围时返回 400。',
    permission: 'admin',
  },
  'GET /api/camera/recordings/trash/{trashId}': {
    group: 'camera',
    summary: '下载回收站录像',
    description: '下载指定回收站录像文件；支持 HTTP Range 且禁止缓存，使用独立限流额度。',
    permission: 'admin',
  },
  'DELETE /api/camera/recordings/trash/{trashId}': {
    group: 'camera',
    summary: '永久删除回收站录像',
    description: '永久删除指定回收站录像，不经过再次回收。',
    permission: 'admin',
  },
  'POST /api/camera/recordings/trash/{trashId}/restore': {
    group: 'camera',
    summary: '恢复回收站录像',
    description: '管理员可恢复任意录像；操作员只能恢复自己删除的录像，否则返回 403。',
    permission: 'operator / admin',
  },
  'GET /api/rooms/{roomId}/camera/recordings': {
    group: 'camera',
    summary: '查询教室录制状态',
    description: '返回教室摄像头当前录制状态与录像片段列表。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/camera/recordings/start': {
    group: 'camera',
    summary: '开始手动录像',
    description: '为教室摄像头开始手动录像；重复启动返回 409。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/cameras/{cameraId}/recordings/start': {
    group: 'camera',
    summary: '从指定摄像头开始手动录像',
    description: '以教室中指定摄像头为录制源开始手动录像；重复启动返回 409。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/camera/recordings/stop': {
    group: 'camera',
    summary: '停止手动录像',
    description: '停止当前录像并落盘已录制片段；无权限返回 403，录像不存在返回 404。',
    permission: 'operator / admin',
  },
  'GET /api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}': {
    group: 'camera',
    summary: '下载或预览录像片段',
    description: '下载指定录像片段；preview=true 时以内联方式预览，支持 HTTP Range，使用独立限流额度。',
    permission: 'operator / admin',
  },
  'DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}': {
    group: 'camera',
    summary: '删除单个录像片段',
    description: '将指定片段移入回收站并保留同会话其他片段；操作员只能删除自己的录像，录制中的会话返回 409。',
    permission: 'operator / admin',
  },
  'DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}': {
    group: 'camera',
    summary: '删除录像会话',
    description: '将整个录像会话的文件移入回收站；onlyIfEmpty=true 时仅删除空记录。',
    permission: 'admin',
  },
  'POST /api/rooms/{roomId}/camera/whep': {
    group: 'camera',
    summary: '建立 WebRTC 播放会话',
    description: '同源 WHEP 代理：转发 SDP offer 到 MediaMTX 并返回 SDP answer 与本机会话地址。',
    permission: 'operator / admin',
  },
  'DELETE /api/rooms/{roomId}/camera/whep/{sessionId}': {
    group: 'camera',
    summary: '关闭 WebRTC 播放会话',
    description: '关闭本人创建的 WHEP 播放会话，管理员可关闭任意会话。',
    permission: 'operator / admin',
  },
  'POST /api/rooms/{roomId}/cameras/{cameraId}/whep': {
    group: 'camera',
    summary: '建立指定摄像头 WebRTC 播放会话',
    description: '同源 WHEP 代理：转发指定摄像头的 SDP offer 到 MediaMTX，并返回 SDP answer 与本机会话地址。',
    permission: 'operator / admin',
  },
  'DELETE /api/rooms/{roomId}/cameras/{cameraId}/whep/{sessionId}': {
    group: 'camera',
    summary: '关闭指定摄像头 WebRTC 播放会话',
    description: '关闭本人创建的指定摄像头 WHEP 播放会话，管理员可关闭任意会话。',
    permission: 'operator / admin',
  },

  // ---------- 定时任务 ----------
  'GET /api/schedules': {
    group: 'automation',
    summary: '查询定时任务',
    description: '返回全部定时任务目标及其下次执行时间。',
    permission: '已登录',
  },
  'POST /api/schedules': {
    group: 'automation',
    summary: '创建定时任务',
    description: '创建一次性或每周重复的定时任务组，可覆盖多间教室的同名控制点。',
    permission: 'operator / admin',
  },
  'PUT /api/schedules/groups/{groupId}': {
    group: 'automation',
    summary: '修改定时任务组',
    description: '整体替换任务组的名称、时间、目标与启停配置。',
    permission: 'operator / admin',
  },
  'DELETE /api/schedules/groups/{groupId}': {
    group: 'automation',
    summary: '删除定时任务组',
    description: '删除整组定时任务及其全部目标。',
    permission: 'operator / admin',
  },
  'DELETE /api/schedules/{scheduleId}': {
    group: 'automation',
    summary: '删除单个任务目标',
    description: '仅删除任务组中的单个目标，不影响其他教室。',
    permission: 'operator / admin',
  },
  'POST /api/schedules/groups/{groupId}/pause': {
    group: 'automation',
    summary: '暂停定时任务组',
    description: '暂停整组任务，保留配置与目标。',
    permission: 'operator / admin',
  },
  'POST /api/schedules/groups/{groupId}/resume': {
    group: 'automation',
    summary: '恢复定时任务组',
    description: '恢复已暂停的定时任务组并重新计算下次执行时间。',
    permission: 'operator / admin',
  },
  'POST /api/schedules/groups/{groupId}/run': {
    group: 'automation',
    summary: '立即执行定时任务组',
    description: '触发任务组全部目标执行一次，不改变任务定义、启停状态或下次计划时间。',
    permission: 'operator / admin',
  },
  'GET /api/schedules/{scheduleId}/executions': {
    group: 'automation',
    summary: '查询定时任务执行记录',
    description: '返回单个任务目标的最近执行历史与结果。',
    permission: '已登录',
  },

  // ---------- 手动任务 ----------
  'GET /api/manual-tasks': {
    group: 'manual-tasks',
    summary: '查询手动任务',
    description: '返回全部手动任务及其目标教室。',
    permission: '已登录',
  },
  'POST /api/manual-tasks': {
    group: 'manual-tasks',
    summary: '创建手动任务',
    description: '创建把手动按钮映射到多间教室同名控制点的任务。',
    permission: 'operator / admin',
  },
  'PUT /api/manual-tasks/{taskId}': {
    group: 'manual-tasks',
    summary: '修改手动任务',
    description: '修改任务名称、目标控制点与执行前确认设置。',
    permission: 'operator / admin',
  },
  'DELETE /api/manual-tasks/{taskId}': {
    group: 'manual-tasks',
    summary: '删除手动任务',
    description: '删除指定手动任务；可通过 version 做并发校验。',
    permission: 'operator / admin',
  },
  'PUT /api/manual-tasks/order': {
    group: 'manual-tasks',
    summary: '调整手动任务顺序',
    description: '按 taskIds 给出的顺序重排系统总览中的手动任务按钮。',
    permission: 'operator / admin',
  },
  'POST /api/manual-tasks/{taskId}/run': {
    group: 'manual-tasks',
    summary: '立即执行手动任务',
    description: '向任务关联的全部目标教室下发一次控制指令。',
    permission: 'operator / admin',
  },
  'GET /api/manual-tasks/{taskId}/executions': {
    group: 'manual-tasks',
    summary: '查询手动任务执行记录',
    description: '返回指定手动任务的执行历史与结果。',
    permission: '已登录',
  },

  // ---------- 操作日志 ----------
  'GET /api/logs': {
    group: 'logs',
    summary: '分页查询操作日志',
    description: '按分类、关键词与时间范围分页查询操作记录，支持 limit 与 offset。',
    permission: 'operator / admin',
  },
  'GET /api/logs/counts': {
    group: 'logs',
    summary: '查询日志分类计数',
    description: '返回筛选范围内的日志总数与各分类条目数。',
    permission: 'operator / admin',
  },
  'GET /api/logs/days': {
    group: 'logs',
    summary: '查询有记录的日期',
    description: '返回有日志的日期及条目数，用于日志页日期选择器标记。',
    permission: 'operator / admin',
  },
  'GET /api/logs/settings': {
    group: 'logs',
    summary: '读取日志保留设置',
    description: '返回当前日志保留天数。',
    permission: 'admin',
  },
  'PUT /api/logs/settings': {
    group: 'logs',
    summary: '更新日志保留设置',
    description: '更新日志保留天数并立即执行一次清理。',
    permission: 'admin',
  },

  // ---------- 配置迁移 ----------
  'GET /api/config/export': {
    group: 'config',
    summary: '导出业务配置',
    description: '导出楼栋、教室、中控、控制点、任务与站点设置；不含账号与日志，摄像头密码默认脱敏。',
    permission: 'admin',
  },
  'POST /api/config/import': {
    group: 'config',
    summary: '导入业务配置',
    description: '导入配置文件并整体替换现有业务配置。',
    permission: 'admin',
  },
}
