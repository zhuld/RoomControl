# RoomControl 网页控制台

Vue 3 + TypeScript + Vite 前端。界面按操作员任务流组织：系统总览、教室操作、系统配置（含定时任务与手动任务）、视频录像与操作记录。

前端持续检查平台健康状态；启动或使用期间平台不可用时显示连接画面和当前访问地址，每 5 秒自动重试。恢复后返回原页面并刷新数据；登录会话失效时返回登录页。通过反向代理访问时显示的是浏览器访问的代理地址（可能是域名），而非代理后的内部 IP。

```powershell
npm ci         # 按 package-lock.json 还原依赖
npm run dev    # 开发服务器，代理 /api、/health 与 /hubs 到 http://localhost:5000
npm run lint   # ESLint（TypeScript + Vue）
npm test       # Vitest 单元测试
npm run build  # 类型检查并生成 dist/
```

`npm run lint` 与 `npm test` 已接入 CI；新增纯函数优先放在 `src/lib/` 并补 `*.test.ts`，组件交互仍由 `vue-tsc` 与手动冒烟覆盖。

如果 VS Code 报 `找不到文件“@vue/tsconfig/tsconfig.dom.json”`，请先在 `web` 目录执行 `npm ci`，然后在命令面板运行 `TypeScript: Restart TS Server`（或重新加载窗口）。`tsconfig.app.json` 已改为显式相对路径引用该预设，避免 TypeScript Server 在依赖重建后解析不到包名。

## 目录结构

```text
src/
├─ App.vue               # 启动探测、会话恢复、实时连接、工作区与全局状态
├─ main.ts / style.css   # 应用入口与样式分层入口
├─ api.ts / types.ts     # 请求封装、错误映射与共享类型（日志类型来自生成契约）
├─ api-types.ts          # 由 docs/openapi 生成的 OpenAPI 类型（npm run gen:api）
├─ components/
│  ├─ pages/             # 登录、总览、操作、配置、录像和日志页面
│  ├─ settings/          # 九个配置分区（见下）
│  ├─ layout/            # 应用导航组件
│  ├─ operate/           # 教室操作业务组件
│  └─ ui/                # 交互原语、状态组件与品牌组件
├─ lib/                  # action / 确认框 / 剪贴板 / 菜单 / 格式化 / toast / WHEP 播放器
├─ composables/          # 界面偏好、外观主题、命令回执
└─ styles/               # tokens / base / components / pages
```

## 界面结构

