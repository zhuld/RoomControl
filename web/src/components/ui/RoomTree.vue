<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import type { MenuItem } from '../../lib/menu'
import type { RoomBuildingGroup } from '../../lib/rooms'
import { useSlidingIndicator } from '../../lib/sliding-indicator'
import type { Room } from '../../types'
import UiIcon from './UiIcon.vue'

// 操作台与中控配置共用「楼栋 → 楼层 → 教室」三级风箱列表，避免两处各写一套折叠逻辑。
const props = defineProps<{
  groups: RoomBuildingGroup[]
  selectedId: string
  label: string
  menuItems?: (room: Room) => MenuItem[]
  menuLabel?: (room: Room) => string
}>()

const emit = defineEmits<{
  select: [roomId: string]
}>()

defineSlots<{
  status?: (props: { room: Room }) => unknown
  meta?: (props: { room: Room }) => unknown
}>()

interface TreeNode {
  key: string
  kind: 'building' | 'floor' | 'room'
  level: number
  label: string
  count?: number
  room?: Room
  building?: string
  floor?: string
  children: TreeNode[]
}

// 同一时刻只展开一个楼栋及其中的一个楼层，其余收起。
const openBuilding = ref<string | null>(null)
const openFloor = ref<string | null>(null)

function buildingKey(building: string) {
  return `b:${building}`
}

function floorKey(building: string, floor: string) {
  return `f:${building}\u0000${floor}`
}

function roomKey(roomId: string) {
  return `r:${roomId}`
}

function buildingRoomCount(building: RoomBuildingGroup) {
  return building.floors.reduce((total, floor) => total + floor.rooms.length, 0)
}

const tree = computed<TreeNode[]>(() =>
  props.groups.map<TreeNode>((building) => ({
    key: buildingKey(building.building),
    kind: 'building',
    level: 1,
    label: building.building,
    count: buildingRoomCount(building),
    building: building.building,
    children: building.floors.map<TreeNode>((floor) => ({
      key: floorKey(building.building, floor.floor),
      kind: 'floor',
      level: 2,
      label: floor.floor,
      count: floor.rooms.length,
      building: building.building,
      floor: floor.floor,
      children: floor.rooms.map<TreeNode>((room) => ({
        key: roomKey(room.id),
        kind: 'room',
        level: 3,
        label: room.name,
        room,
        children: [],
      })),
    })),
  })),
)

const expandedKeys = computed(() => {
  if (!openBuilding.value) return []
  const keys = [buildingKey(openBuilding.value)]
  if (openFloor.value) keys.push(openFloor.value)
  return keys
})

const visibleNodes = computed<TreeNode[]>(() => {
  const nodes: TreeNode[] = []
  for (const building of tree.value) {
    nodes.push(building)
    if (openBuilding.value !== building.label) continue
    for (const floor of building.children) {
      nodes.push(floor)
      if (openFloor.value === floor.key) nodes.push(...floor.children)
    }
  }
  return nodes
})

function expand(building: string, floor?: string) {
  openBuilding.value = building
  openFloor.value = floor ? floorKey(building, floor) : null
}

function toggleBuilding(building: string) {
  if (openBuilding.value === building) {
    openBuilding.value = null
    openFloor.value = null
    return
  }
  // 展开新楼栋时同时展开它的第一层，直接呈现完整的「楼栋 → 楼层 → 教室」一列。
  const first = props.groups.find((group) => group.building === building)?.floors[0]
  expand(building, first?.floor)
}

function toggleFloor(building: string, floor: string) {
  openFloor.value = openFloor.value === floorKey(building, floor) ? null : floorKey(building, floor)
}

function isExpanded(node: TreeNode) {
  return node.kind === 'building' ? openBuilding.value === node.building : expandedKeys.value.includes(node.key)
}

function toggleNode(node: TreeNode) {
  if (node.kind === 'building' && node.building) {
    toggleBuilding(node.building)
  } else if (node.kind === 'floor' && node.building && node.floor) {
    toggleFloor(node.building, node.floor)
  }
}

// 教室与分组标题共用同一种行元素，样式差异只体现在类名上。
function nodeClass(node: TreeNode) {
  return node.kind === 'room'
    ? ['room-item', { active: node.room?.id === props.selectedId }]
    : ['room-tree-toggle', node.kind === 'building' ? 'is-building' : 'is-floor']
}

