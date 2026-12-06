import { computed, watch, type ComputedRef } from 'vue'
import type { JoinMapping, Room } from '../types'
import { collator } from './rooms'

interface SelectionOwner {
  rooms: Room[]
  selectedRoomId: string
}

interface SelectionForm {
  mode: 'create' | 'edit'
  roomIds: string[]
  joinName: string
}

/** 自动任务与手动任务共用的教室范围选择：只允许有控制点的教室，控制点按名称对齐。 */
export function useRoomSelection(
  owner: SelectionOwner,
  form: SelectionForm,
  taskRoomNames: ComputedRef<string[]>,
) {
  const schedulableRooms = computed(() =>
    owner.rooms.filter((room) => room.controller && room.controller.joins.length > 0),
  )

  const roomOptions = computed(() => [...new Set(taskRoomNames.value)].sort(collator.compare))

  const selectedRooms = computed(() =>
    schedulableRooms.value.filter((room) => form.roomIds.includes(room.id)),
  )

  const commonJoinNames = computed(() => {
    const rooms = selectedRooms.value
    if (!rooms.length) return []
    const [first, ...rest] = rooms
    const names = (first.controller?.joins ?? []).map((join) => join.name)
    return names
      .filter((name) => rest.every((room) => room.controller?.joins.some((join) => join.name === name)))
      .sort(collator.compare)
  })

  const selectedTargets = computed(() =>
    selectedRooms.value
      .map((room) => room.controller?.joins.find((join) => join.name === form.joinName))
      .filter((join): join is JoinMapping => Boolean(join)),
  )

  function ensureRoomSelection() {
    const available = schedulableRooms.value
    form.roomIds = form.roomIds.filter((roomId) => available.some((room) => room.id === roomId))
    if (form.roomIds.length) return
    const initial = available.find((room) => room.id === owner.selectedRoomId) ?? available[0]
    form.roomIds = initial ? [initial.id] : []
  }

  function toggleRoom(roomId: string) {
    form.roomIds = form.roomIds.includes(roomId)
      ? form.roomIds.filter((value) => value !== roomId)
      : [...form.roomIds, roomId]
  }

  function selectAllRooms() {
    form.roomIds = schedulableRooms.value.map((room) => room.id)
  }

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
