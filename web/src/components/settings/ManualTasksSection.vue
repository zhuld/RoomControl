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
  type CurrentUser,
  type ManualTask,
  type ManualTaskExecution,
  type Room,
} from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 手动任务面板：配置总览按钮覆盖的教室与控制点，并查看每次批量下发的结果。
// rooms 为全部教室及其中控控制点；manualTasks 为已配置的手动任务；currentUser 决定是否可编辑（观看员只读）；
// selectedRoomId 是操作台当前选中的教室，新建任务时默认带入。
const props = defineProps<{
  rooms: Room[]
  manualTasks: ManualTask[]
  currentUser: CurrentUser | null
  selectedRoomId: string
}>()

const emit = defineEmits<{
  changed: []
  notify: [payload: { message: string; isError: boolean }]
}>()

// taskQuery/roomFilter 为列表搜索与教室筛选条件；openTaskId 控制当前展开执行记录的任务；
// historyCache 按任务 ID 缓存执行记录，historyLoadingId/historyError 描述请求状态。
const taskQuery = ref('')
const roomFilter = ref('')
const openTaskId = ref('')
const historyCache = reactive<Record<string, ManualTaskExecution[]>>({})
const historyLoadingId = ref('')
const historyError = ref('')

// 拖拽排序只在本地调整顺序，保存成功后由父组件重新拉取同一顺序。
const orderedTasks = ref<ManualTask[]>([])
// draggingTaskId 记录拖拽中的任务，dragOverTaskId 用于目标高亮；拖拽期间忽略父级列表刷新。
const draggingTaskId = ref('')
const dragOverTaskId = ref('')

// 父级 manualTasks 更新时同步本地顺序，但拖拽过程中不覆盖用户正在调整的序列。
watch(
  () => props.manualTasks,
  (tasks) => {
    if (draggingTaskId.value) return
    orderedTasks.value = [...tasks]
  },
  { immediate: true },
)

// formOpen 控制悬浮表单；formBusy 用于保存/测试请求，deleteBusy 用于删除中的读屏提示。
const formOpen = ref(false)
const formBusy = ref(false)
const deleteBusy = ref(false)

// 新建/编辑共用的任务表单：mode 区分模式，editingId/version 用于更新与并发校验；
// roomIds 为覆盖教室，joinName 为按名称跨教室对齐的控制点。
const form = reactive({
  mode: 'create' as 'create' | 'edit',
  editingId: '',
  roomIds: [] as string[],
  joinName: '',
  name: '',
  confirmBeforeRun: true,
  version: 0,
})

const confirmAction = useConfirm({ actionLabel: '确认执行' })

// 观看员只读：不能拖拽排序、编辑、测试或删除任务；管理员和操作员可操作。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')

// 手动任务名称唯一；编辑时排除自身，避免未改动的名称被判为冲突。
const duplicateTaskName = computed(() => {
  const name = form.name.trim()
  if (!name) return null
  return props.manualTasks.find((task) => task.id !== form.editingId && task.name === name) ?? null
})

// 复用定时任务的教室选择逻辑：schedulableRooms 为已接入中控且有控制点的教室；
// roomOptions 为任务中出现过的教室名去重排序；commonJoinNames 为已选教室共有的控制点名称；
// selectedTargets 为各已选教室中与当前 joinName 同名的控制点，用于生成手动任务的 joinMappingIds。
const { schedulableRooms, roomOptions, commonJoinNames, selectedTargets, toggleRoom, selectAllRooms, clearRooms } =
  useRoomSelection(
    props,
    form,
    computed(() => props.manualTasks.flatMap((task) => task.targets.map((target) => target.roomName))),
  )

const roomFilterOptions = computed(() => [
  { value: '', label: '全部教室' },
  ...roomOptions.value.map((room) => ({ value: room, label: room })),
])
const joinNameOptions = computed(() => commonJoinNames.value.map((name) => ({ value: name, label: name })))

