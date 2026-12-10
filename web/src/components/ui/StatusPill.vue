<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import type { FeedbackTone } from '../../types'

const props = withDefaults(
  defineProps<{
    tone?: FeedbackTone
    label: string
    dot?: boolean
    pulse?: boolean
  }>(),
  { tone: 'neutral', dot: false, pulse: false },
)

// 只在状态语义变化时闪一次：label 会随时间刷新（相对时间），不该反复强调。
const changed = ref(false)
let timer = 0

watch(
  () => props.tone,
  () => {
    changed.value = true
    window.clearTimeout(timer)
    timer = window.setTimeout(() => {
      changed.value = false
    }, 360)
  },
)

onBeforeUnmount(() => window.clearTimeout(timer))
</script>

<template>
  <span class="pill" :class="[`pill-${tone}`, { 'is-change': changed }]">
    <span v-if="dot" class="dot" :class="{ 'is-pulse': pulse }"></span>
    {{ label }}
  </span>
</template>
