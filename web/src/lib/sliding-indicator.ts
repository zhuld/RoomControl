import { computed, nextTick, onBeforeUnmount, onMounted, onUpdated, ref, watch } from 'vue'

/**
 * 菜单与列表的选中滑块：位置与尺寸取自当前激活元素的实际布局，
 * 因此分组标题、说明文字、展开状态或横向/纵向布局变化后都会重新对齐。
 * 用法：把 trackEl 绑到定位容器（position: relative 等的 offsetParent），
 * 用 setItemRef 记录每个候选项，模板里渲染一个 .slide-indicator。
 */
// useSlidingIndicator：处理与use Sliding Indicator相关的输入并更新或返回调用方所需状态。
export function useSlidingIndicator(activeKey: () => string) {
  // trackEl 常量：保存track El的响应式界面状态。
  const trackEl = ref<HTMLElement | null>(null)
  // items 常量：保存待展示或处理的对象集合。
  const items = new Map<string, HTMLElement>()
  // ready 只在首次测量后置位，用于开启过渡；visible 跟随激活项是否存在；
  // snapping 表示本次从隐藏恢复显示，需直接落位而不播放过渡。
  const state = ref({ left: 0, top: 0, width: 0, height: 0, visible: false, ready: false, snapping: false })
  // observer 变量：保存observer的当前状态或计算值。
  let observer: ResizeObserver | undefined
  // readyScheduled 变量：保存ready Scheduled的当前状态或计算值。
  let readyScheduled = false
  // snapScheduled 变量：保存snap Scheduled的当前状态或计算值。
  let snapScheduled = false

  // indicatorStyle 常量：根据依赖状态实时派生indicator Style。
  const indicatorStyle = computed(() => ({
    // transform 字段：存放transform对应的状态、配置或业务数据。
    transform: `translate(${state.value.left}px, ${state.value.top}px)`,
    // width 字段：存放width对应的状态、配置或业务数据。
    width: `${state.value.width}px`,
    // height 字段：存放height对应的状态、配置或业务数据。
    height: `${state.value.height}px`,
    // transition 字段：存放transition对应的状态、配置或业务数据。
    transition: state.value.snapping ? 'none' : undefined,
  }))
  // indicatorReady 常量：根据依赖状态实时派生indicator Ready。
  const indicatorReady = computed(() => state.value.ready)
  // indicatorVisible 常量：表示对应条件是否成立或功能是否启用。
  const indicatorVisible = computed(() => state.value.visible)

  // setItemRef：更新相应状态并同步派生结果。
  function setItemRef(key: string, el: unknown) {
    if (el instanceof HTMLElement) items.set(key, el)
    else items.delete(key)
  }

  // 首帧先落位，下一帧再启用过渡，避免挂载时从顶部滑入；
  // 后台标签页会节流 rAF，因此补一个超时兜底。
  function markReady() {
    if (state.value.ready || readyScheduled) return
    readyScheduled = true
    // apply 常量：保存apply的当前状态或计算值。
    const apply = () => {
      readyScheduled = false
      if (!state.value.ready) state.value = { ...state.value, ready: true }
    }
    // requestAnimationFrame 方法：执行该对象的request Animation Frame操作并更新或返回所需状态。
    requestAnimationFrame(apply)
    // setTimeout 方法：执行该对象的set Timeout操作并更新或返回所需状态。
    setTimeout(apply, 80)
  }

  // 关闭过渡的样式先行落盘，再恢复过渡；否则恢复时会按旧位置补一次滑动。
  // 后台标签页会节流 rAF，因此同样补一个超时兜底。
  function releaseSnap() {
    if (snapScheduled) return
    snapScheduled = true
    // apply 常量：保存apply的当前状态或计算值。
    const apply = () => {
      snapScheduled = false
      // 读取布局属性以强制回流，让关闭过渡前的样式先生效。
      // eslint-disable-next-line @typescript-eslint/no-unused-expressions
      trackEl.value?.querySelector<HTMLElement>('.slide-indicator')?.offsetHeight
      if (state.value.snapping) state.value = { ...state.value, snapping: false }
    }
    // requestAnimationFrame 方法：执行该对象的request Animation Frame操作并更新或返回所需状态。
    requestAnimationFrame(apply)
    // setTimeout 方法：执行该对象的set Timeout操作并更新或返回所需状态。
    setTimeout(apply, 80)
  }

  // measure：处理与measure相关的输入并更新或返回调用方所需状态。
  function measure() {
    // item 常量：保存item的当前状态或计算值。
    const item = items.get(activeKey())
    if (!item) {
      // 没有可测量的激活项时把位置收回到顶部，避免隐藏后仍停留在上一项的位置。
      if (state.value.visible) {
        state.value = { ...state.value, visible: false, top: 0 }
      }
      return
    }
    // left 常量：保存left的当前状态或计算值。
    const left = item.offsetLeft
    // top 常量：保存top的当前状态或计算值。
    const top = item.offsetTop
    // width 常量：保存width的当前状态或计算值。
    const width = item.offsetWidth
    // height 常量：保存height的当前状态或计算值。
    const height = item.offsetHeight
    // wasVisible 常量：表示对应条件是否成立或功能是否启用。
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
        // visible 字段：表示对应条件是否成立或功能是否启用。
        visible: true,
        // snapping 字段：存放snapping对应的状态、配置或业务数据。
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
    // measure 方法：执行该对象的measure操作并更新或返回所需状态。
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