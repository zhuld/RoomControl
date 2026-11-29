<script setup lang="ts">
import {
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuPortal,
  DropdownMenuRoot,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from 'reka-ui'
import type { MenuItem } from '../../lib/menu'
import UiIcon from './UiIcon.vue'

// 行内⋯菜单：与右键菜单共用条目，保证鼠标用户无需猜测右键手势。
const props = withDefaults(
  defineProps<{
    items: MenuItem[]
    label: string
    icon?: string
    size?: number
    disabled?: boolean
  }>(),
  { icon: 'more', size: 15, disabled: false },
)

function run(item: MenuItem) {
  if (item.disabled || item.separator) return
  void item.onSelect?.()
}
</script>

<template>
  <DropdownMenuRoot>
    <DropdownMenuTrigger as-child>
      <button type="button" class="row-menu-trigger" :disabled="props.disabled" :aria-label="props.label" :title="props.label">
        <!-- 省略号靠描边圆点呈现，默认线宽偏细；加粗一档才能在卡片小尺寸下看清。 -->
        <UiIcon :name="props.icon" :size="props.size" :stroke-width="props.icon === 'more' ? 2.6 : 1.7" />
      </button>
    </DropdownMenuTrigger>
    <DropdownMenuPortal>
      <DropdownMenuContent class="action-menu-content" :aria-label="props.label" align="end" :side-offset="4">
        <template v-for="item in props.items" :key="item.key">
          <DropdownMenuSeparator v-if="item.separator" class="action-menu-sep" />
          <DropdownMenuItem v-else class="action-menu-item" :class="{ 'is-danger': item.danger }"
            :disabled="item.disabled" @select="run(item)">
            <span class="action-menu-icon">
              <UiIcon v-if="item.icon" :name="item.icon" :size="14" />
            </span>
            <span>{{ item.label }}</span>
            <span v-if="item.hint" class="action-menu-hint">{{ item.hint }}</span>
          </DropdownMenuItem>
        </template>
      </DropdownMenuContent>
    </DropdownMenuPortal>
  </DropdownMenuRoot>
</template>
