import { computed, watch, type ComputedRef } from 'vue'
import type { JoinMapping, Room } from '../types'
import { collator } from './rooms'

// 选择器依赖的教室列表与当前选中教室。
interface SelectionOwner {
  // 全部可选教室来源。
  rooms: Room[]
  // 当前处于操作态选中的教室 ID，用于新建任务时默认选中。
  selectedRoomId: string
}

// 任务表单中与教室范围和控制点相关的字段。
interface SelectionForm {
  // create 时跟随当前选中教室，edit 时不自动改动已有选择。
  mode: 'create' | 'edit'
  // 已选择的教室 ID 列表。
  roomIds: string[]
  // 选中的控制点名称（按名称跨教室对齐）。
  joinName: string
}

/** 定时任务与手动任务共用的教室范围选择：只允许有控制点的教室，控制点按名称对齐。 */
export function useRoomSelection(
  // 提供教室来源与当前选中教室。
  owner: SelectionOwner,
  // 读写表单中的教室范围与控制点名称。
  form: SelectionForm,
  // 当前任务中涉及的教室名称集合，用于生成提示/选项。
  taskRoomNames: ComputedRef<string[]>,
) {
  // 可调度教室：必须已配置中控且至少有一个控制点。
  const schedulableRooms = computed(() =>
    owner.rooms.filter((room) => room.controller && room.controller.joins.length > 0),
  )

  // 任务中出现的教室名称去重并排序，用于筛选或展示。
  const roomOptions = computed(() => [...new Set(taskRoomNames.value)].sort(collator.compare))

  // 当前已选中的可调度教室。
  const selectedRooms = computed(() =>
    schedulableRooms.value.filter((room) => form.roomIds.includes(room.id)),
  )

  // 所有已选教室共同拥有的控制点名称，按名称对齐并排序。
  const commonJoinNames = computed(() => {
    const rooms = selectedRooms.value
    if (!rooms.length) return []
    // 以第一间教室的控制点为候选，再筛选其余教室也都存在的名称。
    const [first, ...rest] = rooms
    const names = (first.controller?.joins ?? []).map((join) => join.name)
    return names
      .filter((name) => rest.every((room) => room.controller?.joins.some((join) => join.name === name)))
      .sort(collator.compare)
  })

  // 每个已选教室中与 form.joinName 同名的控制点映射。
  const selectedTargets = computed(() =>
    selectedRooms.value
      .map((room) => room.controller?.joins.find((join) => join.name === form.joinName))
      .filter((join): join is JoinMapping => Boolean(join)),
  )

  // 剔除已失效的教室选择；若选择为空则回退到当前选中教室或第一间可用教室。
  function ensureRoomSelection() {
    const available = schedulableRooms.value
    form.roomIds = form.roomIds.filter((roomId) => available.some((room) => room.id === roomId))
    if (form.roomIds.length) return
    const initial = available.find((room) => room.id === owner.selectedRoomId) ?? available[0]
    form.roomIds = initial ? [initial.id] : []
  }

  // 切换某间教室的选中状态。
  function toggleRoom(roomId: string) {
    form.roomIds = form.roomIds.includes(roomId)
      ? form.roomIds.filter((value) => value !== roomId)
      : [...form.roomIds, roomId]
  }

  // 全选所有可调度教室。
  function selectAllRooms() {
    form.roomIds = schedulableRooms.value.map((room) => room.id)
  }

  // 清空教室选择。
  function clearRooms() {
    form.roomIds = []
  }

  // 新建任务时跟随操作态选中的教室；编辑任务时保留原有选择。
  watch(
    () => owner.selectedRoomId,
    (roomId) => {
      if (form.mode === 'edit' || !roomId) return
      if (schedulableRooms.value.some((room) => room.id === roomId)) form.roomIds = [roomId]
    },
    { immediate: true },
  )

  // 教室列表或中控配置变化时修正已选范围。
  watch(schedulableRooms, ensureRoomSelection, { immediate: true })

  // 共同控制点变化时，若当前控制点不再可选则回退到第一个可用名称。
  watch(
    commonJoinNames,
    (names) => {
      if (!names.includes(form.joinName)) form.joinName = names[0] ?? ''
    },
    { immediate: true },
  )

  return {
    schedulableRooms,
    roomOptions,
    commonJoinNames,
    selectedTargets,
    toggleRoom,
    selectAllRooms,
    clearRooms,
  }
}
