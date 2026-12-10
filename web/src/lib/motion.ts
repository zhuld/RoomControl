import { onBeforeUnmount, ref, watch } from 'vue'

// 系统偏好每次现读，避免用户中途切换设置后仍按旧值播放；
// 应用内的「界面动效」选择优先于系统设置。
export function prefersReducedMotion() {
  const override = document.documentElement.dataset.motion
  if (override === 'on') return false
  if (override === 'off') return true
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return false
  return window.matchMedia('(prefers-reduced-motion: reduce)').matches
}

function easeOutCubic(progress: number) {
  return 1 - (1 - progress) ** 3
}

/**
 * 读数补间：首次渲染直接取目标值，只有后续变化才播放滚动；
 * 补间只改变显示数字，布局仍按等宽数字排布。
 */
export function useTweenedNumber(source: () => number, duration = 420) {
  const display = ref(source())
  let frame = 0

  function stop() {
    if (frame) cancelAnimationFrame(frame)
    frame = 0
  }

  watch(source, (next) => {
    stop()
    const start = display.value
    if (prefersReducedMotion() || !Number.isFinite(next) || start === next) {
      display.value = next
      return
    }
    const startedAt = performance.now()
    const step = (now: number) => {
      const progress = Math.min(1, (now - startedAt) / duration)
      display.value = Math.round(start + (next - start) * easeOutCubic(progress))
      frame = progress < 1 ? requestAnimationFrame(step) : 0
    }
    frame = requestAnimationFrame(step)
  })

  onBeforeUnmount(stop)
  return display
}

/** 值变化时返回一段短时的 true，用于挂载一次性强调类；首次渲染不触发。 */
export function useChangeFlash(source: () => unknown, hold = 600) {
  const flashing = ref(false)
  let timer = 0

  watch(source, () => {
    flashing.value = true
    window.clearTimeout(timer)
    timer = window.setTimeout(() => {
      flashing.value = false
    }, hold)
  })

  onBeforeUnmount(() => window.clearTimeout(timer))
  return flashing
}
