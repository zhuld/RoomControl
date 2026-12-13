<script lang="ts">
import { Teleport, Transition, cloneVNode, defineComponent, h, nextTick, onBeforeUnmount, ref, type PropType, type VNode } from 'vue'
import type { MenuItem } from '../../lib/menu'
import UiIcon from './UiIcon.vue'

// 右键菜单：直接克隆插槽元素并附加事件，保持调用方的 DOM 结构（表格行、卡片都能用）。
export default defineComponent({
  name: 'ContextMenu',
  props: {
    items: { type: Array as PropType<MenuItem[]>, required: true },
    label: { type: String, required: true },
    disabled: { type: Boolean, default: false },
  },
  emits: {
    openChange: (_open: boolean) => true,
  },
  setup(props, { slots, emit }) {
    const open = ref(false)
    const position = ref({ x: 0, y: 0 })
    const menuEl = ref<HTMLElement | null>(null)
    let anchorEl: HTMLElement | null = null

    const MENU_MARGIN = 8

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

    function openFromElement(el: HTMLElement | null) {
      if (!el) return
      const rect = el.getBoundingClientRect()
      openAt(rect.left, rect.bottom + 4, el)
    }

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

    function handleGlobalClose() {
      closeMenu(false)
    }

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

    onBeforeUnmount(() => {
      detachListeners()
    })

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