- `src/App.vue`：启动探测、会话恢复、实时连接、当前工作区、命令回执与全局状态。
- `src/components/pages/LoginScreen.vue`：登录页，负责账号选择、密码校验与登录错误提示；登录成功后把账号与角色交给根组件加载站点数据。
- `src/components/layout/TaskRail.vue`：按「运行 / 管理」分组的导航，可在桌面端常驻收起为 60px 图标栏；底部为用户信息与退出按钮。选中项由独立的滑块指示器跟随：位置取自当前激活项的实际布局，切换工作区、展开/收起或说明文字改变高度时都会重新测量并对齐。
- `src/components/pages/OverviewWorkspace.vue`：系统总览，异常优先排序，展示即将执行的定时任务与手动任务按钮；点击手动任务按钮可按配置先确认再批量下发。「需要处理」「即将自动执行」「手动任务」三块面板可通过对应 KPI 卡片右侧的箭头收起或展开，偏好保存在当前账号。面板按可见数量铺满：宽屏三块一行；窄屏（≤1100px）时前两块同行、「手动任务」独占第二行；只有两块时仍并排一行；只剩一块时占满整行。折叠只用 `is-collapsed` 类让面板退出布局，宽屏下其余面板的宽度变化由 `.overview-grid` 的 `grid-template-columns` 过渡补间（轨道固定三条，`data-collapsed` 把折叠面板的轨道收到 `0fr`），不再由脚本测量并驱动动画。KPI 行在常规桌面为三列、超宽屏一行五列，窄屏逐级降为两列或单列。
- `src/components/pages/OperateWorkspace.vue`：教室操作，定位教室、显示不可操作原因、下发指令与查看会话回执；设备控制区左侧通过 MediaMTX WebRTC 显示已配置摄像头画面，支持重连和全屏；未接入时保留占位说明，控制点按钮按配置顺序垂直排列在右侧。
- `src/components/pages/SettingsPage.vue`：配置页外壳，按「站点设置 → 楼栋与楼层 → 教室管理 → 教室设备 → 定时任务 → 手动任务 → 用户与权限 → 外观与显示 → 服务状态」组织步骤导航与接入检查；只保留导航、检查、角色可见性与分区切换，楼栋与中控类型等跨分区数据由外壳加载。各分区独立成文件并自行维护表单、请求、提交状态与确认框，共享 `lib/action.ts` 的 `useAsyncAction` 与 `lib/confirm.ts` 的 `useConfirm`（确认框由 `components/ui/ConfirmDialog.vue` 全局渲染）。
- `src/components/settings/BrandingSection.vue`：站点名称、副标题、Logo 上传/清除、操作日志保留天数（`0` 表示永久保留，保存后立即清理一次），以及配置导入导出。
- `src/components/settings/LocationsSection.vue`：楼栋与楼层增删改；添加楼栋时可指定自动创建的楼层数（沿用站点命名，默认 `1楼`…`N楼`）。楼栋或楼层下仍有教室时，删除确认框只提示原因并把确认按钮置为不可用。
- `src/components/settings/RoomsSection.vue`：教室创建、编辑、删除与同楼层重名预检；行右键菜单提供编辑、接入中控/配置设备、复制完整位置与删除。
- `src/components/settings/ControllersSection.vue`：中控接入（类型、主机、端口、IPID、启用）、可选的网络摄像头（常见品牌 RTSP 预设或自定义地址；密码留空表示不修改）、数字控制点增删改、拖拽排序与单点/整组复制；可跳转至当前教室的操作页面。
- `src/components/settings/AutomationSection.vue`：任务列表、执行记录与新建/修改表单；一个任务可勾选多间教室，按同名控制点批量排程，并可暂停、恢复或删除。作为系统配置「定时任务」步骤的分区组件渲染，不自带页头。
- `src/components/settings/ManualTasksSection.vue`：手动任务列表、执行记录与新建/修改表单；一个任务聚合同名控制点覆盖的多间教室，显示为系统总览上的一个执行按钮；拖动任务名称可调整总览按钮顺序。
- `src/components/settings/UsersSection.vue`：账号列表、创建/编辑与删除；编辑当前账号时锁定角色与启用开关，删除自己或最后一名启用管理员会被服务端拒绝。
- `src/components/settings/AppearanceSection.vue`：4 套主题、显示密度与界面动效，管理员、操作员和观看员均可修改，偏好保存在当前账号（跨设备一致）。
- `src/components/settings/StatusSection.vue`：Web、API、数据库、媒体服务、CIP 网关与 MediaMTX 的运行状态、版本号与模块启停控制。
- `src/components/pages/RecordingsPage.vue`：录像与回收站列表，支持按楼栋/楼层/教室/日期筛选、删除、恢复、清空与下载；预览弹窗提供播放/暂停、倍速、±10 秒、进度条拖动和跳转到指定时间。`recordingRows.ts` 负责把录像分段整理为列表行。
- `src/components/pages/LogsPage.vue`：可暂停自动刷新的操作记录；日期区间使用共享日期选择器（有记录的日期在日历中带圆点标记），分页用本地页码列表渲染页码与首尾跳转。页面使用 `workspace-scroll.is-fill` 占满可视高度：工具栏、表头与分页页脚固定，只有记录列表内部滚动。行右键菜单可复制对象/操作、按操作者或分类筛选，并打开日志详情弹窗。
- `src/components/ui/`：`ConfirmDialog`、`ContextMenu`、`RoomTree`、`RoomCascader`、`SelectField`、`DateField`、`ToastHost`、`StatusPill`、`EmptyState`、`UiIcon`、`BrandLogo`、`CanvasNest` 等共享原语；对话框、树、选择器、日期与提示的键盘行为和 ARIA 都由本项目实现，不依赖第三方 UI 库。
- `src/components/ui/ContextMenu.vue`：统一的右键菜单，条目定义来自 `lib/menu.ts`；页面同时保留可见的行操作按钮，右键只作为加速入口。
- `src/lib/`：`action.ts`（分区统一 busy 与提示）、`confirm.ts`（确认框状态）、`menu.ts`（菜单条目）、`rooms.ts`（位置分组/排序与中控地址摘要）、`clipboard.ts`、`toast.ts`（模块级提示队列）、`motion.ts`（读数补间与减少动态效果判断）、`format.ts`（时间、大小与相对时间格式化）、`mediaTime.ts`（录像预览时间解析）、`camera.ts`（RTSP 地址生成/解析）、`whep.ts`（同源 WHEP 播放器与错误映射）、`status.ts`（服务模块控制状态）、`sliding-indicator.ts`、`layout.ts`、`settings.ts`、`schedules.ts`。

