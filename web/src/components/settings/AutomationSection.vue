<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { copyTextNotice } from '../../lib/clipboard'
import { useConfirm } from '../../lib/confirm'
import { formatClock, formatDateTime, formatRelative, isOverdue } from '../../lib/format'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import { buildingOf, collator, floorOf, roomNameListLabel } from '../../lib/rooms'
import { useRoomSelection } from '../../lib/roomSelection'
import { groupSchedules, type ScheduleGroup } from '../../lib/schedules'
import { MAX_NAME_LENGTH, scheduleKinds } from '../../types'
import type {
  AutomationTarget,
  CurrentUser,
  Room,
  Schedule,
  ScheduleExecution,
  ScheduleKind,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import DateField from '../ui/DateField.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 定时任务面板：先看计划与执行结果，再创建、修改、暂停、恢复或删除任务。
const props = defineProps<{
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // schedules 字段：存放schedules对应的状态、配置或业务数据。
  schedules: Schedule[]
  // currentUser 字段：存放current User对应的状态、配置或业务数据。
  currentUser: CurrentUser | null
  // selectedRoomId 字段：存放关联对象的唯一标识。
  selectedRoomId: string
  // target 字段：存放target对应的状态、配置或业务数据。
  target: AutomationTarget | null
  // now 字段：存放now对应的状态、配置或业务数据。
  now: Date
  // timeZoneId 字段：存放关联对象的唯一标识。
  timeZoneId?: string
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // changed 字段：存放changed对应的状态、配置或业务数据。
  changed: []
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
}>()

// 任务筛选的唯一定义来源：新增筛选项只需修改这里。
const taskStatusFilters = [
  { value: 'all', label: '全部' },
  { value: 'enabled', label: '启用中' },
  { value: 'disabled', label: '已暂停' },
] as const

// StatusFilter 类型：限定Status Filter可用的数据形状或取值。
type StatusFilter = (typeof taskStatusFilters)[number]['value']

// TaskExecution 接口：约束Task Execution所需的数据结构及字段类型。
interface TaskExecution extends ScheduleExecution {
  // roomName 字段：存放room Name对应的状态、配置或业务数据。
  roomName: string
}

// taskQuery 常量：保存用户输入的筛选条件。
const taskQuery = ref('')
// roomFilter 常量：保存用户输入的筛选条件。
const roomFilter = ref('')
// statusFilter 常量：保存用户输入的筛选条件。
const statusFilter = ref<StatusFilter>('all')

// openTaskKey 常量：表示对应条件是否成立或功能是否启用。
const openTaskKey = ref('')
// focusTaskKey 常量：保存focus Task Key的响应式界面状态。
const focusTaskKey = ref('')
// formOpen 常量：表示对应条件是否成立或功能是否启用。
const formOpen = ref(false)
// historyCache 常量：保存history Cache的当前状态或计算值。
const historyCache = reactive<Record<string, TaskExecution[]>>({})
// historyLoadingKey 常量：保存history Loading Key的响应式界面状态。
const historyLoadingKey = ref('')
// historyError 常量：保存当前操作或请求的错误提示。
const historyError = ref('')

// initialRunAt 常量：保存相关事件或状态的时间值。
const initialRunAt = new Date(Date.now() + 10 * 60_000)
// form 常量：保存form的当前状态或计算值。
const form = reactive({
  // mode 字段：存放mode对应的状态、配置或业务数据。
  mode: 'create' as 'create' | 'edit',
  // editingGroupId 字段：存放关联对象的唯一标识。
  editingGroupId: '',
  // roomIds 字段：存放room Ids对应的状态、配置或业务数据。
  roomIds: [] as string[],
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: '',
  // name 字段：存放name对应的状态、配置或业务数据。
  name: '',
  // kind 字段：存放kind对应的状态、配置或业务数据。
  kind: 'Weekly' as ScheduleKind,
  // runDate 字段：存放相关事件或状态的时间。
  runDate: toLocalDateInput(initialRunAt),
  // runHour 字段：存放run Hour对应的状态、配置或业务数据。
  runHour: initialRunAt.getHours(),
  // runMinute 字段：存放run Minute对应的状态、配置或业务数据。
  runMinute: initialRunAt.getMinutes(),
  // weekdays 字段：存放weekdays对应的状态、配置或业务数据。
  weekdays: [1, 2, 3, 4, 5] as number[],
  // localHour 字段：存放local Hour对应的状态、配置或业务数据。
  localHour: 8,
  // localMinute 字段：存放local Minute对应的状态、配置或业务数据。
  localMinute: 30,
})

// formBusy 常量：表示对应条件是否成立或功能是否启用。
const formBusy = ref(false)
// deleteBusy 常量：表示对应条件是否成立或功能是否启用。
const deleteBusy = ref(false)
// stateBusyKey 常量：表示对应条件是否成立或功能是否启用。
const stateBusyKey = ref('')

// weekdayOptions 常量：保存界面选项及展示元数据。
const weekdayOptions = [
  { value: 1, label: '一' },
  { value: 2, label: '二' },
  { value: 3, label: '三' },
  { value: 4, label: '四' },
  { value: 5, label: '五' },
  { value: 6, label: '六' },
  { value: 0, label: '日' },
]

// hourOptions 常量：保存界面选项及展示元数据。
const hourOptions = Array.from({ length: 24 }, (_, hour) => ({ value: String(hour), label: pad2(hour) }))
// minuteOptions 常量：保存界面选项及展示元数据。
const minuteOptions = Array.from({ length: 60 }, (_, minute) => ({ value: String(minute), label: pad2(minute) }))

// canOperate 常量：表示对应条件是否成立或功能是否启用。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')

// tasks 常量：保存待展示或处理的对象集合。
const tasks = computed(() => groupSchedules(props.schedules))

// 定时任务名称唯一；编辑时排除当前任务组，避免未改动的名称被判为冲突。
const duplicateTaskName = computed(() => {
  // name 常量：保存name的当前状态或计算值。
  const name = form.name.trim()
  if (!name) return null
  return tasks.value.find((task) => task.key !== form.editingGroupId && task.name === name) ?? null
})

const {
  schedulableRooms,
  roomOptions,
  commonJoinNames,
  selectedTargets,
  toggleRoom,
  selectAllRooms,
  clearRooms,
} = useRoomSelection(props, form, computed(() => tasks.value.flatMap((task) => task.roomNames)))


// confirmAction 常量：保存confirm Action的当前状态或计算值。
const confirmAction = useConfirm({ actionLabel: '确认执行' })

// roomFilterOptions 常量：保存界面选项及展示元数据。
const roomFilterOptions = computed(() => [
  { value: '', label: '全部教室' },
  ...roomOptions.value.map((room) => ({ value: room, label: room })),
])
// joinNameOptions 常量：保存界面选项及展示元数据。
const joinNameOptions = computed(() => commonJoinNames.value.map((name) => ({ value: name, label: name })))

// 排列顺序只取决于任务定义：一次性任务按执行时刻在前，每周任务按本地执行时间在后。
// 顺序与启用状态、下次执行时间无关，暂停或恢复后任务不会换位。
function planSeconds(localTime: string) {
  const [hour = '0', minute = '0', second = '0'] = localTime.split(':')
  return Number(hour) * 3600 + Number(minute) * 60 + Number(second)
}

// compareTaskOrder：处理与compare Task Order相关的输入并更新或返回调用方所需状态。
function compareTaskOrder(left: ScheduleGroup, right: ScheduleGroup) {
  // leftWeekly 常量：保存left Weekly的当前状态或计算值。
  const leftWeekly = left.kind === 'Weekly'
  // rightWeekly 常量：保存right Weekly的当前状态或计算值。
  const rightWeekly = right.kind === 'Weekly'
  if (leftWeekly !== rightWeekly) return leftWeekly ? 1 : -1
  // leftValue 常量：保存left Value的当前状态或计算值。
  const leftValue = leftWeekly
    ? planSeconds(left.localTime)
    : left.runAtUtc ? new Date(left.runAtUtc).getTime() : Number.MAX_SAFE_INTEGER
  // rightValue 常量：保存right Value的当前状态或计算值。
  const rightValue = rightWeekly
    ? planSeconds(right.localTime)
    : right.runAtUtc ? new Date(right.runAtUtc).getTime() : Number.MAX_SAFE_INTEGER
  return leftValue - rightValue || collator.compare(left.name, right.name)
}

// filteredTasks 常量：保存待展示或处理的对象集合。
const filteredTasks = computed(() => {
  // query 常量：保存用户输入的筛选条件。
  const query = taskQuery.value.trim().toLocaleLowerCase()
  return tasks.value
    .filter((task) => {
      if (roomFilter.value && !task.roomNames.includes(roomFilter.value)) return false
      if (statusFilter.value === 'enabled' && !task.enabled) return false
      if (statusFilter.value === 'disabled' && task.enabled) return false
      if (!query) return true
      return `${task.name} ${task.joinName} ${task.roomNames.join(' ')}`
        .toLocaleLowerCase()
        .includes(query)
    })
    .sort(compareTaskOrder)
})

// toLocalDateInput：处理与to Local Date Input相关的输入并更新或返回调用方所需状态。
function toLocalDateInput(date: Date) {
  return new Date(date.getTime() - date.getTimezoneOffset() * 60_000).toISOString().slice(0, 10)
}

// pad2：处理与pad2相关的输入并更新或返回调用方所需状态。
function pad2(value: number) {
  return String(value).padStart(2, '0')
}

// 日期和时间分开存储；提交时再拼成后端需要的本地日期时间。
function runAtLocalValue() {
  return `${form.runDate}T${pad2(form.runHour)}:${pad2(form.runMinute)}`
}

// localTimeValue：处理与local Time Value相关的输入并更新或返回调用方所需状态。
function localTimeValue() {
  return `${pad2(form.localHour)}:${pad2(form.localMinute)}:00`
}

// isTaskOverdue：判断输入是否满足相应条件并返回布尔结果。
function isTaskOverdue(value: string | null) {
  return isOverdue(value, props.now.getTime())
}

// toggleWeekday：切换相应状态并更新派生界面。
function toggleWeekday(day: number) {
  if (form.weekdays.includes(day)) {
    form.weekdays = form.weekdays.filter((value) => value !== day)
  } else {
    form.weekdays = [...form.weekdays, day].sort((left, right) => left - right)
  }
}

// planLabel：处理与plan Label相关的输入并更新或返回调用方所需状态。
function planLabel(task: { kind: ScheduleKind }) {
  return scheduleKinds.find((kind) => kind.value === task.kind)?.label ?? task.kind
}

// getWeekdayLabel：读取所需数据并返回调用方需要的结果。
function getWeekdayLabel(kind: ScheduleKind, weekdayMask: number) {
  if (kind === 'Once') return '一次性'

  // days 常量：保存days的当前状态或计算值。
  const days: string[] = []
  for (let i = 1; i <= 6; i++) {
    if (weekdayMask & (1 << i)) {
      // dayOption 常量：保存day Option的当前状态或计算值。
      const dayOption = weekdayOptions.find((opt) => opt.value === i)
      if (dayOption) days.push(dayOption.label)
    }
  }
  //周日移到最后
  if (weekdayMask & (1 << 0)) {
    // dayOption 常量：保存day Option的当前状态或计算值。
    const dayOption = weekdayOptions.find((opt) => opt.value === 0)
    if (dayOption) days.push(dayOption.label)
  }
  return days.length > 0 ? days.join('、') : '未知'
}

// loadHistory：读取所需数据并返回调用方需要的结果。
async function loadHistory(task: ScheduleGroup, force = false) {
  if (!force && historyCache[task.key]) return
  historyLoadingKey.value = task.key
  historyError.value = ''
  try {
    // perTarget 常量：保存per Target的当前状态或计算值。
    const perTarget = await Promise.all(
      task.targets.map(async (target) => {
        // executions 常量：保存executions的当前状态或计算值。
        const executions = await readJson<ScheduleExecution[]>(`/api/schedules/${target.id}/executions`)
        return executions.map((execution) => ({ ...execution, roomName: target.roomName }))
      }),
    )
    historyCache[task.key] = perTarget
      .flat()
      .sort((left, right) => new Date(right.scheduledAtUtc).getTime() - new Date(left.scheduledAtUtc).getTime())
  } catch (error) {
    historyError.value = toErrorMessage(error)
  } finally {
    historyLoadingKey.value = ''
  }
}

// toggleHistory：切换相应状态并更新派生界面。
async function toggleHistory(task: ScheduleGroup) {
  if (openTaskKey.value === task.key) {
    openTaskKey.value = ''
    return
  }
  openTaskKey.value = task.key
  await loadHistory(task)
}

// executionTone：处理与execution Tone相关的输入并更新或返回调用方所需状态。
function executionTone(status: string) {
  if (status === 'Succeeded') return 'success' as const
  if (status === 'Failed') return 'danger' as const
  return 'info' as const
}

// executionLabel：处理与execution Label相关的输入并更新或返回调用方所需状态。
function executionLabel(status: string) {
  if (status === 'Succeeded') return '已发送'
  if (status === 'Failed') return '失败'
  return '待执行'
}

// resetForm：处理与reset Form相关的输入并更新或返回调用方所需状态。
function resetForm() {
  form.mode = 'create'
  form.editingGroupId = ''
  form.name = ''
  form.kind = 'Weekly'
  form.weekdays = [1, 2, 3, 4, 5]
  form.localHour = 8
  form.localMinute = 30
  // defaultRunAt 常量：保存相关事件或状态的时间值。
  const defaultRunAt = new Date(Date.now() + 10 * 60_000)
  form.runDate = toLocalDateInput(defaultRunAt)
  form.runHour = defaultRunAt.getHours()
  form.runMinute = defaultRunAt.getMinutes()
  form.joinName = commonJoinNames.value[0] ?? ''
}

// openCreate：处理与open Create相关的输入并更新或返回调用方所需状态。
function openCreate() {
  // resetForm 方法：执行该对象的reset Form操作并更新或返回所需状态。
  resetForm()
  formOpen.value = true
  void nextTick(() => document.getElementById('auto-form')?.focus())
}

// closeForm：处理与close Form相关的输入并更新或返回调用方所需状态。
function closeForm() {
  formOpen.value = false
  // resetForm 方法：执行该对象的reset Form操作并更新或返回所需状态。
  resetForm()
}

// 表单是悬浮对话框：Esc 随时可关闭，焦点移入面板以便键盘操作。
function onEscape(event: KeyboardEvent) {
  if (event.key !== 'Escape' || !formOpen.value) return
  event.stopPropagation()
  // closeForm 方法：执行该对象的close Form操作并更新或返回所需状态。
  closeForm()
}

watch(formOpen, (open) => {
  if (open) window.addEventListener('keydown', onEscape)
  else window.removeEventListener('keydown', onEscape)
})

// onBeforeUnmount 方法：执行该对象的on Before Unmount操作并更新或返回所需状态。
onBeforeUnmount(() => window.removeEventListener('keydown', onEscape))

// submitForm：处理与submit Form相关的输入并更新或返回调用方所需状态。
async function submitForm() {
  if (!form.roomIds.length) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '请至少选择一间教室。', isError: true })
    return
  }
  if (!form.joinName || !selectedTargets.value.length) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '所选教室没有同名控制点，请调整教室范围。', isError: true })
    return
  }
  if (!form.name.trim()) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '请填写任务名称。', isError: true })
    return
  }
  if (duplicateTaskName.value) {
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `定时任务「${duplicateTaskName.value.name}」已存在，请使用其他名称。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: true,
    })
    return
  }
  if (form.kind === 'Weekly' && form.weekdays.length === 0) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '每周任务至少需要选择一个重复日。', isError: true })
    return
  }

  // weekdayMask 常量：保存weekday Mask的当前状态或计算值。
  const weekdayMask = form.weekdays.reduce((mask, day) => mask | (1 << day), 0)
  // body 常量：保存body的当前状态或计算值。
  const body = {
    // joinMappingIds 字段：存放join Mapping Ids对应的状态、配置或业务数据。
    joinMappingIds: selectedTargets.value.map((join) => join.id),
    // name 字段：存放name对应的状态、配置或业务数据。
    name: form.name.trim(),
    // kind 字段：存放kind对应的状态、配置或业务数据。
    kind: form.kind,
    // runAtLocal 字段：存放run At Local对应的状态、配置或业务数据。
    runAtLocal: form.kind === 'Once' ? runAtLocalValue() : null,
    // weekdayMask 字段：存放weekday Mask对应的状态、配置或业务数据。
    weekdayMask: form.kind === 'Weekly' ? weekdayMask : 0,
    // localTime 字段：存放相关事件或状态的时间。
    localTime: form.kind === 'Weekly' ? localTimeValue() : '00:00:00',
  }

  // editing 常量：保存editing的当前状态或计算值。
  const editing = form.mode === 'edit' && form.editingGroupId
  formBusy.value = true
  try {
    await request(editing ? `/api/schedules/groups/${form.editingGroupId}` : '/api/schedules', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: editing ? 'PUT' : 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify(body),
    })
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: editing
        ? `任务「${body.name}」已更新`
        : `任务「${body.name}」已创建，覆盖 ${body.joinMappingIds.length} 间教室`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: false,
    })
    // resetForm 方法：执行该对象的reset Form操作并更新或返回所需状态。
    resetForm()
    formOpen.value = false
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('changed')
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    formBusy.value = false
  }
}

// startEdit：处理与start Edit相关的输入并更新或返回调用方所需状态。
function startEdit(task: ScheduleGroup) {
  formOpen.value = true
  form.mode = 'edit'
  form.editingGroupId = task.groupId ?? task.targets[0]?.id ?? ''
  form.roomIds = task.targets
    .map((target) => target.roomId)
    .filter((roomId): roomId is string => Boolean(roomId))
  form.joinName = task.joinName
  form.name = task.name
  form.kind = task.kind
  form.weekdays = [0, 1, 2, 3, 4, 5, 6].filter((day) => (task.weekdayMask & (1 << day)) !== 0)
  const [localHour = '08', localMinute = '30'] = (task.localTime ?? '08:30:00').split(':')
  form.localHour = Number(localHour)
  form.localMinute = Number(localMinute)
  // runAt 常量：保存相关事件或状态的时间值。
  const runAt = task.runAtUtc ? new Date(task.runAtUtc) : new Date(Date.now() + 10 * 60_000)
  form.runDate = toLocalDateInput(runAt)
  form.runHour = runAt.getHours()
  form.runMinute = runAt.getMinutes()
  void nextTick(() => document.getElementById('auto-form')?.focus())
}

// requestDelete：处理与request Delete相关的输入并更新或返回调用方所需状态。
async function requestDelete(task: ScheduleGroup) {
  // groupId 常量：保存关联对象的唯一标识。
  const groupId = task.groupId ?? task.targets[0]?.id
  if (!groupId) return
  // confirmed 常量：保存confirmed的当前状态或计算值。
  const confirmed = await confirmAction(
    `删除「${task.name}」将移除 ${task.roomNames.length} 间教室的目标与全部执行记录，此操作不可撤销。`,
    { title: '删除定时任务', actionLabel: '确认删除', tone: 'danger' },
  )
  if (!confirmed) return
  deleteBusy.value = true
  try {
    await request(`/api/schedules/groups/${groupId}`, { method: 'DELETE' })
    if (form.editingGroupId === groupId) closeForm()
    historyCache[task.key] = []
    openTaskKey.value = ''
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `任务「${task.name}」已删除`, isError: false })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('changed')
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    deleteBusy.value = false
  }
}

// copyValue：处理与copy Value相关的输入并更新或返回调用方所需状态。
async function copyValue(value: string, label: string) {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('notify', await copyTextNotice(value, label))
}

// testTask：处理与test Task相关的输入并更新或返回调用方所需状态。
async function testTask(task: ScheduleGroup) {
  if (!(await confirmAction(`确定要测试任务「${task.name}」吗？定时任务将立刻执行。`))) return
  // groupId 常量：保存关联对象的唯一标识。
  const groupId = task.groupId ?? task.targets[0]?.id
  if (!groupId) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '无法获取任务ID', isError: true })
    return
  }
  formBusy.value = true
  try {
    await request(`/api/schedules/groups/${groupId}/run`, { method: 'POST' })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `任务「${task.name}」测试执行已触发`, isError: false })
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    formBusy.value = false
  }

}
// taskMenuItems：处理与task Menu Items相关的输入并更新或返回调用方所需状态。
function taskMenuItems(task: ScheduleGroup): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'history',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: openTaskKey.value === task.key ? '收起执行记录' : '查看执行记录',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'clock',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void toggleHistory(task),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'edit',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '编辑任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'edit',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canOperate.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => startEdit(task),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'toggle',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: task.enabled ? '暂停任务' : '恢复任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: task.enabled ? 'pause' : 'play',
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canOperate.value || stateBusyKey.value === task.key,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void toggleTaskState(task),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制任务名称',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(task.name, '任务名称'),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'test',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '测试任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'play',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void testTask(task),
    },
    menuSeparator('sep-delete'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'delete',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '删除任务',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'x',
      // danger 字段：存放danger对应的状态、配置或业务数据。
      danger: true,
      // disabled 字段：存放disabled对应的状态、配置或业务数据。
      disabled: !canOperate.value,
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => requestDelete(task),
    },
  ]
}

// 暂停与恢复共用同一组端点，恢复时由后端按当前时间重算下一次执行。
async function toggleTaskState(task: ScheduleGroup) {
  // groupId 常量：保存关联对象的唯一标识。
  const groupId = task.groupId ?? task.targets[0]?.id
  if (!groupId) return
  stateBusyKey.value = task.key
  try {
    await request(`/api/schedules/groups/${groupId}/${task.enabled ? 'pause' : 'resume'}`, {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
    })
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `任务「${task.name}」已${task.enabled ? '暂停' : '恢复'}`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: false,
    })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('changed')
  } catch (error) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    stateBusyKey.value = ''
  }
}

// applyTarget：处理与apply Target相关的输入并更新或返回调用方所需状态。
function applyTarget() {
  // target 常量：保存target的当前状态或计算值。
  const target = props.target
  if (!target) return

  if (target.roomId && schedulableRooms.value.some((room) => room.id === target.roomId)) {
    formOpen.value = true
    form.mode = 'create'
    form.editingGroupId = ''
    form.roomIds = [target.roomId]
    if (target.joinId) {
      // join 常量：保存join的当前状态或计算值。
      const join = schedulableRooms.value
        .find((room) => room.id === target.roomId)
        ?.controller?.joins.find((item) => item.id === target.joinId)
      if (join) form.joinName = join.name
    }
  }

  if (target.scheduleId) {
    // task 常量：保存task的当前状态或计算值。
    const task = tasks.value.find((item) =>
      item.targets.some((schedule) => schedule.id === target.scheduleId),
    )
    if (task) {
      focusTaskKey.value = task.key
      roomFilter.value = ''
      taskQuery.value = ''
      openTaskKey.value = task.key
      void loadHistory(task)
      void nextTick(() =>
        document
          .getElementById(`auto-task-${task.key}`)
          ?.scrollIntoView({ behavior: 'smooth', block: 'center' }),
      )
    }
  }
}

// watch 方法：执行该对象的watch操作并更新或返回所需状态。
watch(() => props.target?.token, applyTarget, { immediate: true })
watch(
  () => props.schedules,
  () => {
    if (props.target?.scheduleId && !openTaskKey.value) applyTarget()
  },
)
</script>

<template>
  <div class="workspace-inner">
    <div class="automation-layout">
      <div class="panel-toolbar">
        <div class="auto-toolbar-left">
          <div class="search-field">
            <UiIcon name="search" :size="15" />
            <input name="taskQuery" v-model="taskQuery" class="input" type="search" placeholder="搜索任务/教室"
              aria-label="搜索任务" />
          </div>
          <SelectField v-model="roomFilter" class="auto-room-filter" :options="roomFilterOptions" label="按教室筛选" />
          <div class="chip-row" role="group" aria-label="按启用状态筛选">
            <button v-for="option in taskStatusFilters" :key="option.value" type="button" class="chip"
              :class="{ active: statusFilter === option.value }" :aria-pressed="statusFilter === option.value"
              @click="statusFilter = option.value">
              {{ option.label }}
            </button>
          </div>
        </div>
        <div class="auto-toolbar-right">
          <span class="text-xs muted">{{ filteredTasks.length }} / {{ tasks.length }}</span>
          <button type="button" class="btn btn-primary btn-sm" @click="openCreate">
            <UiIcon name="plus" :size="14" />新建任务
          </button>
        </div>
      </div>
      <div class="main-table-head auto-task">
        <div>任务名称</div>
        <div>教室</div>
        <div>启动时间</div>
        <div>重复日</div>
        <div>状态</div>
        <div class="table-actions">操作</div>
      </div>
      <div v-if="filteredTasks.length" class="table-wrap room-table-wrap">
        <ContextMenu v-for="task in filteredTasks" :key="task.key" :items="taskMenuItems(task)"
          :label="`定时任务 ${task.name} 快捷操作`">
          <article :id="`auto-task-${task.key}`" class="auto-task" :class="{ 'is-focus': focusTaskKey === task.key }">
            <div class="main-table-body auto-task">
              <div class="auto-task-title">
                <strong>{{ task.name }}</strong>
                <span>{{ planLabel(task) }} · {{ task.joinName }}</span>
              </div>
              <div class="auto-task-cell">
                {{ roomNameListLabel(task.roomNames) }}
                <span>{{ task.roomNames.length }} 间教室</span>
              </div>
              <div class="auto-task-cell" :class="{ 'is-overdue': isTaskOverdue(task.nextRunAtUtc) }">
                {{ formatRelative(task.nextRunAtUtc, now.getTime()) }}
                <span>
                  {{ task.nextRunAtUtc ? formatDateTime(task.nextRunAtUtc) : '无计划时间' }}
                </span>
              </div>
              <div class="auto-task-cell">
                <span>{{ getWeekdayLabel(task.kind, task.weekdayMask) }}</span>
              </div>
              <div>
                <StatusPill :tone="task.enabled ? 'success' : 'neutral'" :label="task.enabled ? '已启用' : '已暂停'" dot />
              </div>
              <div class="auto-task-actions">
                <button type="button" class="btn btn-quiet btn-sm" title="查看执行记录" @click="toggleHistory(task)">
                  {{ openTaskKey === task.key ? '收起' : '记录' }}
                </button>
                <button v-if="canOperate" type="button" class="btn btn-quiet btn-sm" title="修改任务时间、范围与目标"
                  @click="startEdit(task)">
                  编辑
                </button>
                <button v-if="canOperate" type="button" class="btn btn-quiet btn-sm"
                  :disabled="stateBusyKey === task.key" :title="task.enabled ? '暂停后不再按计划执行，可随时恢复' : '按当前时间重新排定执行'"
                  @click="toggleTaskState(task)">
                  {{ task.enabled ? '暂停' : '恢复' }}
                </button>
                <button v-if="canOperate" type="button" class="btn btn-quiet btn-sm" title="测试任务，立即执行一次"
                  @click="testTask(task)">
                  测试
                </button>
                <button v-if="canOperate" type="button" class="btn btn-danger-quiet btn-sm" title="删除任务及其执行记录"
                  @click="requestDelete(task)">
                  删除
                </button>
              </div>
            </div>

            <section v-if="openTaskKey === task.key" class="execution-panel">
              <div class="execution-head">
                <span>执行记录</span>
                <button type="button" class="btn btn-ghost btn-sm" :disabled="historyLoadingKey === task.key"
                  @click="loadHistory(task, true)">
                  <UiIcon name="refresh" :size="13" />刷新
                </button>
              </div>
              <div v-if="historyLoadingKey === task.key" class="loading-inline">
                <span class="spinner"></span>正在读取执行记录…
              </div>
              <p v-else-if="historyError" class="execution-error" role="alert">{{ historyError }}</p>
              <template v-else-if="historyCache[task.key]?.length">
                <div v-for="execution in historyCache[task.key]" :key="execution.id" class="execution-row">
                  <StatusPill :tone="executionTone(execution.status)" :label="executionLabel(execution.status)" />
                  <span class="tabular">
                    {{ formatDateTime(execution.scheduledAtUtc) }}
                  </span>
                  <span>
                    <span v-if="execution.error" class="execution-error">
                      {{ execution.roomName }} · {{ execution.error }}
                    </span>
                    <template v-else>{{ execution.roomName }} · 数字控制指令已下发</template>
                  </span>
                  <span class="text-xs muted tabular">
                    {{
                      execution.completedAtUtc
                        ? formatClock(execution.completedAtUtc)
                        : '—'
                    }}
                  </span>
                </div>
              </template>
              <p v-else class="execution-empty">暂无执行记录。任务触发后会在此显示结果。</p>
            </section>
          </article>
        </ContextMenu>
      </div>
      <EmptyState v-else icon="calendar" title="没有符合条件的任务" description="调整筛选条件，或新建任务为教室控制点安排计划。" />


      <Teleport to="body">
        <div v-if="formOpen" class="dialog-overlay auto-form-overlay" @click.self="closeForm"
          @keydown.esc.stop.prevent="closeForm">
          <aside id="auto-form" class="panel auto-form" role="dialog" aria-modal="true"
            aria-labelledby="auto-form-title" tabindex="-1">
            <header class="panel-head">
              <div class="panel-head-copy">
                <h2 id="auto-form-title">{{ form.mode === 'edit' ? '修改执行计划' : '新建执行计划' }}</h2>
                <p class="panel-sub">一处配置即可覆盖多间教室的同名控制点。</p>
              </div>
              <button type="button" class="btn btn-quiet btn-sm" title="关闭表单" aria-label="关闭表单" @click="closeForm">
                <UiIcon name="x" :size="15" />
              </button>
            </header>

            <form v-if="schedulableRooms.length" class="panel-body" @submit.prevent="submitForm">
              <div class="field">
                教室（已选 {{ form.roomIds.length }} / {{ schedulableRooms.length }}）
                <div class="room-picker">
                  <label v-for="room in schedulableRooms" :key="room.id" class="room-option">
                    <input name="roomIds" type="checkbox" :checked="form.roomIds.includes(room.id)"
                      @change="toggleRoom(room.id)" />
                    <span class="room-option-copy">
                      <strong>{{ room.name }}</strong>
                      <span>{{ buildingOf(room) }} · {{ floorOf(room) }}</span>
                    </span>
                  </label>
                </div>
                <div class="room-picker-actions">
                  <button type="button" class="btn btn-quiet btn-sm" @click="selectAllRooms">全选</button>
                  <button type="button" class="btn btn-quiet btn-sm" @click="clearRooms">清空</button>
                </div>
              </div>
              <div class="form-section">
                <div class="field">
                  控制点（所选教室共有）
                  <SelectField v-model="form.joinName" :options="joinNameOptions" label="控制点" placeholder="选择控制点"
                    :disabled="!commonJoinNames.length" />
                </div>
                <span v-if="form.roomIds.length && !commonJoinNames.length" class="form-note is-warning">
                  所选教室没有同名控制点，请调整教室范围。
                </span>

                <label class="field">
                  任务名称
                  <input name="taskName" v-model="form.name" class="input" :maxlength="MAX_NAME_LENGTH"
                    placeholder="例如：工作日上课" required />
                  <span v-if="duplicateTaskName" class="form-note is-error">已存在同名任务，请换一个名称</span>
                </label>

                <div class="field">
                  重复方式
                  <div class="segmented" role="group" aria-label="重复方式">
                    <button v-for="kind in scheduleKinds" :key="kind.value" type="button"
                      :class="{ active: form.kind === kind.value }" @click="form.kind = kind.value">
                      {{ kind.label }}
                    </button>
                  </div>
                </div>

                <div v-if="form.kind === 'Once'" class="field">
                  执行日期与时间
                  <span v-if="timeZoneId" class="form-note">站点时区：{{ timeZoneId }}</span>
                  <div class="date-time-row">
                    <DateField v-model="form.runDate" label="执行日期" :clearable="false" class="run-date-field" />
                    <div class="time-selects" role="group" aria-label="执行时间">
                      <SelectField :model-value="String(form.runHour)" :options="hourOptions" label="执行小时"
                        @update:model-value="form.runHour = Number($event)" />
                      <span class="time-separator">:</span>
                      <SelectField :model-value="String(form.runMinute)" :options="minuteOptions" label="执行分钟"
                        @update:model-value="form.runMinute = Number($event)" />
                    </div>
                  </div>
                </div>
                <template v-else>
                  <div class="field">
                    本地执行时间
                    <span v-if="timeZoneId" class="form-note">站点时区：{{ timeZoneId }}</span>
                    <div class="time-selects" role="group" aria-label="本地执行时间">
                      <SelectField :model-value="String(form.localHour)" :options="hourOptions" label="执行小时"
                        @update:model-value="form.localHour = Number($event)" />
                      <span class="time-separator">:</span>
                      <SelectField :model-value="String(form.localMinute)" :options="minuteOptions" label="执行分钟"
                        @update:model-value="form.localMinute = Number($event)" />
                    </div>
                  </div>
                  <div class="field">
                    重复日
                    <div class="weekday-picker" role="group" aria-label="重复日">
                      <button v-for="day in weekdayOptions" :key="day.value" type="button" class="weekday"
                        :class="{ active: form.weekdays.includes(day.value) }"
                        :aria-pressed="form.weekdays.includes(day.value)" @click="toggleWeekday(day.value)">
                        {{ day.label }}
                      </button>
                    </div>
                  </div>
                </template>

                <p class="form-note">
                  覆盖 {{ selectedTargets.length }} 间教室，按服务器本地时间执行。
                  中控离线时会记为失败，不会自动补发。
                </p>
                <div class="form-actions is-start">
                  <button class="btn btn-primary"
                    :disabled="formBusy || !selectedTargets.length || !!duplicateTaskName">
                    {{ formBusy ? '正在保存…' : form.mode === 'edit' ? '保存' : '创建' }}
                  </button>
                  <button v-if="form.mode === 'edit'" type="button" class="btn btn-quiet" @click="closeForm">
                    取消
                  </button>
                </div>
              </div>
            </form>

            <EmptyState v-else icon="connection" title="还没有可排程的控制点" description="先在配置中为教室接入中控并添加控制点。" />
          </aside>
        </div>
      </Teleport>
    </div>

    <span v-if="deleteBusy" class="sr-only" role="status">正在删除任务</span>
  </div>
</template>
