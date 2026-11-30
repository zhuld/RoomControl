# RoomControl 网页控制台

Vue 3 + TypeScript + Vite 前端。界面按操作员任务流组织：系统总览、教室操作、配置与接入（含自动任务与手动任务）、操作记录。

```powershell
npm install
npm run dev    # 开发服务器，代理 /api、/health 与 /hubs 到 http://localhost:5000
npm run build  # 类型检查并生成 dist/
```

## 界面结构

- `src/App.vue`：启动探测、会话恢复、实时连接、当前工作区、命令回执与全局状态。
- `src/components/LoginScreen.vue`：登录页，负责账号选择、密码校验与登录错误提示；登录成功后把账号与角色交给根组件加载站点数据。
- `src/components/TaskRail.vue`：按「运行 / 管理」分组的导航，可在桌面端常驻收起为 60px 图标栏；底部为用户信息与退出按钮。
- `src/components/OverviewWorkspace.vue`：系统总览，异常优先排序，展示即将执行的自动任务与手动任务按钮；点击手动任务按钮可按配置先确认再批量下发。「需要处理」「即将自动执行」「手动任务」三块面板可通过对应 KPI 卡片右侧的箭头收起或展开，偏好保存在当前浏览器。面板按可见数量铺满：宽屏三块一行；窄屏（≤1100px）时前两块同行、「手动任务」独占第二行；只有两块时仍并排一行；只剩一块时占满整行。KPI 行在常规桌面为三列、超宽屏一行五列，窄屏逐级降为两列或单列。
- `src/components/OperateWorkspace.vue`：教室操作，定位教室、显示不可操作原因、下发指令与查看会话回执；设备控制区左侧为视频区——教室在配置页接入海康摄像头后，这里用 `<img>` 显示服务端转发的 MJPEG 画面（连接参数变化会自动重连，失败时给出原因提示与「重新连接」），未接入时保留占位说明；控制点按钮按配置顺序垂直排列在右侧。
- `src/components/AutomationSection.vue`：任务列表、执行记录与新建/修改表单；一个任务可勾选多间教室，按同名控制点批量排程，并可暂停、恢复或删除。以 `embedded` 方式嵌在配置与接入的「自动任务」步骤内，此时不再渲染自己的页头。
- `src/components/ManualTasksSection.vue`：手动任务列表、执行记录与新建/修改表单；一个任务聚合同名控制点覆盖的多间教室，显示为系统总览上的一个执行按钮；拖动任务名称可调整总览按钮顺序。
- `src/components/SettingsPage.vue`：配置页外壳，按「站点 → 位置 → 教室 → 中控 → 自动任务 → 手动任务 → 权限 → 外观」组织步骤导航与接入检查。各分区独立成文件：`BrandingSection.vue`、`LocationsSection.vue`、`RoomsSection.vue`、`ControllersSection.vue`、`AppearanceSection.vue`，以及复用的 `AutomationSection.vue`、`ManualTasksSection.vue`、`UsersSection.vue`、`ConfigTransferSection.vue`。添加楼栋时可指定楼层数，自动创建楼层（沿用站点现有命名，默认 `1楼`…`N楼`）。「教室设备」步骤里除中控与控制点外，还可为每间教室选择性地接入海康网络摄像头（主机、端口、通道、主/子码流、账号密码；主机留空即不接入，密码留空表示不修改）。外观步骤对三种角色开放，操作员还可维护「自动任务」与「手动任务」，其余步骤与接入检查仅管理员可见。
- `src/components/LogsPage.vue`：可暂停自动刷新的操作记录；日期区间使用共享日期选择器，分页由 Reka `Pagination` 渲染页码与首尾跳转。页面使用 `workspace-scroll.is-fill` 占满可视高度：工具栏、表头与分页页脚固定，只有记录列表内部滚动。行右键菜单可复制对象/操作、按操作者或分类筛选，并打开日志详情弹窗。
- `src/components/ui/`：状态标签、空状态、确认对话框、日期选择、三级教室选择、提示队列与图标等共享原语；其中对话框、树、选择器、日期与提示的行为层由 Reka UI 提供，视觉仍由本项目的组件样式决定。
- `src/components/ui/ContextMenu.vue` ：统一的右键菜单菜单。两者共享 `lib/menu.ts` 的条目定义；页面必须同时提供可见的⋯入口，右键菜单只作为加速操作，不替代按钮。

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
- 视觉语言为「桌面控制台」：控件 34px、表格行 36px、面板头 46px；小圆角体系为控件 5px、卡片 6px、浮层 8px。面板只用 1px 发丝线与极短投影分层，面板/配置页标题前使用 4px 竖条刻度，读数统一用 `font-variant-numeric: tabular-nums`。登录页保留低透明度粒子背景，卡片按桌面窗口处理。
- 桌面外壳：56px 顶栏（品牌、面包屑、全局教室搜索与实时状态）、可收起导航、28px 底部状态栏（实时通道 / 在线中控 / 最近事件）。`Ctrl+K` 聚焦顶栏教室搜索。
- 右键菜单与⋯菜单统一使用 `ContextMenu`，并遵循角色权限：观看员与非管理员不会看到不可用动作。右键命中行会以 `is-context-target` 高亮。教室树节点的右键菜单由 `RoomTree` 自绘（固定定位在光标处），因为 `TreeItem` 必须直接包住节点按钮才能保留点击与键盘选择。
- 复制类操作统一走 `lib/clipboard.ts`：先尝试异步剪贴板 API；内网常见的普通 HTTP 部署（非安全上下文）下自动回退到隐藏 textarea + `execCommand('copy')`，仅当两者都失败时才提示手动复制。
- 字体不引外部字体：`--font-sans` 优先系统无衬线（Segoe UI Variable / 苹方 / 微软雅黑），`--font-data` 只用于序号、计数等机器读数，零号优先选无斜线的字面（Consolas / SF Mono）。
- 显示密度（「配置与接入 · 外观与显示」）主要改变密度令牌；紧凑模式会压缩面板头、内边距与正文，并隐藏 `panel-sub`、`rail-note` 等说明文字。自动任务、手动任务、站点配置与操作记录页通过 `Teleport` 把 `.workspace-actions` 放进顶部栏槽位（`lib/layout.ts` 的 `actionSlotKey`）。偏好保存在当前浏览器。
- 总览、操作台与配置页的教室定位统一使用 `RoomCascader`（楼栋 → 楼层 → 教室）；筛选场景通过 `allow-all` 暴露「全部楼栋/楼层/教室」。
- 顶栏搜索框不显示候选下拉：输入教室名称或「楼栋 / 楼层 / 教室」后回车跳转，按完整路径、教室名精确匹配优先，再做包含匹配；`Ctrl+K`（macOS 为 `Cmd+K`）可随时聚焦搜索框。
- 左侧任务栏桌面端宽 208px，可手动收起为 60px 图标栏，偏好保存在当前浏览器；窄屏（≤900px）使用抽屉式导航。