function activateNode(node: TreeNode) {
  if (node.kind === 'room' && node.room) {
    emit('select', node.room.id)
    return
  }
  toggleNode(node)
}

// 树用游标式焦点：只有一项进入 Tab 序列，方向键在可见节点之间移动。
const nodeEls = new Map<string, HTMLElement>()
const focusedKey = ref('')

// 选中教室的高亮同样用滑动滑块表示，与侧栏、配置步骤保持一致。
const {
  trackEl: listTrackEl,
  indicatorStyle,
  indicatorReady,
  indicatorVisible,
  setItemRef: setRoomRef,
} = useSlidingIndicator(() => (props.selectedId ? roomKey(props.selectedId) : ''))

function setListTrackRef(el: unknown) {
  listTrackEl.value = el instanceof HTMLElement ? el : null
}

// 收起时行会同时离开文档流，之后的测量已经错位，因此在 DOM 更新前记录视口矩形；
// 同时让容器高度以略慢于行位移的速度收缩，保证移动中的行始终落在滚动区域内。
const rowRectBeforeUpdate = new WeakMap<HTMLElement, DOMRect>()
let heightHoldTimer = 0
let hidingScrollbarForHold = false

function nodesHost() {
  return listTrackEl.value?.querySelector<HTMLElement>('.room-tree-nodes') ?? null
}

function releaseHeightHold() {
  window.clearTimeout(heightHoldTimer)
  heightHoldTimer = 0
  const host = nodesHost()
  if (host) {
    host.style.transition = ''
    host.style.minHeight = ''
  }
  if (hidingScrollbarForHold) {
    hidingScrollbarForHold = false
    listTrackEl.value?.classList.remove('is-collapsing')
  }
}

watch(
  visibleNodes,
  (next, previous) => {
    const host = nodesHost()
    const list = listTrackEl.value
    if (!host || !list) return
    for (const row of host.children) {
      if (row instanceof HTMLElement) rowRectBeforeUpdate.set(row, row.getBoundingClientRect())
    }
    if (!previous || next.length > previous.length) {
      releaseHeightHold()
      return
    }
    // 行数不变（大多是数据刷新）既不需要新的高度保持，也不该打断进行中的动画。
    if (next.length === previous.length) return
    const oldHeight = host.offsetHeight
    const kept = new Set(next.map((node) => node.key))
    let removed = 0
    for (const row of host.children) {
      if (!(row instanceof HTMLElement)) continue
      if (row.dataset.key && !kept.has(row.dataset.key)) removed += row.getBoundingClientRect().height
    }
    window.clearTimeout(heightHoldTimer)
    host.style.transition = ''
    host.style.minHeight = `${oldHeight}px`
    // 列表本来就没有滚动条时，动画期间直接隐藏滚动条样式：
    // 即使出现一帧的瞬时溢出也不会闪现滚动条，也不会引起宽度跳变。
    if (!hidingScrollbarForHold && list.scrollHeight <= list.clientHeight + 1) {
      hidingScrollbarForHold = true
      list.classList.add('is-collapsing')
    }
    requestAnimationFrame(() => {
      host.style.transition = 'min-height var(--motion-slow)'
      host.style.minHeight = `${Math.max(0, oldHeight - removed)}px`
      heightHoldTimer = window.setTimeout(releaseHeightHold, 320)
    })
  },
  { flush: 'sync' },
)

// 离场行固定在原视口位置淡出：fixed 不占文档流，也不会扩大滚动容器的滚动区域。
function pinLeavingRow(el: Element) {
  if (!(el instanceof HTMLElement)) return
  const rect = rowRectBeforeUpdate.get(el) ?? el.getBoundingClientRect()
  el.style.setProperty('--room-tree-node-top', `${rect.top}px`)
  el.style.setProperty('--room-tree-node-left', `${rect.left}px`)
  el.style.setProperty('--room-tree-node-w', `${rect.width}px`)
  el.style.setProperty('--room-tree-node-h', `${rect.height}px`)
}

const tabbableKey = computed(() =>
  visibleNodes.value.some((node) => node.key === focusedKey.value) ? focusedKey.value : visibleNodes.value[0]?.key ?? '',
)

