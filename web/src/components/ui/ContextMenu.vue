<script lang="ts">
import { Teleport, Transition, cloneVNode, defineComponent, h, nextTick, onBeforeUnmount, ref, type PropType, type VNode } from 'vue'
import type { MenuItem } from '../../lib/menu'
import UiIcon from './UiIcon.vue'

// 右键菜单：直接克隆插槽元素并附加事件，保持调用方的 DOM 结构（表格行、卡片都能用）。
export default defineComponent({
  name: 'ContextMenu',
  props: {
    // items 为菜单项列表（可含分隔项）；label 供无障碍名称；disabled 时禁用右键/键盘菜单。
    items: { type: Array as PropType<MenuItem[]>, required: true },
    label: { type: String, required: true },
    disabled: { type: Boolean, default: false },
  },
  emits: {
    // 菜单打开/关闭时通知父级，便于协调其他弹出层。
    openChange: (_open: boolean) => true,
  },
  setup(props, { slots, emit }) {
    // position 为菜单左上角的视口坐标；menuEl 用于视口夹取与焦点管理；
    // anchorEl 记录打开菜单的触发元素，关闭后把焦点还给它。
    const open = ref(false)
    const position = ref({ x: 0, y: 0 })
    const menuEl = ref<HTMLElement | null>(null)
    let anchorEl: HTMLElement | null = null

    // 菜单与视口边缘的最小留白，防止贴边被裁切。
    const MENU_MARGIN = 8

    // 仅在菜单挂载后查询可用按钮，用于初始聚焦与方向键导航。
    function menuButtons() {
      if (!menuEl.value) return []
      return [...menuEl.value.querySelectorAll<HTMLButtonElement>('.action-menu-item:not([disabled])')]
    }

    function focusFirst() {
      menuButtons()[0]?.focus()
    }

    // 先按光标位置渲染，再按实际尺寸收回视口内，避免贴边被裁切。
    function clampPosition() {
      const el = menuEl.value
      if (!el) return
      const rect = el.getBoundingClientRect()
      const maxX = window.innerWidth - rect.width - MENU_MARGIN
      const maxY = window.innerHeight - rect.height - MENU_MARGIN
      position.value = {
        x: Math.max(MENU_MARGIN, Math.min(position.value.x, maxX)),
        y: Math.max(MENU_MARGIN, Math.min(position.value.y, maxY)),
      }
    }

    // 在指定视口坐标打开菜单：等下一帧渲染后夹取到视口内并聚焦第一项。
    function openAt(x: number, y: number, anchor: HTMLElement | null) {
      if (props.disabled) return
      anchorEl = anchor
      position.value = { x, y }
      open.value = true
      emit('openChange', true)
      attachListeners()
      void nextTick(() => {
        clampPosition()
        focusFirst()
      })
    }

    // 键盘菜单键/Shift+F10：以触发元素左下角作为菜单起点。
    function openFromElement(el: HTMLElement | null) {
      if (!el) return
      const rect = el.getBoundingClientRect()
      openAt(rect.left, rect.bottom + 4, el)
    }

    // 关闭菜单、通知父级并移除全局监听；默认恢复触发元素焦点。
    function closeMenu(restoreFocus = true) {
      if (!open.value) return
      open.value = false
      emit('openChange', false)
      detachListeners()
      if (restoreFocus) anchorEl?.focus()
      anchorEl = null
    }

    function run(item: MenuItem) {
      closeMenu()
      if (item.disabled || item.separator) return
      void item.onSelect?.()
    }

    // 点击菜单外部立即收起；点击菜单内部由按钮自身处理。
    function handlePointerDown(event: PointerEvent) {
      const target = event.target as Node | null
      if (!target) return
      if (menuEl.value?.contains(target) ) return
      //if (anchorEl?.contains(target)) return
      closeMenu(false)
    }

    function handleGlobalKeydown(event: KeyboardEvent) {
      if (event.key === 'Escape') closeMenu()
    }

    // 页面滚动或窗口缩放会使固定定位的菜单错位，直接关闭。
    function handleGlobalClose() {
      closeMenu(false)
    }

    // 打开期间监听外部指针、Esc、滚动与缩放，保证菜单不会滞留。
    function attachListeners() {
      window.addEventListener('pointerdown', handlePointerDown, true)
      window.addEventListener('keydown', handleGlobalKeydown)
      window.addEventListener('scroll', handleGlobalClose, true)
      window.addEventListener('resize', handleGlobalClose)
    }

    function detachListeners() {
      window.removeEventListener('pointerdown', handlePointerDown, true)
      window.removeEventListener('keydown', handleGlobalKeydown)
      window.removeEventListener('scroll', handleGlobalClose, true)
      window.removeEventListener('resize', handleGlobalClose)
    }

    // 菜单内键盘导航：方向键循环移动、Home/End 跳首尾、Esc 关闭并阻止冒泡、Tab 关闭不抢焦点。
    function handleMenuKeydown(event: KeyboardEvent) {
      const buttons = menuButtons()
      if (!buttons.length) return
      const index = buttons.indexOf(document.activeElement as HTMLButtonElement)
      if (event.key === 'ArrowDown') {
        event.preventDefault()
        buttons[(index + 1) % buttons.length]?.focus()
      } else if (event.key === 'ArrowUp') {
        event.preventDefault()
        buttons[(index - 1 + buttons.length) % buttons.length]?.focus()
      } else if (event.key === 'Home') {
        event.preventDefault()
        buttons[0]?.focus()
      } else if (event.key === 'End') {
        event.preventDefault()
        buttons[buttons.length - 1]?.focus()
      } else if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        closeMenu()
      } else if (event.key === 'Tab') {
        closeMenu(false)
      }
    }

    // 用渲染函数拼出菜单浮层：分隔项输出分隔条，其余输出带图标/快捷键提示的按钮。
    function renderMenu() {
      const nodes: VNode[] = []
      for (const item of props.items) {
        if (item.separator) {
          nodes.push(h('div', { key: item.key, class: 'action-menu-sep', role: 'separator' }))
          continue
        }
        nodes.push(
          h(
            'button',
            {
              key: item.key,
              type: 'button',
              class: ['action-menu-item', { 'is-danger': item.danger }],
              role: 'menuitem',
              disabled: item.disabled,
              onClick: () => run(item),
            },
            [
              h('span', { class: 'action-menu-icon' }, item.icon ? [h(UiIcon, { name: item.icon, size: 14 })] : []),
              h('span', item.label),
              item.hint ? h('span', { class: 'action-menu-hint' }, item.hint) : null,
            ],
          ),
        )
      }
      return h(
        'div',
        {
          ref: menuEl,
          class: ['action-menu-content', 'is-floating'],
          role: 'menu',
          'aria-label': props.label,
          style: { left: `${position.value.x}px`, top: `${position.value.y}px` },
          onKeydown: handleMenuKeydown,
          onContextmenu: (event: MouseEvent) => event.preventDefault(),
        },
        nodes,
      )
    }

    // 卸载时兜底移除全局监听。
    onBeforeUnmount(() => {
      detachListeners()
    })

    // 克隆默认插槽的第一个子节点并附加事件，保留调用方的 DOM 结构；
    // 菜单本身通过 Teleport 挂到 body，避免被表格/容器的 overflow 裁切。
    return () => {
      const child = slots.default?.()[0]
      if (!child) return null
      const trigger = cloneVNode(child, {
        onContextmenu: (event: MouseEvent) => {
          event.preventDefault()
          openAt(event.clientX, event.clientY, event.currentTarget as HTMLElement | null)
        },
        onKeydown: (event: KeyboardEvent) => {
          // 键盘菜单键或 Shift+F10 打开菜单，位置贴着触发元素左下角。
          if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) {
            event.preventDefault()
            openFromElement(event.currentTarget as HTMLElement | null)
          }
        },
      })
      return [
        trigger,
        h(
          Teleport,
          { to: 'body' },
          h(
            Transition,
            { name: 'action-menu' },
            { default: () => (open.value ? renderMenu() : null) },
          ),
        ),
      ]
    }
  },
})
</script>