### 交互原语（Reka UI）

无样式的交互原语使用 [Reka UI](https://reka-ui.com/)，只负责焦点管理、键盘导航和 ARIA，不引入任何自带样式：

- `App.vue` 根部的 `ConfigProvider` 设置 `locale="zh-CN"`、`scrollBody=false`（页面滚动由 `.workspace-scroll` 承担）和 `lib/reka.ts` 中的中文辅助文案；同一层级的 `ToastProvider` 由 `lib/toast.ts` 的模块级 `toastManager` 驱动。
- `ConfirmDialog` 使用 `AlertDialog`，`RoomTree` 使用 `Tree`，`RoomCascader` 使用 `Select`，`DateField` 使用 `DatePicker`（值仍是 `yyyy-MM-dd` 字符串，内部转换为 `CalendarDate`），操作记录的分页与每页行数使用 `Pagination` / `Select`，顶栏消息使用 `Toast`，右键与⋯菜单分别使用 `ContextMenu` / `DropdownMenu`。菜单沿用 Reka 的键盘导航：菜单键或 Shift+F10 打开、方向键移动、Esc 关闭。
- 这些组件对调用方保持原有 props / emits / slots 不变；`ToastHost.vue` 只负责把提示队列渲染成现有 `.toast` 视觉。
- 禁止引入 Reka 的全局 CSS；新组件继续只用 `styles/tokens.css` 的语义令牌着色，并用 `data-state` / `data-selected` / `data-expanded` / `data-highlighted` 表达组件状态。
- 表格不在 Reka 的组件范围内，操作记录与教室列表继续使用现有语义化表格标记和 `.table` / `.audit-table` 样式。
- 新增交互原语前先确认它能沿用 6 套主题与标准/紧凑密度，并为弹层补充 `--surface-raised`、`--border` 等令牌样式。

后端启动方式、角色权限与部署说明见仓库根目录的 [README](../README.md)；REST 与 SignalR 契约见 [docs/api.md](../docs/api.md)。
