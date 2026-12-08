<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import type { ControllerInfo, ControllerTrafficEntry } from '../types'
import StatusPill from './ui/StatusPill.vue'
import UiIcon from './ui/UiIcon.vue'

// 管理员通讯监视：只读展示中控链路的原始收发，不参与控制逻辑。
const props = defineProps<{
  controller: ControllerInfo | null
  entries: ControllerTrafficEntry[]
  loading: boolean
  error: string
  hubState: 'connecting' | 'connected' | 'disconnected'
}>()

const emit = defineEmits<{ close: [] }>()

const followLatest = ref(true)
// 心跳请求与应答会周期性出现，默认隐藏，避免淹没真正的控制报文。
const showHeartbeats = ref(false)
const clearedSequence = ref(0)
const listRef = ref<HTMLElement | null>(null)

const entriesAfterClear = computed(() =>
  props.entries.filter((entry) => entry.sequence > clearedSequence.value),
)

const visibleEntries = computed(() =>
  entriesAfterClear.value.filter((entry) => showHeartbeats.value || !isHeartbeat(entry)),
)

const hiddenHeartbeatCount = computed(
  () => entriesAfterClear.value.length - visibleEntries.value.length,
)

function isHeartbeat(entry: ControllerTrafficEntry) {
  // 一次写入可能包含多帧，只有全部为心跳时才按心跳隐藏。
  return entry.summary
    .split('；')
    .every((part) => part === '心跳请求' || part === '心跳应答')
}

const liveTone = computed(() => {
  if (props.error) return 'danger'
  if (props.hubState === 'connected') return 'success'
  return props.hubState === 'connecting' ? 'warning' : 'danger'
})

const liveLabel = computed(() => {
  if (props.error) return '通讯读取失败'
  if (props.hubState === 'connecting') return '实时通道连接中'
  if (props.hubState === 'disconnected') return '实时通道已断开'
  return '实时接收中'
})

function formatTrafficTime(value: string) {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return '—'
  const clock = date.toLocaleTimeString('zh-CN', { hour12: false })
  return `${clock}.${String(date.getMilliseconds()).padStart(3, '0')}`
}

function scrollToLatest() {
  void nextTick(() => {
    const element = listRef.value
    if (element) element.scrollTop = element.scrollHeight
  })
}

function clearEntries() {
  clearedSequence.value = props.entries[props.entries.length - 1]?.sequence ?? 0
}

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

onMounted(scrollToLatest)
</script>

<template>
  <aside id="operate-traffic" class="panel traffic-panel" aria-label="通讯数据">
    <header class="panel-head">
      <div class="panel-head-copy">
        <p class="eyebrow">管理员诊断</p>
        <h2>通讯数据</h2>
      </div>
      <button type="button" class="btn btn-ghost btn-sm traffic-panel-close" title="关闭通讯数据" aria-label="关闭通讯数据"
        @click="emit('close')">
        <UiIcon name="x" :size="14" />
      </button>
    </header>
    <div class="traffic-panel-actions">
      <button type="button" class="btn btn-ghost btn-sm" :class="{ 'is-active': showHeartbeats }"
        :aria-pressed="showHeartbeats" :aria-label="showHeartbeats ? '隐藏心跳报文' : '显示心跳报文'"
        :title="showHeartbeats ? '隐藏心跳请求与应答' : '显示心跳请求与应答'" @click="showHeartbeats = !showHeartbeats">
        心跳
        <span v-if="hiddenHeartbeatCount && !showHeartbeats" class="btn-count">{{ hiddenHeartbeatCount }}</span>
      </button>
      <button type="button" class="btn btn-ghost btn-sm" :class="{ 'is-active': followLatest }"
        :aria-pressed="followLatest" :title="followLatest ? '暂停自动滚动，便于查看历史报文' : '恢复跟随最新报文'" @click="toggleFollow">
        <UiIcon :name="followLatest ? 'pause' : 'play'" :size="13" />
        {{ followLatest ? '跟随中' : '已暂停' }}
      </button>
      <button v-if="visibleEntries.length" type="button" class="btn btn-ghost btn-sm" title="清空当前显示"
        @click="clearEntries">
        清空
      </button>
    </div>
    <p v-if="error" class="traffic-panel-alert" role="alert">{{ error }}</p>
    <p v-else-if="!controller" class="traffic-panel-alert">接入中控后即可查看实时收发报文。</p>

    <div ref="listRef" class="traffic-list" role="log" aria-live="polite" aria-label="通讯报文列表">
      <p v-if="!visibleEntries.length" class="traffic-empty">
        <template v-if="hiddenHeartbeatCount && !showHeartbeats">
          已隐藏 {{ hiddenHeartbeatCount }} 条心跳报文，点击「心跳」可显示。
        </template>
        <template v-else>{{ loading ? '正在读取最近通讯…' : '等待通讯数据…' }}</template>
      </p>
      <div v-for="entry in visibleEntries" :key="entry.sequence" class="traffic-row"
        :class="entry.direction === 'out' ? 'is-out' : 'is-in'">
        <span class="traffic-time mono">{{ formatTrafficTime(entry.timestampUtc) }}</span>
        <span class="traffic-direction">{{ entry.direction === 'out' ? '发' : '收' }}</span>
        <div class="traffic-body">
          <span class="traffic-summary">{{ entry.summary }}</span>
          <code class="traffic-hex">{{ entry.hex }}</code>
        </div>
      </div>
    </div>
  </aside>
</template>
