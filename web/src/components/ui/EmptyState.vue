<script setup lang="ts">
import UiIcon from './UiIcon.vue'

withDefaults(
  defineProps<{
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon?: string
    // title 字段：存放title对应的状态、配置或业务数据。
    title: string
    // description 字段：存放description对应的状态、配置或业务数据。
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
