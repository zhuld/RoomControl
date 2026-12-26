<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import type { ControllerInfo, ControllerTrafficEntry } from '../../types'
import UiIcon from '../ui/UiIcon.vue'

// 管理员通讯监视：只读展示中控链路的原始收发，不参与控制逻辑。
const props = defineProps<{
  // controller 字段：存放controller对应的状态、配置或业务数据。
  controller: ControllerInfo | null
  // entries 字段：存放供界面展示或处理的集合。
  entries: ControllerTrafficEntry[]
  // loading 字段：表示对应条件是否成立或功能是否启用。
  loading: boolean
  // error 字段：存放操作失败信息或提示文本。
  error: string
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{ close: []; clear: [] }>()

// followLatest 常量：保存follow Latest的响应式界面状态。
const followLatest = ref(true)
// 心跳请求与应答会周期性出现，默认隐藏，避免淹没真正的控制报文。
const showHeartbeats = ref(false)
// clearedSequence 常量：保存cleared Sequence的响应式界面状态。
const clearedSequence = ref(0)
// listRef 常量：保存list Ref的响应式界面状态。
const listRef = ref<HTMLElement | null>(null)

// entriesAfterClear 常量：根据依赖状态实时派生entries After Clear。
const entriesAfterClear = computed(() =>
  props.entries.filter((entry) => entry.sequence > clearedSequence.value),
)

// visibleEntries 常量：保存待展示或处理的对象集合。
const visibleEntries = computed(() =>
  entriesAfterClear.value.filter((entry) => showHeartbeats.value || !isHeartbeat(entry)),
)

// hiddenHeartbeatCount 常量：保存筛选或汇总后的数量。
const hiddenHeartbeatCount = computed(
  () => entriesAfterClear.value.length - visibleEntries.value.length,
)

// isHeartbeat：判断输入是否满足相应条件并返回布尔结果。
function isHeartbeat(entry: ControllerTrafficEntry) {
  // 一次写入可能包含多帧，只有全部为心跳时才按心跳隐藏。
  return entry.summary
    .split('；')
    .every((part) => part === '心跳请求' || part === '心跳应答')
}

// formatTrafficTime：将输入格式化为对应的界面文本。
function formatTrafficTime(value: string) {
  // date 常量：保存相关事件或状态的时间值。
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return '—'
  // clock 常量：保存clock的当前状态或计算值。
  const clock = date.toLocaleTimeString('zh-CN', { hour12: false })
  return `${clock}.${String(date.getMilliseconds()).padStart(3, '0')}`
}

// scrollToLatest：处理与scroll To Latest相关的输入并更新或返回调用方所需状态。
function scrollToLatest() {
  void nextTick(() => {
    // element 常量：保存element的当前状态或计算值。
    const element = listRef.value
    if (element) element.scrollTop = element.scrollHeight
  })
}

// clearEntries：清空相应状态、选择或提示。
function clearEntries() {
  // 先将显示序号水位线设到当前最后一条，使现有条目立即不可见；
  // 同时向父组件发出 clear 事件，清理内存中的 trafficEntries 数据。
  clearedSequence.value = props.entries[props.entries.length - 1]?.sequence ?? 0
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('clear')
}

// toggleFollow：切换相应状态并更新派生界面。
function toggleFollow() {
  followLatest.value = !followLatest.value
  if (followLatest.value) scrollToLatest()
}

watch(
  () => visibleEntries.value.length,
  () => {
    if (followLatest.value) scrollToLatest()
  },
)

watch(
  () => props.controller?.id ?? '',
  () => {
    clearedSequence.value = 0
    followLatest.value = true
    // scrollToLatest 方法：执行该对象的scroll To Latest操作并更新或返回所需状态。
    scrollToLatest()
  },
)

// onMounted 方法：执行该对象的on Mounted操作并更新或返回所需状态。
onMounted(scrollToLatest)
</script>

<template>
  <aside id="operate-traffic" class="panel traffic-panel" aria-label="通讯数据">
    <header class="panel-head">
      <div class="panel-head-copy">
        <p class="eyebrow">管理员诊断</p>
        <h2>通讯数据</h2>
      </div>

      <div class="receipt-rail-actions">
        <button type="button" class="btn btn-sm btn-ghost" :class="{ 'is-active': followLatest }"
          :aria-pressed="followLatest" :title="followLatest ? '暂停自动滚动，便于查看历史报文' : '恢复跟随最新报文'" @click="toggleFollow">
          <UiIcon :name="followLatest ? 'pause' : 'play'" :size="13" />
        </button>

        <button type="button" class="btn btn-sm btn-ghost" :class="{ 'is-active': showHeartbeats }"
          :aria-pressed="showHeartbeats" :aria-label="showHeartbeats ? '隐藏心跳报文' : '显示心跳报文'"
          :title="showHeartbeats ? '隐藏心跳请求与应答' : '显示心跳请求与应答'" @click="showHeartbeats = !showHeartbeats">
          心跳
        </button>
        <button v-if="visibleEntries.length" type="button" class="btn btn-sm btn-ghost" title="清空当前显示"
          @click="clearEntries">
          清空
        </button>
        <button type="button" class="btn btn-ghost btn-sm traffic-panel-close" title="关闭通讯数据" aria-label="关闭通讯数据"
          @click="emit('close')">
          <UiIcon name="x" :size="14" />
        </button>
      </div>
    </header>
    <p v-if="error" class="traffic-panel-alert" role="alert">{{ error }}</p>
    <p v-else-if="!controller" class="traffic-panel-alert">接入中控后即可查看实时收发报文。</p>

    <div ref="listRef" class="traffic-list" role="log" aria-live="polite" aria-label="通讯报文列表">
      <TransitionGroup name="traffic" appear>
        <p v-if="!visibleEntries.length" key="traffic-empty" class="traffic-empty">
          <template v-if="hiddenHeartbeatCount && !showHeartbeats">
            已隐藏 {{ hiddenHeartbeatCount }} 条心跳报文，点击「心跳」可显示。
          </template>
          <template v-else>{{ loading ? '正在读取最近通讯…' : '等待通讯数据…' }}</template>
        </p>
        <div v-for="entry in visibleEntries" :key="entry.sequence" class="traffic-row"
          :class="entry.direction === 'out' ? 'is-out' : entry.direction === 'in' ? 'is-in' : 'is-event'">
          <span class="traffic-time mono">{{ formatTrafficTime(entry.timestampUtc) }}</span>
          <span class="traffic-direction">{{ entry.direction === 'out' ? '发' : entry.direction === 'in' ? '收' : '事件'
          }}</span>
          <div class="traffic-body">
            <span class="traffic-summary">{{ entry.summary }}</span>
            <code v-if="entry.hex" class="traffic-hex">{{ entry.hex }}</code>
          </div>
        </div>
      </TransitionGroup>
    </div>
  </aside>
</template>
