import { computed, ref, watch } from 'vue'
import {
  themeOptions,
  type Density,
  type MotionPreference,
  type ThemeName,
} from '../types'
import { useUiPreferences, type UiPreferences } from './useUiPreferences'

function applyTheme(theme: ThemeName) {
  document.documentElement.setAttribute('data-theme', theme)
  const meta = document.querySelector<HTMLMetaElement>('meta[name="theme-color"]')
  if (meta) {
    meta.content = getComputedStyle(document.documentElement).getPropertyValue('--rail').trim()
  }
}

function applyDensity(density: Density) {
  document.documentElement.setAttribute('data-density', density)
}

// 跟随系统时不写属性，交给样式表的媒体查询决定；显式选择才写 on/off。
function applyMotion(motion: MotionPreference) {
  if (motion === 'auto') {
    document.documentElement.removeAttribute('data-motion')
    return
  }
  document.documentElement.setAttribute('data-motion', motion)
}

// 主题、密度与动效偏好；统一负责持久化与根元素属性同步。
export function useAppearance() {
  const { preferences } = useUiPreferences()
  const theme = ref<ThemeName>('pine')
  const density = ref<Density>('comfortable')
  const motion = ref<MotionPreference>('auto')
  const themePickerOptions = computed(() =>
    themeOptions.map(({ value, label, swatch }) => ({ value, label, swatch })),
  )

  watch(theme, (value) => {
    preferences.theme = value
    applyTheme(value)
  })

  watch(density, (value) => {
    preferences.density = value
    applyDensity(value)
  })

  watch(motion, (value) => {
    preferences.motion = value
    applyMotion(value)
  })

  function initializeAppearance(value: UiPreferences = preferences) {
    theme.value = value.theme
    density.value = value.density
    motion.value = value.motion
    applyTheme(theme.value)
    applyDensity(density.value)
    applyMotion(motion.value)
  }

  function setTheme(value: ThemeName) {
    theme.value = value
  }

  return {
    theme,
    density,
    motion,
    themePickerOptions,
    initializeAppearance,
    setTheme,
  }
}
