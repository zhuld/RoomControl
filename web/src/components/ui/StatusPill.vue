<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import type { FeedbackTone } from '../../types'

// tone 决定状态色语义，label 为状态文字，dot/pulse 控制前置圆点及脉冲动画。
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
// 360ms 内附加 is-change 类播放一次强调动画，重复变化时重新计时。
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

// 组件卸载时清理闪烁定时器，避免操作已销毁实例。
onBeforeUnmount(() => window.clearTimeout(timer))
</script>

<template>
  <span class="pill" :class="[`pill-${tone}`, { 'is-change': changed }]">
    <span v-if="dot" class="dot" :class="{ 'is-pulse': pulse }"></span>
    {{ label }}
  </span>
</template>