// 列表筛选：先按教室（任一目标教室匹配），再按关键字匹配任务名、控制点名或目标教室名。
const filteredTasks = computed(() => {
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

// 把任务覆盖的教室名称列表格式化为可读摘要（过长时由工具函数截断）。
function taskRoomsLabel(task: ManualTask) {
  return roomNameListLabel(task.targets.map((target) => target.roomName))
}

// 重置为新建模式并默认选中第一个共同控制点；教室选择由 useRoomSelection 同步修正。
function resetForm() {
  form.mode = 'create'
  form.editingId = ''
  form.name = ''
  form.confirmBeforeRun = true
  form.version = 0
  form.joinName = commonJoinNames.value[0] ?? ''
}

// 打开新建表单，并在 nextTick 后聚焦面板容器便于键盘操作。
function openCreate() {
  resetForm()
  formOpen.value = true
  void nextTick(() => document.getElementById('manual-form')?.focus())
}

function closeForm() {
  formOpen.value = false
  resetForm()
}

// 表单是悬浮对话框：Esc 随时可关闭，焦点移入面板以便键盘操作。
function onEscape(event: KeyboardEvent) {
  if (event.key !== 'Escape' || !formOpen.value) return
  event.stopPropagation()
  closeForm()
}

// 表单打开时才注册 Esc 监听，避免与其他弹窗/页面快捷键冲突。
watch(formOpen, (open) => {
  if (open) window.addEventListener('keydown', onEscape)
  else window.removeEventListener('keydown', onEscape)
})

onBeforeUnmount(() => window.removeEventListener('keydown', onEscape))

// 提交手动任务：依次校验教室范围、共同控制点、名称非空与重名，按模式选择 POST/PUT。
async function submitForm() {
  if (!form.roomIds.length) {
    emit('notify', { message: '请至少选择一间教室。', isError: true })
    return
  }
  if (!form.joinName || !selectedTargets.value.length) {
    emit('notify', { message: '所选教室没有同名控制点，请调整教室范围。', isError: true })
    return
  }
  if (!form.name.trim()) {
    emit('notify', { message: '请填写任务名称。', isError: true })
    return
  }
  if (duplicateTaskName.value) {
    emit('notify', {
      message: `手动任务「${duplicateTaskName.value.name}」已存在，请使用其他名称。`,
      isError: true,
    })
    return
  }

  const body = {
    joinMappingIds: selectedTargets.value.map((join) => join.id),
    name: form.name.trim(),
    confirmBeforeRun: form.confirmBeforeRun,
    version: form.mode === 'edit' ? form.version : undefined,
  }
  const editing = form.mode === 'edit' && form.editingId
  formBusy.value = true
  try {
    await request(editing ? `/api/manual-tasks/${form.editingId}` : '/api/manual-tasks', {
      method: editing ? 'PUT' : 'POST',
      body: JSON.stringify(body),
    })
    emit('notify', {
      message: editing
        ? `手动任务「${body.name}」已更新`
        : `手动任务「${body.name}」已创建，覆盖 ${body.joinMappingIds.length} 间教室`,
      isError: false,
    })
    resetForm()
    formOpen.value = false
    emit('changed')
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    formBusy.value = false
  }
}

// 进入编辑模式并回填任务的目标教室、控制点、名称、确认设置与版本号。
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

// 删除任务及其全部执行记录：确认后按 version 发起删除，清理本地缓存并通知父级。
async function requestDelete(task: ManualTask) {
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
    emit('notify', { message: `手动任务「${task.name}」已删除`, isError: false })
    emit('changed')
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    deleteBusy.value = false
  }
}

async function copyValue(value: string, label: string) {
  emit('notify', await copyTextNotice(value, label))
}
// 测试执行任务：立即向目标教室下发一次指令，结果由总览页/执行记录展示。
async function testTask(task: ManualTask) {
  if (!(await confirmAction(`确定要测试任务「${task.name}」吗？\n此操作将向选中的教室下发控制指令。`))) return
  const taskId = task.id
  if (!taskId) {
    emit('notify', { message: '无法获取任务ID', isError: true })
    return
  }
  formBusy.value = true
  try {
    await request(`/api/manual-tasks/${taskId}/run`, { method: 'POST' })
    emit('notify', { message: `任务「${task.name}」测试执行已触发`, isError: false })
  } catch (error) {
    emit('notify', { message: toErrorMessage(error), isError: true })
  } finally {
    formBusy.value = false
  }
}
// 任务行的右键菜单：查看/收起记录、编辑、复制名称或目标教室、测试、删除；观看员禁用编辑与删除。
function taskMenuItems(task: ManualTask): MenuItem[] {
  return [
    {
      key: 'history',
      label: openTaskId.value === task.id ? '收起执行记录' : '查看执行记录',
      icon: 'clock',
      onSelect: () => void toggleHistory(task),
    },
    {
      key: 'edit',
      label: '编辑任务',
      icon: 'edit',
      disabled: !canOperate.value,
      onSelect: () => startEdit(task),
    },
    {
      key: 'copy',
      label: '复制任务名称',
      icon: 'copy',
      onSelect: () => copyValue(task.name, '任务名称'),
    },
    {
      key: 'copy-targets',
      label: '复制目标教室',
      icon: 'room',
      onSelect: () => copyValue(taskRoomsLabel(task), '目标教室'),
    },
    {
      key: 'test',
      label: '测试任务',
      icon: 'play',
      onSelect: () => void testTask(task),
    },
    menuSeparator('sep-delete'),
    {
      key: 'delete',
      label: '删除任务',
      icon: 'x',
      danger: true,
      disabled: !canOperate.value,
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

// dragover 时仅允许非来源任务作为放置目标并高亮，同时清除浏览器默认禁止放置的限制。
function dragTaskOver(event: DragEvent, task: ManualTask) {
  if (!draggingTaskId.value || draggingTaskId.value === task.id) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  dragOverTaskId.value = task.id
}

function clearTaskDragOver(task: ManualTask) {
  if (dragOverTaskId.value === task.id) dragOverTaskId.value = ''
}

function endTaskDrag() {
  draggingTaskId.value = ''
  dragOverTaskId.value = ''
}

// 放置时把来源任务移动到目标位置，本地立即生效并异步保存顺序；失败回滚。
function dropTask(event: DragEvent, target: ManualTask) {
  event.preventDefault()
  const sourceId = draggingTaskId.value
  endTaskDrag()
  if (!sourceId || sourceId === target.id) return

  const previous = [...orderedTasks.value]
  const tasks = [...previous]
  // 拖动到任意可见任务的位置即可；被筛选隐藏的任务保持相对顺序。
  const from = tasks.findIndex((task) => task.id === sourceId)
  const to = tasks.findIndex((task) => task.id === target.id)
  if (from < 0 || to < 0) return

  tasks.splice(to, 0, tasks.splice(from, 1)[0])
  orderedTasks.value = tasks
  void saveTaskOrder(previous)
}

// 保存任务顺序：提交完整 taskIds 列表，成功后通知父级刷新；失败恢复拖拽前顺序。
async function saveTaskOrder(previous: ManualTask[]) {
  try {
    await request('/api/manual-tasks/order', {
      method: 'PUT',
      body: JSON.stringify({ taskIds: orderedTasks.value.map((task) => task.id) }),
    })
    emit('notify', { message: '手动任务顺序已更新', isError: false })
    emit('changed')
  } catch (error) {
    // 保存失败时恢复拖拽前的顺序，避免界面与服务端不一致。
    orderedTasks.value = previous
    emit('notify', { message: toErrorMessage(error), isError: true })
  }
}

// 读取任务执行记录：默认命中缓存跳过请求，force=true 时强制刷新；错误写入 historyError。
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

// 展开/收起某任务的执行记录；展开时按需加载。
async function toggleHistory(task: ManualTask) {
  if (openTaskId.value === task.id) {
    openTaskId.value = ''
    return
  }
  openTaskId.value = task.id
  await loadHistory(task)
}

// 批量执行结果状态映射：全部成功/部分失败/全部失败/其他（进行中或未知）。
function executionTone(status: string) {
  if (status === 'Succeeded') return 'success' as const
  if (status === 'Partial') return 'warning' as const
  if (status === 'Failed') return 'danger' as const
  return 'info' as const
}

// 执行状态的中文展示文案。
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
