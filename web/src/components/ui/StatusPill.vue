<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import type { FeedbackTone } from '../../types'

// props 常量：保存props的当前状态或计算值。
const props = withDefaults(
  defineProps<{
    // tone 字段：存放tone对应的状态、配置或业务数据。
    tone?: FeedbackTone
    // label 字段：存放label对应的状态、配置或业务数据。
    label: string
    // dot 字段：存放dot对应的状态、配置或业务数据。
    dot?: boolean
    // pulse 字段：存放pulse对应的状态、配置或业务数据。
    pulse?: boolean
  }>(),
  { tone: 'neutral', dot: false, pulse: false },
)

// 只在状态语义变化时闪一次：label 会随时间刷新（相对时间），不该反复强调。
const changed = ref(false)
// timer 变量：保存定时器句柄，用于启动或清理。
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

// onBeforeUnmount 方法：执行该对象的on Before Unmount操作并更新或返回所需状态。
onBeforeUnmount(() => window.clearTimeout(timer))
</script>

<template>
  <span class="pill" :class="[`pill-${tone}`, { 'is-change': changed }]">
    <span v-if="dot" class="dot" :class="{ 'is-pulse': pulse }"></span>
    {{ label }}
  </span>
</template>
