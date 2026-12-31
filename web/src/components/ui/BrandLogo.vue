<script setup lang="ts">
import { computed } from 'vue'

// 无上传 Logo 时，从站点名称生成简短文字标记作为回退展示。
// logoDataUrl 为已上传图片的 Data URL；为空时改用 label 首字母标记。
const props = defineProps<{
  logoDataUrl?: string | null
  label: string
}>()

// 取多词名称的前两个词首字母，单词/中文名称取前两个字符，空名称回退为 RC。
const initials = computed(() => {
  const label = props.label.trim()
  if (!label) return 'RC'
  const words = label.split(/\s+/).filter(Boolean)
  if (words.length >= 2) return (words[0][0] + words[1][0]).toUpperCase()
  return label.slice(0, 2).toUpperCase()
})
</script>

<template>
  <img v-if="logoDataUrl" class="brand-logo" :src="logoDataUrl" :alt="`${label} 标志`" />
  <div v-else class="brand-mark">{{ initials }}</div>
</template>
