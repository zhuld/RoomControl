<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import type { ControllerInfo, ControllerTrafficEntry } from '../../types'
import UiIcon from '../ui/UiIcon.vue'

// 管理员通讯监视：只读展示中控链路的原始收发，不参与控制逻辑。
const props = defineProps<{
  // 当前查看的中控；为空时提示先接入中控。
  controller: ControllerInfo | null
  // 服务端按序号递增返回的原始收发记录。
  entries: ControllerTrafficEntry[]
  // 首次读取或刷新中的加载状态。
  loading: boolean
  // 读取通讯记录失败时的错误文案。
  error: string
}>()

const emit = defineEmits<{ close: []; clear: [] }>()

// 默认跟随最新报文自动滚动到底部；用户上翻后可暂停。
const followLatest = ref(true)
// 心跳请求与应答会周期性出现，默认隐藏，避免淹没真正的控制报文。
const showHeartbeats = ref(false)
// 点击“清空”后的显示水位线：只隐藏本地已展示记录，实际数据由父组件清空。
const clearedSequence = ref(0)
const listRef = ref<HTMLElement | null>(null)

// 先剔除已被本地清空的序号，再按是否显示心跳过滤可见条目。
const entriesAfterClear = computed(() =>
  props.entries.filter((entry) => entry.sequence > clearedSequence.value),
)

const visibleEntries = computed(() =>
  entriesAfterClear.value.filter((entry) => showHeartbeats.value || !isHeartbeat(entry)),
)

// 用于提示“已隐藏 N 条心跳报文”的计数。
const hiddenHeartbeatCount = computed(
  () => entriesAfterClear.value.length - visibleEntries.value.length,
)

function isHeartbeat(entry: ControllerTrafficEntry) {
  // 一次写入可能包含多帧，只有全部为心跳时才按心跳隐藏。
  return entry.summary
    .split('；')
    .every((part) => part === '心跳请求' || part === '心跳应答')
}

// 显示到毫秒的本地时间，无效时间戳以破折号占位。
function formatTrafficTime(value: string) {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return '—'
  const clock = date.toLocaleTimeString('zh-CN', { hour12: false })
  return `${clock}.${String(date.getMilliseconds()).padStart(3, '0')}`
}

// 在 DOM 更新后把报文列表滚动到底部。
function scrollToLatest() {
  void nextTick(() => {
    const element = listRef.value
    if (element) element.scrollTop = element.scrollHeight
  })
}

// 清空显示：推进本地水位线使现有条目立即隐藏，并通知父组件释放记录。
function clearEntries() {
  // 先将显示序号水位线设到当前最后一条，使现有条目立即不可见；
  // 同时向父组件发出 clear 事件，清理内存中的 trafficEntries 数据。
  clearedSequence.value = props.entries[props.entries.length - 1]?.sequence ?? 0
  emit('clear')
}

// 切换自动跟随；恢复跟随时立即滚到底部。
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
    scrollToLatest()
  },
)

// 首次挂载时定位到最新记录。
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