## 设计系统

样式入口为 `src/style.css`，按层引入：

1. `styles/tokens.css`：主题色板、语义状态色、间距、字号、圆角、阴影与密度令牌。
2. `styles/base.css`：重置、排版、应用外壳、任务栏与响应式布局。
3. `styles/components.css`：按钮、表单、面板、表格、胶囊、对话框、消息等组件原语。
4. `styles/pages.css`：任务流页面布局。

约束：

- 组件只使用语义令牌（如 `--success-text`、`--surface`、`--gap`），不写死颜色或魔法间距。
- 新增主题只需覆写 `[data-theme]` 中的色板；组件样式不随主题变化。
- 状态色限定为 success / warning / danger / info / neutral 五类语义。
- 视觉语言为「桌面控制台」：控件 36px、表格行 38px、面板头 48px（紧凑密度各减 4px）；圆角体系为控件 6px、卡片 8px、浮层 12px。面板只用 1px 发丝线与极短投影分层，面板/配置页标题前使用 4px 竖条刻度，读数统一用 `font-variant-numeric: tabular-nums`。登录页保留低透明度粒子背景，卡片按桌面窗口处理。
- 桌面外壳：56px 顶栏（品牌、面包屑、全局教室搜索与实时状态）、可收起导航、28px 底部状态栏（实时通道 / 在线中控 / 最近事件）。`Ctrl+K` 聚焦顶栏教室搜索。
- 右键菜单统一使用 `ContextMenu`，并遵循角色权限：观看员与非管理员不会看到不可用动作。右键命中行会以 `is-context-target` 高亮。`ContextMenu` 克隆插槽元素并附加 `contextmenu` / `keydown`，因此表格行与卡片都能直接作为触发元素；教室树节点的右键菜单由 `RoomTree` 自绘（固定定位在光标处），节点按钮保持为树的直接子元素。
- 复制类操作统一走 `lib/clipboard.ts`：先尝试异步剪贴板 API；内网常见的普通 HTTP 部署（非安全上下文）下自动回退到隐藏 textarea + `execCommand('copy')`，仅当两者都失败时才提示手动复制。
- 字体不引外部字体：`--font-sans` 优先系统无衬线（Segoe UI Variable / 苹方 / 微软雅黑），`--font-data` 只用于序号、计数等机器读数，零号优先选无斜线的字面（Consolas / SF Mono）。
- 显示密度（「系统配置 · 外观与显示」）主要改变密度令牌；紧凑模式会压缩面板头、内边距与正文，并隐藏 `panel-sub`、`rail-note` 等说明文字。定时任务、手动任务、站点配置与操作记录页通过 `Teleport` 把 `.workspace-actions` 放进顶部栏槽位（`lib/layout.ts` 的 `actionSlotKey`）。界面偏好保存在当前账号，由 `composables/useUiPreferences.ts` 通过 `/api/auth/ui-preferences` 读写。
- 总览、操作台与配置页的教室定位统一使用 `RoomCascader`（楼栋 → 楼层 → 教室）；筛选场景通过 `allow-all` 暴露「全部楼栋/楼层/教室」。操作台在桌面端只显示楼栋/楼层，教室由右侧房间树承担；≤840px 时房间树隐藏，级联改为三列并显示教室下拉。
- 顶栏搜索框不显示候选下拉：输入教室名称或「楼栋 / 楼层 / 教室」后回车跳转，按完整路径、教室名精确匹配优先，再做包含匹配；`Ctrl+K`（macOS 为 `Cmd+K`）可随时聚焦搜索框。
- 左侧任务栏桌面端宽 208px，可手动收起为 60px 图标栏，折叠状态保存在当前账号；窄屏（≤900px）使用抽屉式导航。
- 选中指示器统一由 `lib/sliding-indicator.ts` 提供：侧栏菜单、配置步骤与教室列表的选中块都按激活项的实际布局定位并滑动，配置步骤在窄屏改成横向排列后同样会横向滑动；由隐藏恢复显示时直接出现在目标位置，不播放滑动动画。
- 动效统一取 `--motion-fast / --motion-base / --motion-slow` 与 `--motion-enter / --motion-exit`：入场只做淡入与 ≤6px 位移，离场更短；跨页面复用的关键帧、错峰与弹层离场集中在 `styles/motion.css`。工作区、配置分区、登录页、启动页与数据面板播放入场，卡片与表格行按前 12 项错峰（`--motion-stagger`，之后同步入场），悬停只抬升 1px，按下轻微收缩；通讯报文只做入场以避免滚动抖动。确认框、日志详情、日期选择器与右键菜单补离场/收起过渡。总览 KPI 读数经 `lib/motion.ts` 的 `useTweenedNumber` 过渡到新值，状态标签与计数徽标在变化时短暂强调；登录页 `CanvasNest` 粒子在关闭动效时停止移动并保留静态画面。「外观与显示 · 界面动效」提供跟随系统 / 始终播放 / 关闭动效；跟随系统尊重 `prefers-reduced-motion`，关闭动效时上述动效与错峰延迟全部归零，仅保留加载转圈与在线指示灯。

