import { computed, watch, type ComputedRef } from 'vue'
import type { JoinMapping, Room } from '../types'
import { collator } from './rooms'

// SelectionOwner 接口：约束Selection Owner所需的数据结构及字段类型。
interface SelectionOwner {
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // selectedRoomId 字段：存放关联对象的唯一标识。
  selectedRoomId: string
}

// SelectionForm 接口：约束Selection Form所需的数据结构及字段类型。
interface SelectionForm {
  // mode 字段：存放mode对应的状态、配置或业务数据。
  mode: 'create' | 'edit'
  // roomIds 字段：存放room Ids对应的状态、配置或业务数据。
  roomIds: string[]
  // joinName 字段：存放join Name对应的状态、配置或业务数据。
  joinName: string
}

/** 定时任务与手动任务共用的教室范围选择：只允许有控制点的教室，控制点按名称对齐。 */
export function useRoomSelection(
  // owner 字段：存放owner对应的状态、配置或业务数据。
  owner: SelectionOwner,
  // form 字段：存放form对应的状态、配置或业务数据。
  form: SelectionForm,
  // taskRoomNames 字段：存放供界面展示或处理的集合。
  taskRoomNames: ComputedRef<string[]>,
) {
  // schedulableRooms 常量：保存待展示或处理的对象集合。
  const schedulableRooms = computed(() =>
    owner.rooms.filter((room) => room.controller && room.controller.joins.length > 0),
  )

  // roomOptions 常量：保存界面选项及展示元数据。
  const roomOptions = computed(() => [...new Set(taskRoomNames.value)].sort(collator.compare))

  // selectedRooms 常量：保存待展示或处理的对象集合。
  const selectedRooms = computed(() =>
    schedulableRooms.value.filter((room) => form.roomIds.includes(room.id)),
  )

  // commonJoinNames 常量：保存待展示或处理的对象集合。
  const commonJoinNames = computed(() => {
    // rooms 常量：保存待展示或处理的对象集合。
    const rooms = selectedRooms.value
    if (!rooms.length) return []
    // first、rest 常量：分别保存解构或声明所得的字段或状态。
    const [first, ...rest] = rooms
    // names 常量：保存待展示或处理的对象集合。
    const names = (first.controller?.joins ?? []).map((join) => join.name)
    return names
      .filter((name) => rest.every((room) => room.controller?.joins.some((join) => join.name === name)))
      .sort(collator.compare)
  })

  // selectedTargets 常量：保存当前选中项或应用状态。
  const selectedTargets = computed(() =>
    selectedRooms.value
      .map((room) => room.controller?.joins.find((join) => join.name === form.joinName))
      .filter((join): join is JoinMapping => Boolean(join)),
  )

  // ensureRoomSelection：校验并修正选择范围，确保仍只包含有效对象。
  function ensureRoomSelection() {
    // available 常量：表示对应条件是否成立或功能是否启用。
    const available = schedulableRooms.value
    form.roomIds = form.roomIds.filter((roomId) => available.some((room) => room.id === roomId))
    if (form.roomIds.length) return
    // initial 常量：保存initial的当前状态或计算值。
    const initial = available.find((room) => room.id === owner.selectedRoomId) ?? available[0]
    form.roomIds = initial ? [initial.id] : []
  }

  // toggleRoom：切换相应状态并更新派生界面。
  function toggleRoom(roomId: string) {
    form.roomIds = form.roomIds.includes(roomId)
      ? form.roomIds.filter((value) => value !== roomId)
      : [...form.roomIds, roomId]
  }

  // selectAllRooms：将当前可用集合全部加入选择范围。
  function selectAllRooms() {
    form.roomIds = schedulableRooms.value.map((room) => room.id)
  }

  // clearRooms：清空相应状态、选择或提示。
  function clearRooms() {
    form.roomIds = []
  }

  watch(
    () => owner.selectedRoomId,
    (roomId) => {
      if (form.mode === 'edit' || !roomId) return
      if (schedulableRooms.value.some((room) => room.id === roomId)) form.roomIds = [roomId]
    },
    { immediate: true },
  )

  // watch 方法：执行该对象的watch操作并更新或返回所需状态。
  watch(schedulableRooms, ensureRoomSelection, { immediate: true })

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
