<script lang="ts">
import { Teleport, Transition, cloneVNode, defineComponent, h, nextTick, onBeforeUnmount, ref, type PropType, type VNode } from 'vue'
import type { MenuItem } from '../../lib/menu'
import UiIcon from './UiIcon.vue'

// 右键菜单：直接克隆插槽元素并附加事件，保持调用方的 DOM 结构（表格行、卡片都能用）。
export default defineComponent({
  // name 字段：存放name对应的状态、配置或业务数据。
  name: 'ContextMenu',
  // props 字段：存放props对应的状态、配置或业务数据。
  props: {
    // items 字段：存放供界面展示或处理的集合。
    items: { type: Array as PropType<MenuItem[]>, required: true },
    // label 字段：存放label对应的状态、配置或业务数据。
    label: { type: String, required: true },
    // disabled 字段：存放disabled对应的状态、配置或业务数据。
    disabled: { type: Boolean, default: false },
  },
  // emits 字段：存放emits对应的状态、配置或业务数据。
  emits: {
    // openChange 字段：表示对应条件是否成立或功能是否启用。
    openChange: (_open: boolean) => true,
  },
  // setup 方法：执行该对象的setup操作并更新或返回所需状态。
  setup(props, { slots, emit }) {
    // open 常量：表示对应条件是否成立或功能是否启用。
    const open = ref(false)
    // position 常量：保存position的响应式界面状态。
    const position = ref({ x: 0, y: 0 })
    // menuEl 常量：保存menu El的响应式界面状态。
    const menuEl = ref<HTMLElement | null>(null)
    // anchorEl 变量：保存anchor El的当前状态或计算值。
    let anchorEl: HTMLElement | null = null

    // MENU_MARGIN 常量：保存MENU MARGIN的当前状态或计算值。
    const MENU_MARGIN = 8

    // menuButtons：处理与menu Buttons相关的输入并更新或返回调用方所需状态。
    function menuButtons() {
      if (!menuEl.value) return []
      return [...menuEl.value.querySelectorAll<HTMLButtonElement>('.action-menu-item:not([disabled])')]
    }

    // focusFirst：处理与focus First相关的输入并更新或返回调用方所需状态。
    function focusFirst() {
      // menuButtons 方法：执行该对象的menu Buttons操作并更新或返回所需状态。
      menuButtons()[0]?.focus()
    }

    // 先按光标位置渲染，再按实际尺寸收回视口内，避免贴边被裁切。
    function clampPosition() {
      // el 常量：保存el的当前状态或计算值。
      const el = menuEl.value
      if (!el) return
      // rect 常量：保存rect的当前状态或计算值。
      const rect = el.getBoundingClientRect()
      // maxX 常量：保存max X的当前状态或计算值。
      const maxX = window.innerWidth - rect.width - MENU_MARGIN
      // maxY 常量：保存max Y的当前状态或计算值。
      const maxY = window.innerHeight - rect.height - MENU_MARGIN
      position.value = {
        // x 字段：存放x对应的状态、配置或业务数据。
        x: Math.max(MENU_MARGIN, Math.min(position.value.x, maxX)),
        // y 字段：存放y对应的状态、配置或业务数据。
        y: Math.max(MENU_MARGIN, Math.min(position.value.y, maxY)),
      }
    }

    // openAt：处理与open At相关的输入并更新或返回调用方所需状态。
    function openAt(x: number, y: number, anchor: HTMLElement | null) {
      if (props.disabled) return
      anchorEl = anchor
      position.value = { x, y }
      open.value = true
      // emit 方法：执行该对象的emit操作并更新或返回所需状态。
      emit('openChange', true)
      // attachListeners 方法：执行该对象的attach Listeners操作并更新或返回所需状态。
      attachListeners()
      void nextTick(() => {
        // clampPosition 方法：执行该对象的clamp Position操作并更新或返回所需状态。
        clampPosition()
        // focusFirst 方法：执行该对象的focus First操作并更新或返回所需状态。
        focusFirst()
      })
    }

    // openFromElement：处理与open From Element相关的输入并更新或返回调用方所需状态。
    function openFromElement(el: HTMLElement | null) {
      if (!el) return
      // rect 常量：保存rect的当前状态或计算值。
      const rect = el.getBoundingClientRect()
      // openAt 方法：执行该对象的open At操作并更新或返回所需状态。
      openAt(rect.left, rect.bottom + 4, el)
    }

    // closeMenu：处理与close Menu相关的输入并更新或返回调用方所需状态。
    function closeMenu(restoreFocus = true) {
      if (!open.value) return
      open.value = false
      // emit 方法：执行该对象的emit操作并更新或返回所需状态。
      emit('openChange', false)
      // detachListeners 方法：执行该对象的detach Listeners操作并更新或返回所需状态。
      detachListeners()
      if (restoreFocus) anchorEl?.focus()
      anchorEl = null
    }

    // run：处理与run相关的输入并更新或返回调用方所需状态。
    function run(item: MenuItem) {
      // closeMenu 方法：执行该对象的close Menu操作并更新或返回所需状态。
      closeMenu()
      if (item.disabled || item.separator) return
      void item.onSelect?.()
    }

    // handlePointerDown：响应对应事件并同步应用状态。
    function handlePointerDown(event: PointerEvent) {
      // target 常量：保存target的当前状态或计算值。
      const target = event.target as Node | null
      if (!target) return
      if (menuEl.value?.contains(target) ) return
      //if (anchorEl?.contains(target)) return
      closeMenu(false)
    }

    // handleGlobalKeydown：响应对应事件并同步应用状态。
    function handleGlobalKeydown(event: KeyboardEvent) {
      if (event.key === 'Escape') closeMenu()
    }

    // handleGlobalClose：响应对应事件并同步应用状态。
    function handleGlobalClose() {
      // closeMenu 方法：执行该对象的close Menu操作并更新或返回所需状态。
      closeMenu(false)
    }

    // attachListeners：处理与attach Listeners相关的输入并更新或返回调用方所需状态。
    function attachListeners() {
      window.addEventListener('pointerdown', handlePointerDown, true)
      window.addEventListener('keydown', handleGlobalKeydown)
      window.addEventListener('scroll', handleGlobalClose, true)
      window.addEventListener('resize', handleGlobalClose)
    }

    // detachListeners：处理与detach Listeners相关的输入并更新或返回调用方所需状态。
    function detachListeners() {
      window.removeEventListener('pointerdown', handlePointerDown, true)
      window.removeEventListener('keydown', handleGlobalKeydown)
      window.removeEventListener('scroll', handleGlobalClose, true)
      window.removeEventListener('resize', handleGlobalClose)
    }

    // handleMenuKeydown：响应对应事件并同步应用状态。
    function handleMenuKeydown(event: KeyboardEvent) {
      // buttons 常量：保存buttons的当前状态或计算值。
      const buttons = menuButtons()
      if (!buttons.length) return
      // index 常量：保存index的当前状态或计算值。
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
        // closeMenu 方法：执行该对象的close Menu操作并更新或返回所需状态。
        closeMenu()
      } else if (event.key === 'Tab') {
        // closeMenu 方法：执行该对象的close Menu操作并更新或返回所需状态。
        closeMenu(false)
      }
    }

    // renderMenu：处理与render Menu相关的输入并更新或返回调用方所需状态。
    function renderMenu() {
      // nodes 常量：保存nodes的当前状态或计算值。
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
              // key 字段：存放key对应的状态、配置或业务数据。
              key: item.key,
              // type 字段：存放type对应的状态、配置或业务数据。
              type: 'button',
              // class 字段：存放class对应的状态、配置或业务数据。
              class: ['action-menu-item', { 'is-danger': item.danger }],
              // role 字段：存放role对应的状态、配置或业务数据。
              role: 'menuitem',
              // disabled 字段：存放disabled对应的状态、配置或业务数据。
              disabled: item.disabled,
              // onClick 字段：存放on Click对应的状态、配置或业务数据。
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
          // ref 字段：存放ref对应的状态、配置或业务数据。
          ref: menuEl,
          // class 字段：存放class对应的状态、配置或业务数据。
          class: ['action-menu-content', 'is-floating'],
          // role 字段：存放role对应的状态、配置或业务数据。
          role: 'menu',
          'aria-label': props.label,
          // style 字段：存放style对应的状态、配置或业务数据。
          style: { left: `${position.value.x}px`, top: `${position.value.y}px` },
          // onKeydown 字段：存放on Keydown对应的状态、配置或业务数据。
          onKeydown: handleMenuKeydown,
          // onContextmenu 字段：存放on Contextmenu对应的状态、配置或业务数据。
          onContextmenu: (event: MouseEvent) => event.preventDefault(),
        },
        nodes,
      )
    }

    onBeforeUnmount(() => {
      // detachListeners 方法：执行该对象的detach Listeners操作并更新或返回所需状态。
      detachListeners()
    })

    return () => {
      // child 常量：保存child的当前状态或计算值。
      const child = slots.default?.()[0]
      if (!child) return null
      // trigger 常量：保存trigger的当前状态或计算值。
      const trigger = cloneVNode(child, {
        // onContextmenu 字段：存放on Contextmenu对应的状态、配置或业务数据。
        onContextmenu: (event: MouseEvent) => {
          event.preventDefault()
          // openAt 方法：执行该对象的open At操作并更新或返回所需状态。
          openAt(event.clientX, event.clientY, event.currentTarget as HTMLElement | null)
        },
        // onKeydown 字段：存放on Keydown对应的状态、配置或业务数据。
        onKeydown: (event: KeyboardEvent) => {
          // 键盘菜单键或 Shift+F10 打开菜单，位置贴着触发元素左下角。
          if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) {
            event.preventDefault()
            // openFromElement 方法：执行该对象的open From Element操作并更新或返回所需状态。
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