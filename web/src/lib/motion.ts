import { onBeforeUnmount, ref, watch } from 'vue'

// 系统偏好每次现读，避免用户中途切换设置后仍按旧值播放；
// 应用内的「界面动效」选择优先于系统设置。
export function prefersReducedMotion() {
  // override 常量：保存override的当前状态或计算值。
  const override = document.documentElement.dataset.motion
  if (override === 'on') return false
  if (override === 'off') return true
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return false
  return window.matchMedia('(prefers-reduced-motion: reduce)').matches
}

// easeOutCubic：处理与ease Out Cubic相关的输入并更新或返回调用方所需状态。
function easeOutCubic(progress: number) {
  return 1 - (1 - progress) ** 3
}

/**
 * 读数补间：首次渲染直接取目标值，只有后续变化才播放滚动；
 * 补间只改变显示数字，布局仍按等宽数字排布。
 */
// useTweenedNumber：处理与use Tweened Number相关的输入并更新或返回调用方所需状态。
export function useTweenedNumber(source: () => number, duration = 420) {
  // display 常量：保存display的响应式界面状态。
  const display = ref(source())
  // frame 变量：保存frame的当前状态或计算值。
  let frame = 0

  // stop：处理与stop相关的输入并更新或返回调用方所需状态。
  function stop() {
    if (frame) cancelAnimationFrame(frame)
    frame = 0
  }

  watch(source, (next) => {
    // stop 方法：执行该对象的stop操作并更新或返回所需状态。
    stop()
    // start 常量：保存start的当前状态或计算值。
    const start = display.value
    if (prefersReducedMotion() || !Number.isFinite(next) || start === next) {
      display.value = next
      return
    }
    // startedAt 常量：保存相关事件或状态的时间值。
    const startedAt = performance.now()
    // step 常量：保存step的当前状态或计算值。
    const step = (now: number) => {
      // progress 常量：保存progress的当前状态或计算值。
      const progress = Math.min(1, (now - startedAt) / duration)
      display.value = Math.round(start + (next - start) * easeOutCubic(progress))
      frame = progress < 1 ? requestAnimationFrame(step) : 0
    }
    frame = requestAnimationFrame(step)
  })

  // onBeforeUnmount 方法：执行该对象的on Before Unmount操作并更新或返回所需状态。
  onBeforeUnmount(stop)
  return display
}

/** 值变化时返回一段短时的 true，用于挂载一次性强调类；首次渲染不触发。 */
export function useChangeFlash(source: () => unknown, hold = 600) {
  // flashing 常量：保存flashing的响应式界面状态。
  const flashing = ref(false)
  // timer 变量：保存定时器句柄，用于启动或清理。
  let timer = 0

  watch(source, () => {
    flashing.value = true
    window.clearTimeout(timer)
    timer = window.setTimeout(() => {
      flashing.value = false
    }, hold)
  })

  // onBeforeUnmount 方法：执行该对象的on Before Unmount操作并更新或返回所需状态。
  onBeforeUnmount(() => window.clearTimeout(timer))
  return flashing
}