function setNodeRef(node: TreeNode, el: unknown) {
  if (el instanceof HTMLElement) nodeEls.set(node.key, el)
  else nodeEls.delete(node.key)
  if (node.kind === 'room') setRoomRef(node.key, el)
}

function focusKey(key: string) {
  focusedKey.value = key
  void nextTick(() => nodeEls.get(key)?.focus())
}

function handleKeydown(event: KeyboardEvent, node: TreeNode) {
  const nodes = visibleNodes.value
  const index = nodes.findIndex((item) => item.key === node.key)
  if (index < 0) return

  if (event.key === 'ArrowDown') {
    event.preventDefault()
    focusKey(nodes[Math.min(index + 1, nodes.length - 1)].key)
  } else if (event.key === 'ArrowUp') {
    event.preventDefault()
    focusKey(nodes[Math.max(index - 1, 0)].key)
  } else if (event.key === 'Home') {
    event.preventDefault()
    focusKey(nodes[0].key)
  } else if (event.key === 'End') {
    event.preventDefault()
    focusKey(nodes[nodes.length - 1].key)
  } else if (event.key === 'ArrowRight') {
    if (node.kind === 'room') return
    event.preventDefault()
    if (!isExpanded(node)) toggleNode(node)
    else if (node.children.length) focusKey(node.children[0].key)
  } else if (event.key === 'ArrowLeft') {
    event.preventDefault()
    if (node.kind !== 'room' && isExpanded(node)) {
      toggleNode(node)
      return
    }
    // 回到最近的上级：教室 → 楼层，楼层 → 楼栋。
    if (node.kind === 'room') {
      const floorNode = nodes.find(
        (item) => item.kind === 'floor' && item.children.some((child) => child.key === node.key),
      )
      if (floorNode) focusKey(floorNode.key)
    } else if (node.kind === 'floor') {
      const buildingNode = nodes.find((item) => item.key === buildingKey(node.building ?? ''))
      if (buildingNode) focusKey(buildingNode.key)
    }
  } else if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    activateNode(node)
  }
}

function expandToSelection() {
  for (const building of props.groups) {
    for (const floor of building.floors) {
      if (!floor.rooms.some((room) => room.id === props.selectedId)) continue
      expand(building.building, floor.floor)
      return true
    }
  }
  return false
}

function expandFirstGroup() {
  const first = props.groups[0]
  if (!first) return
  expand(first.building, first.floors[0]?.floor)
}

// 右键菜单按光标定位，浮层自绘；节点按钮保持原有 DOM 结构，不额外包一层。
interface CursorMenuState {
  x: number
  y: number
  room: Room
}

const MENU_WIDTH = 232
const MENU_ITEM_HEIGHT = 30
const MENU_SEPARATOR_HEIGHT = 9

const cursorMenu = ref<CursorMenuState | null>(null)
const cursorMenuEl = ref<HTMLElement | null>(null)

function menuItemsOf(room: Room): MenuItem[] {
  return props.menuItems?.(room) ?? []
}

function menuLabelOf(room: Room): string {
  return props.menuLabel?.(room) ?? `${room.name} 快捷操作`
}

function openRoomMenu(event: MouseEvent, node: TreeNode) {
  if (node.kind !== 'room' || !node.room) return
  const items = menuItemsOf(node.room)
  if (!items.length) return
  event.preventDefault()
  // 先按条目数估算高度，把浮层限制在视口内，避免贴边被裁切。
  const height =
    items.reduce((total, item) => total + (item.separator ? MENU_SEPARATOR_HEIGHT : MENU_ITEM_HEIGHT), 8)
  cursorMenu.value = {
    x: Math.max(8, Math.min(event.clientX, window.innerWidth - MENU_WIDTH - 8)),
    y: Math.max(8, Math.min(event.clientY, window.innerHeight - height - 8)),
    room: node.room,
  }
}

function closeMenu() {
  cursorMenu.value = null
}

function runMenu(item: MenuItem) {
  closeMenu()
  if (item.disabled || item.separator) return
  void item.onSelect?.()
}

function handleMenuPointerDown(event: PointerEvent) {
  if (cursorMenuEl.value?.contains(event.target as Node)) return
  closeMenu()
}

function handleMenuKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') closeMenu()
}

watch(cursorMenu, (value) => {
  if (value) {
    window.addEventListener('pointerdown', handleMenuPointerDown, true)
    window.addEventListener('keydown', handleMenuKeydown)
    window.addEventListener('scroll', closeMenu, true)
    window.addEventListener('resize', closeMenu)
    return
  }
  window.removeEventListener('pointerdown', handleMenuPointerDown, true)
  window.removeEventListener('keydown', handleMenuKeydown)
  window.removeEventListener('scroll', closeMenu, true)
  window.removeEventListener('resize', closeMenu)
})

onBeforeUnmount(() => {
  window.removeEventListener('pointerdown', handleMenuPointerDown, true)
  window.removeEventListener('keydown', handleMenuKeydown)
  window.removeEventListener('scroll', closeMenu, true)
  window.removeEventListener('resize', closeMenu)
})

let lastSelection = ''
let initialized = false

// 首次加载展开首组；切换选中教室时展开其所在路径，其余折叠状态由用户控制。
watch(
  () => [props.selectedId, props.groups] as const,
  () => {
    if (!initialized && props.groups.length) {
      initialized = true
      if (!props.selectedId) expandFirstGroup()
    }
    if (props.selectedId && props.selectedId !== lastSelection && expandToSelection()) {
      lastSelection = props.selectedId
    }
    if (props.selectedId) focusedKey.value = roomKey(props.selectedId)
  },
  { immediate: true },
)
</script>

<template>
  <div v-if="groups.length" :ref="setListTrackRef" class="room-list room-tree" role="tree" :aria-label="label">
    <span class="slide-indicator"
      :class="{ 'is-ready': indicatorReady, 'is-visible': indicatorVisible }" :style="indicatorStyle"
      aria-hidden="true"></span>
    <TransitionGroup tag="div" role="none" name="room-tree-node" class="room-tree-nodes"
      @before-leave="pinLeavingRow">
      <button v-for="node in visibleNodes" :key="node.key" :ref="(el) => setNodeRef(node, el)" type="button"
        :class="nodeClass(node)" :data-key="node.key" role="treeitem" :data-indent="node.level" :aria-level="node.level"
        :aria-selected="node.kind === 'room' ? node.room?.id === selectedId : undefined"
        :aria-expanded="node.kind === 'room' ? undefined : isExpanded(node)"
        :tabindex="tabbableKey === node.key ? 0 : -1" @focus="focusedKey = node.key"
        @keydown="handleKeydown($event, node)" @click="activateNode(node)"
        @contextmenu="openRoomMenu($event, node)">
        <template v-if="node.kind === 'room'">
          <slot name="status" :room="node.room!" />
          <span class="room-item-copy">
            <strong>{{ node.label }}</strong>
          </span>
          <span class="room-item-count">
            <slot name="meta" :room="node.room!" />
          </span>
        </template>
        <template v-else>
          <UiIcon class="room-tree-chevron" :class="{ 'is-open': isExpanded(node) }" name="chevron-right"
            :size="12" />
          <span class="room-tree-label">{{ node.label }}</span>
          <span class="room-tree-count">{{ node.count }}</span>
        </template>
      </button>
    </TransitionGroup>
  </div>

  <p v-else class="panel-body text-xs muted">没有符合条件的教室。</p>

  <div v-if="cursorMenu" ref="cursorMenuEl" class="action-menu-content room-tree-menu"
    :style="{ left: `${cursorMenu.x}px`, top: `${cursorMenu.y}px` }" role="menu"
    :aria-label="menuLabelOf(cursorMenu.room)">
    <template v-for="item in menuItemsOf(cursorMenu.room)" :key="item.key">
      <div v-if="item.separator" class="action-menu-sep"></div>
      <button v-else type="button" class="action-menu-item" :class="{ 'is-danger': item.danger }"
        :disabled="item.disabled" role="menuitem" @click="runMenu(item)">
        <span class="action-menu-icon">
          <UiIcon v-if="item.icon" :name="item.icon" :size="14" />
        </span>
        <span>{{ item.label }}</span>
        <span v-if="item.hint" class="action-menu-hint">{{ item.hint }}</span>
      </button>
    </template>
  </div>
</template>