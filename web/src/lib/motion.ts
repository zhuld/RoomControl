import { onBeforeUnmount, ref, watch } from 'vue'

// 系统偏好每次现读，避免用户中途切换设置后仍按旧值播放；
// 应用内的「界面动效」选择优先于系统设置。
// 返回当前是否应减少动效：显式 data-motion 覆盖优先，否则读取系统 prefers-reduced-motion。
export function prefersReducedMotion() {
  const override = document.documentElement.dataset.motion
  if (override === 'on') return false
  if (override === 'off') return true
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return false
  return window.matchMedia('(prefers-reduced-motion: reduce)').matches
}

// 三次缓出曲线：进度 0→1 映射为 0→1。
function easeOutCubic(progress: number) {
  return 1 - (1 - progress) ** 3
}

/**
 * 读数补间：首次渲染直接取目标值，只有后续变化才播放滚动；
 * 补间只改变显示数字，布局仍按等宽数字排布。
 */
export function useTweenedNumber(source: () => number, duration = 420) {
  // 当前展示的数字，初始即目标值，避免首帧滚动。
  const display = ref(source())
  // 当前动画帧句柄，0 表示没有进行中的动画。
  let frame = 0

  // 取消进行中的补间动画。
  function stop() {
    if (frame) cancelAnimationFrame(frame)
    frame = 0
  }

  watch(source, (next) => {
    stop()
    // 从当前显示值补间到新目标值。
    const start = display.value
    if (prefersReducedMotion() || !Number.isFinite(next) || start === next) {
      display.value = next
      return
    }
    const startedAt = performance.now()
    // 每帧按缓出曲线插值并四舍五入，进度到 1 时结束。
    const step = (now: number) => {
      const progress = Math.min(1, (now - startedAt) / duration)
      display.value = Math.round(start + (next - start) * easeOutCubic(progress))
      frame = progress < 1 ? requestAnimationFrame(step) : 0
    }
    frame = requestAnimationFrame(step)
  })

  // 组件卸载时取消未完成的动画。
  onBeforeUnmount(stop)
  return display
}

/** 值变化时返回一段短时的 true，用于挂载一次性强调类；首次渲染不触发。 */
export function useChangeFlash(source: () => unknown, hold = 600) {
  const flashing = ref(false)
  let timer = 0

  watch(source, () => {
    flashing.value = true
    // 连续变化时重新计时，避免提前熄灭。
    window.clearTimeout(timer)
    timer = window.setTimeout(() => {
      flashing.value = false
    }, hold)
  })

  // 组件卸载时清理定时器。
  onBeforeUnmount(() => window.clearTimeout(timer))
  return flashing
}
