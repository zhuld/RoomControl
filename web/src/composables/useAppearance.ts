import { computed, ref, watch } from 'vue'
import {
  themeOptions,
  type Density,
  type MotionPreference,
  type ThemeName,
} from '../types'
import { useUiPreferences, type UiPreferences } from './useUiPreferences'

// 将主题写入根元素 data-theme，并同步浏览器主题色为当前主题的侧栏底色。
function applyTheme(theme: ThemeName) {
  document.documentElement.setAttribute('data-theme', theme)
  const meta = document.querySelector<HTMLMetaElement>('meta[name="theme-color"]')
  if (meta) {
    meta.content = getComputedStyle(document.documentElement).getPropertyValue('--rail').trim()
  }
}

// 将显示密度写入根元素 data-density，由 CSS 变量切换间距。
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
  // 响应式外观状态：变化时同步写回持久化偏好并更新根元素属性。
  const theme = ref<ThemeName>('ghibli')
  const density = ref<Density>('comfortable')
  const motion = ref<MotionPreference>('auto')
  // 主题选择器展示用选项（不包含内部评分字段）。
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

  // 用给定偏好（默认当前持久化偏好）初始化三个状态并立即应用到根元素。
  function initializeAppearance(value: UiPreferences = preferences) {
    theme.value = value.theme
    density.value = value.density
    motion.value = value.motion
    applyTheme(theme.value)
    applyDensity(density.value)
    applyMotion(motion.value)
  }

  // 切换主题；watch 会同步持久化并应用。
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