### 交互原语（自实现）

对话框、树、选择器、日期、分页与提示都由本项目直接实现，不引入第三方 UI 库，也不引入任何外部样式：

- `ConfirmDialog` 使用 `Teleport` + `role="alertdialog"`：打开时聚焦「取消」、Tab 在对话框内循环、Esc 与遮罩点击等同取消、关闭后把焦点还给触发元素。
- `ContextMenu` 克隆触发元素并附加事件，菜单键或 `Shift+F10` 打开、方向键 / Home / End 移动、Enter 执行、Esc 关闭并恢复焦点；其它页面右键菜单同理由它驱动。
- `SelectField` 是楼栋 / 楼层与每页行数共用的下拉：触发器 `aria-haspopup="listbox"`，浮层 `role="listbox"`，方向键 / Home / End / Enter / Esc 均可操作，浮层按触发器定位并收进视口。
- `DateField` 对外仍是 `yyyy-MM-dd` 字符串，内部按本地日期生成月历（周一为首列），支持方向键、PageUp/PageDown、Home/End 移动，`min` / `max` 之外的日期禁用。
- `RoomTree` 是 `role="tree"` 的列表：方向键移动、左右键折叠/展开、Enter 选中，`aria-level` / `aria-expanded` / `aria-selected` 完整表达层级，节点用游标式 tabindex；选中教室由与侧栏同款的滑块指示。
- `ToastHost` 渲染 `lib/toast.ts` 的模块级队列（最多 3 条、8 秒自动消失），关闭按钮与超时共用同一个移除函数。
- 浮层统一挂到 `body` 并用 `position: fixed` 定位；状态用本地类名（`is-open`、`is-selected`、`is-today`、`is-danger`）表达，样式仍只引用 `styles/tokens.css` 的语义令牌。

后端启动方式、角色权限与部署说明见仓库根目录的 [README](../README.md)；REST 与 SignalR 契约见 [docs/api.md](../docs/api.md)。

接口契约变更后，先构建 API（会更新 `docs/openapi/RoomControl.Api.json`），再在 `web` 目录执行 `npm run gen:api` 更新 `src/api-types.ts`。CI 会校验两份生成物与代码一致。
