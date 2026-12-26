<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { copyTextNotice } from '../../lib/clipboard'
import { useConfirm } from '../../lib/confirm'
import { formatDateTime } from '../../lib/format'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import { buildingOf, floorOf, roomNameListLabel } from '../../lib/rooms'
import { useRoomSelection } from '../../lib/roomSelection'
import {
  MAX_NAME_LENGTH,
  // CurrentUser 类型：限定Current User可用的数据形状或取值。
  type CurrentUser,
  // ManualTask 类型：限定Manual Task可用的数据形状或取值。
  type ManualTask,
  // ManualTaskExecution 类型：限定Manual Task Execution可用的数据形状或取值。
  type ManualTaskExecution,
  // Room 类型：限定Room可用的数据形状或取值。
  type Room,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 手动任务面板：配置总览按钮覆盖的教室与控制点，并查看每次批量下发的结果。
const props = defineProps<{
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // manualTasks 字段：存放manual Tasks对应的状态、配置或业务数据。
  manualTasks: ManualTask[]
  // currentUser 字段：存放current User对应的状态、配置或业务数据。
  currentUser: CurrentUser | null
  // selectedRoomId 字段：存放关联对象的唯一标识。
  selectedRoomId: string
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // changed 字段：存放changed对应的状态、配置或业务数据。
  changed: []
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
}>()

// taskQuery 常量：保存用户输入的筛选条件。
const taskQuery = ref('')
// roomFilter 常量：保存用户输入的筛选条件。
const roomFilter = ref('')
// openTaskId 常量：保存关联对象的唯一标识。
const openTaskId = ref('')
// historyCache 常量：保存history Cache的当前状态或计算值。
const historyCache = reactive<Record<string, ManualTaskExecution[]>>({})
// historyLoadingId 常量：保存关联对象的唯一标识。
const historyLoadingId = ref('')
// historyError 常量：保存当前操作或请求的错误提示。
const historyError = ref('')

// 拖拽排序只在本地调整顺序，保存成功后由父组件重新拉取同一顺序。
const orderedTasks = ref<ManualTask[]>([])
// draggingTaskId 常量：保存关联对象的唯一标识。
const draggingTaskId = ref('')
// dragOverTaskId 常量：保存关联对象的唯一标识。
const dragOverTaskId = ref('')

watch(
  () => props.manualTasks,
  (tasks) => {
    if (draggingTaskId.value) return
    orderedTasks.value = [...tasks]
  },
  { immediate: true },
)

// formOpen 常量：表示对应条件是否成立或功能是否启用。
const formOpen = ref(false)
// formBusy 常量：表示对应条件是否成立或功能是否启用。
const formBusy = ref(false)
// deleteBusy 常量：表示对应条件是否成立或功能是否启用。
const deleteBusy = ref(false)

// form 常量：保存form的当前状态或计算值。
const form = reactive({
  // mode 字段：存放mode对应的状态、配置或业务数据。
  mode: 'create' as 'create' | 'edit',
  // editingId 字段：存放关联对象的唯一标识。
  editingId: '',
  // roomIds 字段：存放room Ids对应的状态、配置或业务数据。
  roomIds: [] as string[],
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: '',
  // name 字段：存放name对应的状态、配置或业务数据。
  name: '',
  // confirmBeforeRun 字段：存放confirm Before Run对应的状态、配置或业务数据。
  confirmBeforeRun: true,
  // version 字段：存放version对应的状态、配置或业务数据。
  version: 0,
})

// confirmAction 常量：保存confirm Action的当前状态或计算值。
const confirmAction = useConfirm({ actionLabel: '确认执行' })

// canOperate 常量：表示对应条件是否成立或功能是否启用。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')

// 手动任务名称唯一；编辑时排除自身，避免未改动的名称被判为冲突。
const duplicateTaskName = computed(() => {
  // name 常量：保存name的当前状态或计算值。
  const name = form.name.trim()
  if (!name) return null
  return props.manualTasks.find((task) => task.id !== form.editingId && task.name === name) ?? null
})

// schedulableRooms、roomOptions、commonJoinNames、selectedTargets、toggleRoom、selectAllRooms、clearRooms 常量：分别保存解构或声明所得的字段或状态。
const { schedulableRooms, roomOptions, commonJoinNames, selectedTargets, toggleRoom, selectAllRooms, clearRooms } =
  useRoomSelection(
    props,
    form,
    computed(() => props.manualTasks.flatMap((task) => task.targets.map((target) => target.roomName))),
  )

// roomFilterOptions 常量：保存界面选项及展示元数据。
const roomFilterOptions = computed(() => [
  { value: '', label: '全部教室' },
  ...roomOptions.value.map((room) => ({ value: room, label: room })),
])
// joinNameOptions 常量：保存界面选项及展示元数据。
const joinNameOptions = computed(() => commonJoinNames.value.map((name) => ({ value: name, label: name })))

// filteredTasks 常量：保存待展示或处理的对象集合。
const filteredTasks = computed(() => {
  // query 常量：保存用户输入的筛选条件。
  const query = taskQuery.value.trim().toLocaleLowerCase()
  return orderedTasks.value.filter((task) => {
    if (roomFilter.value && !task.targets.some((target) => target.roomName === roomFilter.value)) {
      return false
    }
    if (!query) return true
    return `${task.name} ${task.joinName} ${task.targets.map((target) => target.roomName).join(' ')}`
      .toLocaleLowerCase()
      .includes(query)
  })
})

// taskRoomsLabel：处理与task Rooms Label相关的输入并更新或返回调用方所需状态。
function taskRoomsLabel(task: ManualTask) {
  return roomNameListLabel(task.targets.map((target) => target.roomName))
}

// resetForm：处理与reset Form相关的输入并更新或返回调用方所需状态。
function resetForm() {
  form.mode = 'create'
  form.editingId = ''
  form.name = ''
  form.confirmBeforeRun = true
  form.version = 0
  form.joinName = commonJoinNames.value[0] ?? ''
}

// openCreate：处理与open Create相关的输入并更新或返回调用方所需状态。
function openCreate() {
  // resetForm 方法：执行该对象的reset Form操作并更新或返回所需状态。
  resetForm()
  formOpen.value = true
  void nextTick(() => document.getElementById('manual-form')?.focus())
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
      message: `手动任务「${duplicateTaskName.value.name}」已存在，请使用其他名称。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: true,
    })
    return
  }

  // body 常量：保存body的当前状态或计算值。
  const body = {
    // joinMappingIds 字段：存放join Mapping Ids对应的状态、配置或业务数据。
    joinMappingIds: selectedTargets.value.map((join) => join.id),
    // name 字段：存放name对应的状态、配置或业务数据。
    name: form.name.trim(),
    // confirmBeforeRun 字段：存放confirm Before Run对应的状态、配置或业务数据。
    confirmBeforeRun: form.confirmBeforeRun,
    // version 字段：存放version对应的状态、配置或业务数据。
    version: form.mode === 'edit' ? form.version : undefined,
  }
  // editing 常量：保存editing的当前状态或计算值。
  const editing = form.mode === 'edit' && form.editingId
  formBusy.value = true
  try {
    await request(editing ? `/api/manual-tasks/${form.editingId}` : '/api/manual-tasks', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: editing ? 'PUT' : 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify(body),
    })
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: editing
        ? `手动任务「${body.name}」已更新`
        : `手动任务「${body.name}」已创建，覆盖 ${body.joinMappingIds.length} 间教室`,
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
function startEdit(task: ManualTask) {
  formOpen.value = true
  form.mode = 'edit'
  form.editingId = task.id
  form.roomIds = task.targets
    .map((target) => target.roomId)
    .filter((roomId): roomId is string => Boolean(roomId))
  form.joinName = task.joinName
  form.name = task.name
  form.confirmBeforeRun = task.confirmBeforeRun
  form.version = task.version
  void nextTick(() => document.getElementById('manual-form')?.focus())
}

// requestDelete：处理与request Delete相关的输入并更新或返回调用方所需状态。
async function requestDelete(task: ManualTask) {
  // confirmed 常量：保存confirmed的当前状态或计算值。
  const confirmed = await confirmAction(
    `删除「${task.name}」将移除 ${task.targets.length} 间教室的目标与全部执行记录，此操作不可撤销。`,
    { title: '删除手动任务', actionLabel: '确认删除', tone: 'danger' },
  )
  if (!confirmed) return
  deleteBusy.value = true
  try {
    await request(`/api/manual-tasks/${task.id}?version=${task.version}`, { method: 'DELETE' })
    if (form.editingId === task.id) closeForm()
    historyCache[task.id] = []
    openTaskId.value = ''
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: `手动任务「${task.name}」已删除`, isError: false })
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
async function testTask(task: ManualTask) {
  if (!(await confirmAction(`确定要测试任务「${task.name}」吗？\n此操作将向选中的教室下发控制指令。`))) return
  // taskId 常量：保存关联对象的唯一标识。
  const taskId = task.id
  if (!taskId) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '无法获取任务ID', isError: true })
    return
  }
  formBusy.value = true
  try {
    await request(`/api/manual-tasks/${taskId}/run`, { method: 'POST' })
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
function taskMenuItems(task: ManualTask): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'history',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: openTaskId.value === task.id ? '收起执行记录' : '查看执行记录',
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
      key: 'copy-targets',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制目标教室',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'room',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => copyValue(taskRoomsLabel(task), '目标教室'),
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

// 拖动任务名称调整顺序；放开时把完整顺序提交给服务端，总览按钮同步变化。
function startTaskDrag(event: DragEvent, task: ManualTask) {
  draggingTaskId.value = task.id
  dragOverTaskId.value = ''
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('text/plain', task.id)
  }
}

// dragTaskOver：处理与drag Task Over相关的输入并更新或返回调用方所需状态。
function dragTaskOver(event: DragEvent, task: ManualTask) {
  if (!draggingTaskId.value || draggingTaskId.value === task.id) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  dragOverTaskId.value = task.id
}

// clearTaskDragOver：清空相应状态、选择或提示。
function clearTaskDragOver(task: ManualTask) {
  if (dragOverTaskId.value === task.id) dragOverTaskId.value = ''
}

// endTaskDrag：处理与end Task Drag相关的输入并更新或返回调用方所需状态。
function endTaskDrag() {
  draggingTaskId.value = ''
  dragOverTaskId.value = ''
}

// dropTask：处理与drop Task相关的输入并更新或返回调用方所需状态。
function dropTask(event: DragEvent, target: ManualTask) {
  event.preventDefault()
  // sourceId 常量：保存关联对象的唯一标识。
  const sourceId = draggingTaskId.value
  // endTaskDrag 方法：执行该对象的end Task Drag操作并更新或返回所需状态。
  endTaskDrag()
  if (!sourceId || sourceId === target.id) return

  // previous 常量：保存previous的当前状态或计算值。
  const previous = [...orderedTasks.value]
  // tasks 常量：保存待展示或处理的对象集合。
  const tasks = [...previous]
  // 拖动到任意可见任务的位置即可；被筛选隐藏的任务保持相对顺序。
  const from = tasks.findIndex((task) => task.id === sourceId)
  // to 常量：保存to的当前状态或计算值。
  const to = tasks.findIndex((task) => task.id === target.id)
  if (from < 0 || to < 0) return

  tasks.splice(to, 0, tasks.splice(from, 1)[0])
  orderedTasks.value = tasks
  void saveTaskOrder(previous)
}

// saveTaskOrder：处理与save Task Order相关的输入并更新或返回调用方所需状态。
async function saveTaskOrder(previous: ManualTask[]) {
  try {
    await request('/api/manual-tasks/order', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ taskIds: orderedTasks.value.map((task) => task.id) }),
    })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '手动任务顺序已更新', isError: false })
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('changed')
  } catch (error) {
    // 保存失败时恢复拖拽前的顺序，避免界面与服务端不一致。
    orderedTasks.value = previous
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: toErrorMessage(error), isError: true })
  }
}

// loadHistory：读取所需数据并返回调用方需要的结果。
async function loadHistory(task: ManualTask, force = false) {
  if (!force && historyCache[task.id]) return
  historyLoadingId.value = task.id
  historyError.value = ''
  try {
    historyCache[task.id] = await readJson<ManualTaskExecution[]>(
      `/api/manual-tasks/${task.id}/executions`,
    )
  } catch (error) {
    historyError.value = toErrorMessage(error)
  } finally {
    historyLoadingId.value = ''
  }
}

// toggleHistory：切换相应状态并更新派生界面。
async function toggleHistory(task: ManualTask) {
  if (openTaskId.value === task.id) {
    openTaskId.value = ''
    return
  }
  openTaskId.value = task.id
  await loadHistory(task)
}

// executionTone：处理与execution Tone相关的输入并更新或返回调用方所需状态。
function executionTone(status: string) {
  if (status === 'Succeeded') return 'success' as const
  if (status === 'Partial') return 'warning' as const
  if (status === 'Failed') return 'danger' as const
  return 'info' as const
}

// executionLabel：处理与execution Label相关的输入并更新或返回调用方所需状态。
function executionLabel(status: string) {
  if (status === 'Succeeded') return '全部成功'
  if (status === 'Partial') return '部分失败'
  if (status === 'Failed') return '全部失败'
  return status
}
</script>

<template>
  <div class="workspace-inner">
    <div class="automation-layout">
      <div class="panel-toolbar">
        <div class="auto-toolbar-left">
          <div class="search-field">
            <UiIcon name="search" :size="15" />
            <input name="manualTaskQuery" v-model="taskQuery" class="input" type="search" placeholder="搜索任务/教室"
              aria-label="搜索手动任务" />
          </div>
          <SelectField v-model="roomFilter" class="auto-room-filter" :options="roomFilterOptions" label="按教室筛选" />
        </div>

        <div class="auto-toolbar-right">
          <span class="text-xs muted">{{ filteredTasks.length }} / {{ manualTasks.length }}</span>
          <button type="button" class="btn btn-primary btn-sm" @click="openCreate">
            <UiIcon name="plus" :size="14" />新建任务
          </button>
        </div>
      </div>
      <div class="main-table-head manual-task">
        <div>任务名称</div>
        <div>教室</div>
        <div>控制点</div>
        <div>执行确认</div>
        <div class="table-actions">操作</div>
      </div>

      <div v-if="filteredTasks.length" class="table-wrap room-table-wrap">
        <ContextMenu v-for="task in filteredTasks" :key="task.id" :items="taskMenuItems(task)"
          :label="`手动任务 ${task.name} 快捷操作`">
          <article :id="`manual-task-${task.id}`" class="auto-task"
            :class="{ 'is-dragging': draggingTaskId === task.id, 'is-drag-over': dragOverTaskId === task.id }"
            @dragover="dragTaskOver($event, task)" @dragleave="clearTaskDragOver(task)" @drop="dropTask($event, task)">
            <div class="main-table-body manual-task">
              <div class="auto-task-title" :class="{ 'is-sortable': canOperate }" :draggable="canOperate"
                :title="canOperate ? '拖动调整总览按钮顺序' : undefined" @dragstart="startTaskDrag($event, task)"
                @dragend="endTaskDrag">
                <span v-if="canOperate" class="auto-task-grip" aria-hidden="true">
                  <UiIcon name="drag" :size="14" />
                </span>
                <strong>{{ task.name }}</strong>
                <span>手动按钮 · {{ task.joinName }}</span>
              </div>
              <div class="auto-task-cell">
                {{ taskRoomsLabel(task) }}
                <span>{{ task.targets.length }} 间教室</span>
              </div>
              <div class="auto-task-cell">
                {{ task.joinName }}
              </div>
              <div>
                <StatusPill :tone="task.confirmBeforeRun ? 'info' : 'neutral'"
                  :label="task.confirmBeforeRun ? '需确认' : '直接执行'" />
              </div>
              <div class="auto-task-actions">
                <button type="button" class="btn btn-quiet btn-sm" title="查看执行记录" @click="toggleHistory(task)">
                  {{ openTaskId === task.id ? '收起' : '记录' }}
                </button>
                <button v-if="canOperate" type="button" class="btn btn-quiet btn-sm" title="修改教室范围与确认设置"
                  @click="startEdit(task)">
                  编辑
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

            <section v-if="openTaskId === task.id" class="execution-panel">
              <div class="execution-head">
                <span>执行记录</span>
                <button type="button" class="btn btn-ghost btn-sm" :disabled="historyLoadingId === task.id"
                  @click="loadHistory(task, true)">
                  <UiIcon name="refresh" :size="13" />刷新
                </button>
              </div>
              <div v-if="historyLoadingId === task.id" class="loading-inline">
                <span class="spinner"></span>正在读取执行记录…
              </div>
              <p v-else-if="historyError" class="execution-error" role="alert">{{ historyError }}</p>
              <template v-else-if="historyCache[task.id]?.length">
                <div v-for="execution in historyCache[task.id]" :key="execution.id" class="execution-row">
                  <StatusPill :tone="executionTone(execution.status)" :label="executionLabel(execution.status)" />
                  <span class="tabular">{{ formatDateTime(execution.startedAtUtc) }}</span>
                  <span>
                    <span v-if="execution.error" class="execution-error">{{ execution.error }}</span>
                    <template v-else>
                      成功 {{ execution.succeededCount }} 间 · 失败 {{ execution.failedCount }} 间
                    </template>
                  </span>
                  <span class="text-xs muted tabular">
                    {{ execution.completedAtUtc ? formatDateTime(execution.completedAtUtc) : '—' }}
                  </span>
                </div>
              </template>
              <p v-else class="execution-empty">暂无执行记录。点击系统总览上的按钮后，这里会显示结果。</p>
            </section>
          </article>
        </ContextMenu>
      </div>

      <EmptyState v-else icon="bolt" title="没有符合条件的手动任务" description="调整筛选条件，或新建任务把多间教室的同名控制点聚合为一个总览按钮。" />
    </div>

    <Teleport to="body">
      <div v-if="formOpen" class="dialog-overlay auto-form-overlay" @click.self="closeForm"
        @keydown.esc.stop.prevent="closeForm">
        <aside id="manual-form" class="panel auto-form" role="dialog" aria-modal="true"
          aria-labelledby="manual-form-title" tabindex="-1">
          <header class="panel-head">
            <div class="panel-head-copy">
              <h2 id="manual-form-title">{{ form.mode === 'edit' ? '修改手动任务' : '新建手动任务' }}</h2>
              <p class="panel-sub">任务创建后会在系统总览显示为一个执行按钮。</p>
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
            <div>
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
                <input name="manualTaskName" v-model="form.name" class="input" :maxlength="MAX_NAME_LENGTH"
                  placeholder="例如：全场上课" required />
                <span v-if="duplicateTaskName" class="form-note is-error">已存在同名任务，请换一个名称</span>
              </label>

              <label class="checkbox">
                <input name="confirmBeforeRun" v-model="form.confirmBeforeRun" type="checkbox" />
                执行前要求二次确认
              </label>

              <p class="form-note">
                覆盖 {{ selectedTargets.length }} 间教室；点击总览按钮时同时下发。
                中控离线会记为失败，失败原因保存在执行记录中。
              </p>
              <div class="form-actions is-start">
                <button class="btn btn-primary" :disabled="formBusy || !selectedTargets.length || !!duplicateTaskName">
                  {{ formBusy ? '正在保存…' : form.mode === 'edit' ? '保存' : '创建' }}
                </button>
                <button v-if="form.mode === 'edit'" type="button" class="btn btn-quiet" @click="closeForm">
                  取消
                </button>
              </div>
            </div>
          </form>

          <EmptyState v-else icon="connection" title="还没有可配置的控制点" description="先在配置中为教室接入中控并添加控制点。" />
        </aside>
      </div>
    </Teleport>
  </div>

  <span v-if="deleteBusy" class="sr-only" role="status">正在删除手动任务</span>
</template>
