<script setup lang="ts">
import { onBeforeUnmount, ref } from 'vue'
import {
  densityOptions,
  motionOptions,
  themeOptions,
  type Density,
  type MotionPreference,
  type ThemeName,
} from '../../types'
import UiIcon from '../ui/UiIcon.vue'

defineProps<{
  theme: ThemeName
  density: Density
  motion: MotionPreference
}>()

const emit = defineEmits<{
  themeChanged: [theme: ThemeName]
  densityChanged: [density: Density]
  motionChanged: [motion: MotionPreference]
}>()

// 「跟随系统」是否正被系统偏好压制，用于给出可操作的解释。
const reducedMotionQuery = window.matchMedia('(prefers-reduced-motion: reduce)')
const systemReducedMotion = ref(reducedMotionQuery.matches)

function handleReducedMotionChange(event: MediaQueryListEvent) {
  systemReducedMotion.value = event.matches
}

reducedMotionQuery.addEventListener('change', handleReducedMotionChange)

onBeforeUnmount(() => reducedMotionQuery.removeEventListener('change', handleReducedMotionChange))
</script>

<template>
  <div class="panel-body stack">
    <div class="stack">
      <div class="settings-section-head is-flush">
        <div>
          <h3>主题</h3>
          <p class="panel-sub">切换后立即对所有页面生效，并保存在当前浏览器。</p>
        </div>
      </div>
      <div class="theme-grid" role="radiogroup" aria-label="主题">
        <button v-for="option in themeOptions" :key="option.value" type="button" class="theme-option"
          :class="{ active: theme === option.value }" role="radio" :aria-checked="theme === option.value"
          @click="emit('themeChanged', option.value)">
          <span class="theme-swatch" :style="{ background: option.swatch }"></span>
          <span>{{ option.label }}</span>
          <UiIcon v-if="theme === option.value" name="check" :size="14" />
        </button>
      </div>
    </div>

    <hr class="divider" />

    <div class="stack">
      <div class="settings-section-head is-flush">
        <div>
          <h3>显示密度</h3>
          <p class="panel-sub">
            紧凑模式压缩行高与字号，并隐藏工作区页头、把页头操作并入顶部栏；保存在当前浏览器。
          </p>
        </div>
      </div>
      <div class="segmented" role="radiogroup" aria-label="显示密度">
        <button v-for="option in densityOptions" :key="option.value" type="button"
          :class="{ active: density === option.value }" role="radio" :aria-checked="density === option.value"
          @click="emit('densityChanged', option.value)">
          {{ option.label }}
        </button>
      </div>
    </div>

    <hr class="divider" />

    <div class="stack">
      <div class="settings-section-head is-flush">
        <div>
          <h3>界面动效</h3>
          <p class="panel-sub">
            「跟随系统」会尊重操作系统的减少动态效果；现场机器关闭系统动画时，可改为始终播放。保存在当前浏览器。
          </p>
        </div>
      </div>
      <div class="segmented" role="radiogroup" aria-label="界面动效">
        <button v-for="option in motionOptions" :key="option.value" type="button"
          :class="{ active: motion === option.value }" role="radio" :aria-checked="motion === option.value"
          @click="emit('motionChanged', option.value)">
          {{ option.label }}
        </button>
      </div>
      <p v-if="motion === 'auto' && systemReducedMotion" class="form-note is-warning">
        系统当前已关闭动画效果，动效按「跟随系统」保持关闭；选择「始终播放」即可恢复。
      </p>
    </div>
  </div>
</template>
