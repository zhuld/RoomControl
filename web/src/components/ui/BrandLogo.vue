<script setup lang="ts">
import { computed } from 'vue'

// 无上传 Logo 时，从站点名称生成简短文字标记作为回退展示。
const props = defineProps<{
  // logoDataUrl 字段：存放logo Data Url对应的状态、配置或业务数据。
  logoDataUrl?: string | null
  // label 字段：存放label对应的状态、配置或业务数据。
  label: string
}>()

// initials 常量：根据依赖状态实时派生initials。
const initials = computed(() => {
  // label 常量：保存label的当前状态或计算值。
  const label = props.label.trim()
  if (!label) return 'RC'
  // words 常量：保存words的当前状态或计算值。
  const words = label.split(/\s+/).filter(Boolean)
  if (words.length >= 2) return (words[0][0] + words[1][0]).toUpperCase()
  return label.slice(0, 2).toUpperCase()
})
</script>

<template>
  <img v-if="logoDataUrl" class="brand-logo" :src="logoDataUrl" :alt="`${label} 标志`" />
  <div v-else class="brand-mark">{{ initials }}</div>
</template>
