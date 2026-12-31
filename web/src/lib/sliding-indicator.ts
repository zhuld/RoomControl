import { computed, nextTick, onBeforeUnmount, onMounted, onUpdated, ref, watch } from 'vue'

/**
 * 菜单与列表的选中滑块：位置与尺寸取自当前激活元素的实际布局，
 * 因此分组标题、说明文字、展开状态或横向/纵向布局变化后都会重新对齐。
 * 用法：把 trackEl 绑到定位容器（position: relative 等的 offsetParent），
 * 用 setItemRef 记录每个候选项，模板里渲染一个 .slide-indicator。
 */
export function useSlidingIndicator(activeKey: () => string) {
  // 绑定到作为定位参照的容器元素（position: relative 等 offsetParent）。
  const trackEl = ref<HTMLElement | null>(null)
  // 各候选项 key 到 DOM 元素的映射，由 setItemRef 维护。
  const items = new Map<string, HTMLElement>()
  // ready 只在首次测量后置位，用于开启过渡；visible 跟随激活项是否存在；
  // snapping 表示本次从隐藏恢复显示，需直接落位而不播放过渡。
  const state = ref({ left: 0, top: 0, width: 0, height: 0, visible: false, ready: false, snapping: false })
  // 监听定位容器尺寸变化的观察器（环境不支持时为空）。
  let observer: ResizeObserver | undefined
  // 标记是否已安排下一帧将 ready 置真，避免重复调度。
  let readyScheduled = false
  // 标记是否已安排在下一帧结束 snapping，避免重复调度。
  let snapScheduled = false

  // 供滑块元素绑定的内联样式：位置用 transform 平移，尺寸与过渡随状态变化。
  const indicatorStyle = computed(() => ({
    // 相对定位容器左上角平移。
    transform: `translate(${state.value.left}px, ${state.value.top}px)`,
    width: `${state.value.width}px`,
    height: `${state.value.height}px`,
    // 吸附阶段禁用过渡，立即落位。
    transition: state.value.snapping ? 'none' : undefined,
  }))
  // 首次测量完成后才为 true，模板据此决定是否启用过渡。
  const indicatorReady = computed(() => state.value.ready)
  // 是否存在可测量的激活项。
  const indicatorVisible = computed(() => state.value.visible)

  // 收集/移除候选元素的模板 ref：元素挂载时记录，卸载时删除。
  function setItemRef(key: string, el: unknown) {
    if (el instanceof HTMLElement) items.set(key, el)
    else items.delete(key)
  }

  // 首帧先落位，下一帧再启用过渡，避免挂载时从顶部滑入；
  // 后台标签页会节流 rAF，因此补一个超时兜底。
  function markReady() {
    if (state.value.ready || readyScheduled) return
    readyScheduled = true
    const apply = () => {
      readyScheduled = false
      if (!state.value.ready) state.value = { ...state.value, ready: true }
    }
    requestAnimationFrame(apply)
    setTimeout(apply, 80)
  }

  // 关闭过渡的样式先行落盘，再恢复过渡；否则恢复时会按旧位置补一次滑动。
  // 后台标签页会节流 rAF，因此同样补一个超时兜底。
  function releaseSnap() {
    if (snapScheduled) return
    snapScheduled = true
    const apply = () => {
      snapScheduled = false
      // 读取布局属性以强制回流，让关闭过渡前的样式先生效。
      // eslint-disable-next-line @typescript-eslint/no-unused-expressions
      trackEl.value?.querySelector<HTMLElement>('.slide-indicator')?.offsetHeight
      if (state.value.snapping) state.value = { ...state.value, snapping: false }
    }
    requestAnimationFrame(apply)
    setTimeout(apply, 80)
  }

  // 读取激活项相对定位容器的布局矩形并更新滑块状态。
  function measure() {
    const item = items.get(activeKey())
    if (!item) {
      // 没有可测量的激活项时把位置收回到顶部，避免隐藏后仍停留在上一项的位置。
      if (state.value.visible) {
        state.value = { ...state.value, visible: false, top: 0 }
      }
      return
    }
    const left = item.offsetLeft
    const top = item.offsetTop
    const width = item.offsetWidth
    const height = item.offsetHeight
    const wasVisible = state.value.visible
    if (
      left !== state.value.left ||
      top !== state.value.top ||
      width !== state.value.width ||
      height !== state.value.height ||
      !wasVisible
    ) {
      state.value = {
        ...state.value,
        left,
        top,
        width,
        height,
        visible: true,
        // 从隐藏恢复显示时先无过渡吸附到目标位置。
        snapping: wasVisible ? state.value.snapping : true,
      }
    }
    if (!wasVisible) releaseSnap()
    if (!state.value.ready) markReady()
  }

  onMounted(() => {
    void nextTick(measure)
    if (typeof ResizeObserver === 'undefined') return
    observer = new ResizeObserver(() => measure())
    if (trackEl.value) observer.observe(trackEl.value)
  })

  // 容器可能因数据为空而延迟渲染，切换后重新观察新的轨道元素。
  watch(trackEl, (el) => {
    if (!observer) return
    observer.disconnect()
    if (el) observer.observe(el)
    measure()
  })

  // 模板 ref 在更新后的 post 队列里才写入，等一个 tick 再测量能拿到最新元素。
  onUpdated(() => {
    void nextTick(measure)
  })

  onBeforeUnmount(() => {
    observer?.disconnect()
    observer = undefined
    items.clear()
  })

  return { trackEl, indicatorStyle, indicatorReady, indicatorVisible, setItemRef }
}