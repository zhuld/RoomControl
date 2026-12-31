<script setup lang="ts">
import type { FeedbackTone } from '../../types'

// tone 决定状态色语义，label 为状态文字，dot/pulse 控制前置方块指示灯及其可选状态标记。
withDefaults(
  defineProps<{
    tone?: FeedbackTone
    label: string
    dot?: boolean
    pulse?: boolean
  }>(),
  { tone: 'neutral', dot: false, pulse: false },
)
</script>

<template>
  <span class="pill" :class="`pill-${tone}`">
    <span v-if="dot" class="dot" :class="{ 'is-pulse': pulse }"></span>
    {{ label }}
  </span>
</template>
