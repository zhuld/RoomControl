import { computed, nextTick, onBeforeUnmount, onMounted, onUpdated, ref, watch } from 'vue'

/**
 * 菜单与列表的选中滑块：位置与尺寸取自当前激活元素的实际布局，
 * 因此分组标题、说明文字、展开状态或横向/纵向布局变化后都会重新对齐。
 * 用法：把 trackEl 绑到定位容器（position: relative 等的 offsetParent），
 * 用 setItemRef 记录每个候选项，模板里渲染一个 .slide-indicator。
 */
export function useSlidingIndicator(activeKey: () => string) {
  const trackEl = ref<HTMLElement | null>(null)
  const items = new Map<string, HTMLElement>()
  // ready 只在首次测量后置位，用于开启过渡；visible 跟随激活项是否存在。
  const state = ref({ left: 0, top: 0, width: 0, height: 0, visible: false, ready: false })
  let observer: ResizeObserver | undefined
  let readyScheduled = false

  const indicatorStyle = computed(() => ({
    transform: `translate(${state.value.left}px, ${state.value.top}px)`,
    width: `${state.value.width}px`,
    height: `${state.value.height}px`,
  }))
  const indicatorReady = computed(() => state.value.ready)
  const indicatorVisible = computed(() => state.value.visible)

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

  function measure() {
    const item = items.get(activeKey())
    if (!item) {
      if (state.value.visible) state.value = { ...state.value, visible: false }
      return
    }
    const left = item.offsetLeft
    const top = item.offsetTop
    const width = item.offsetWidth
    const height = item.offsetHeight
    if (
      left !== state.value.left ||
      top !== state.value.top ||
      width !== state.value.width ||
      height !== state.value.height ||
      !state.value.visible
    ) {
      state.value = { ...state.value, left, top, width, height, visible: true }
    }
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