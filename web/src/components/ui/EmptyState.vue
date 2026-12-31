<script setup lang="ts">
import UiIcon from './UiIcon.vue'

// 列表/面板空状态占位：icon 为线性图标名，title 与 description 说明原因，默认插槽可放操作按钮。
withDefaults(
  defineProps<{
    icon?: string
    title: string
    description?: string
  }>(),
  { icon: 'inbox', description: '' },
)
</script>

<template>
  <div class="empty-state bg-gradient-surface">
    <span class="empty-icon"><UiIcon :name="icon" :size="22" /></span>
    <h3>{{ title }}</h3>
    <p v-if="description">{{ description }}</p>
    <slot />
  </div>
</template>
