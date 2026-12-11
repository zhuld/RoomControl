import { computed, ref, watch } from 'vue'
import {
  resolveMotionPreference,
  resolveThemeName,
  themeOptions,
  type Density,
  type MotionPreference,
  type ThemeName,
} from '../types'

const THEME_KEY = 'theme'
const DENSITY_KEY = 'roomcontrol.density'
const MOTION_KEY = 'roomcontrol.motion'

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
  const theme = ref<ThemeName>('pine')
  const density = ref<Density>('comfortable')
  const motion = ref<MotionPreference>('auto')
  const themePickerOptions = computed(() =>
    themeOptions.map(({ value, label, swatch }) => ({ value, label, swatch })),
  )

  watch(theme, (value) => {
    localStorage.setItem(THEME_KEY, value)
    applyTheme(value)
  })

  watch(density, (value) => {
    localStorage.setItem(DENSITY_KEY, value)
    applyDensity(value)
  })

  watch(motion, (value) => {
    localStorage.setItem(MOTION_KEY, value)
    applyMotion(value)
  })

  function initializeAppearance() {
    // 先读取并应用，避免登录页出现主题闪烁。
    theme.value = resolveThemeName(localStorage.getItem(THEME_KEY))
    density.value = localStorage.getItem(DENSITY_KEY) === 'compact' ? 'compact' : 'comfortable'
    motion.value = resolveMotionPreference(localStorage.getItem(MOTION_KEY))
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
