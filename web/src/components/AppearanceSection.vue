<script setup lang="ts">
import { densityOptions, themeOptions, type Density, type ThemeName } from '../types'
import UiIcon from './ui/UiIcon.vue'

defineProps<{
  theme: ThemeName
  density: Density
}>()

const emit = defineEmits<{
  themeChanged: [theme: ThemeName]
  densityChanged: [density: Density]
}>()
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
  </div>
</template>
