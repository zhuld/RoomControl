import { computed, ref, watch } from 'vue'
import {
  themeOptions,
  // Density 类型：限定Density可用的数据形状或取值。
  type Density,
  // MotionPreference 类型：限定Motion Preference可用的数据形状或取值。
  type MotionPreference,
  // ThemeName 类型：限定Theme Name可用的数据形状或取值。
  type ThemeName,
} from '../types'
import { useUiPreferences, type UiPreferences } from './useUiPreferences'

// applyTheme：处理与apply Theme相关的输入并更新或返回调用方所需状态。
function applyTheme(theme: ThemeName) {
  document.documentElement.setAttribute('data-theme', theme)
  // meta 常量：保存meta的当前状态或计算值。
  const meta = document.querySelector<HTMLMetaElement>('meta[name="theme-color"]')
  if (meta) {
    meta.content = getComputedStyle(document.documentElement).getPropertyValue('--rail').trim()
  }
}

// applyDensity：处理与apply Density相关的输入并更新或返回调用方所需状态。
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
  // preferences 常量：保存preferences的当前状态或计算值。
  const { preferences } = useUiPreferences()
  // theme 常量：保存theme的响应式界面状态。
  const theme = ref<ThemeName>('pine')
  // density 常量：保存density的响应式界面状态。
  const density = ref<Density>('comfortable')
  // motion 常量：保存motion的响应式界面状态。
  const motion = ref<MotionPreference>('auto')
  // themePickerOptions 常量：保存界面选项及展示元数据。
  const themePickerOptions = computed(() =>
    themeOptions.map(({ value, label, swatch }) => ({ value, label, swatch })),
  )

  watch(theme, (value) => {
    preferences.theme = value
    // applyTheme 方法：执行该对象的apply Theme操作并更新或返回所需状态。
    applyTheme(value)
  })

  watch(density, (value) => {
    preferences.density = value
    // applyDensity 方法：执行该对象的apply Density操作并更新或返回所需状态。
    applyDensity(value)
  })

  watch(motion, (value) => {
    preferences.motion = value
    // applyMotion 方法：执行该对象的apply Motion操作并更新或返回所需状态。
    applyMotion(value)
  })

  // initializeAppearance：初始化所需状态、监听或外部资源。
  function initializeAppearance(value: UiPreferences = preferences) {
    theme.value = value.theme
    density.value = value.density
    motion.value = value.motion
    // applyTheme 方法：执行该对象的apply Theme操作并更新或返回所需状态。
    applyTheme(theme.value)
    // applyDensity 方法：执行该对象的apply Density操作并更新或返回所需状态。
    applyDensity(density.value)
    // applyMotion 方法：执行该对象的apply Motion操作并更新或返回所需状态。
    applyMotion(motion.value)
  }

  // setTheme：更新相应状态并同步派生结果。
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
