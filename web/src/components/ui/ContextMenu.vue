<script setup lang="ts">
import {
  ContextMenuContent,
  ContextMenuItem,
  ContextMenuPortal,
  ContextMenuRoot,
  ContextMenuSeparator,
  ContextMenuTrigger,
} from 'reka-ui'
import type { MenuItem } from '../../lib/menu'
import UiIcon from './UiIcon.vue'

// 右键菜单：Reka 内置 Shift+F10 / 菜单键、方向键与 Esc 支持。
const props = withDefaults(
  defineProps<{
    items: MenuItem[]
    label: string
    disabled?: boolean
  }>(),
  { disabled: false },
)

const emit = defineEmits<{
  openChange: [open: boolean]
}>()

function run(item: MenuItem) {
  if (item.disabled || item.separator) return
  void item.onSelect?.()
}
</script>

<template>
  <ContextMenuRoot @update:open="emit('openChange', $event)">
    <ContextMenuTrigger as-child :disabled="props.disabled">
      <slot />
    </ContextMenuTrigger>
    <ContextMenuPortal>
      <ContextMenuContent class="action-menu-content" :aria-label="props.label">
        <template v-for="item in props.items" :key="item.key">
          <ContextMenuSeparator v-if="item.separator" class="action-menu-sep" />
          <ContextMenuItem v-else class="action-menu-item" :class="{ 'is-danger': item.danger }"
            :disabled="item.disabled" @select="run(item)">
            <span class="action-menu-icon">
              <UiIcon v-if="item.icon" :name="item.icon" :size="14" />
            </span>
            <span>{{ item.label }}</span>
            <span v-if="item.hint" class="action-menu-hint">{{ item.hint }}</span>
          </ContextMenuItem>
        </template>
      </ContextMenuContent>
    </ContextMenuPortal>
  </ContextMenuRoot>
</template>
