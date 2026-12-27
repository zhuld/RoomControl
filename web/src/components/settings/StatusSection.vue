<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { readJson, toErrorMessage } from '../../api'
import { formatBytes, formatDateTime, formatUptime } from '../../lib/format'
import type { FeedbackTone, SystemServiceStatus, SystemStatus } from '../../types'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 每个模块的采集间隔；页面隐藏时暂停，回到前台立即刷新。
const AUTO_REFRESH_MS = 10_000

// webVersion 常量：当前加载的前端构建版本，由构建期注入。
const webVersion = __APP_VERSION__

interface StatusMetaLine {
  label: string
  value: string
}

interface StatusModuleCard {
  id: string
  label: string
  icon: string
  tone: FeedbackTone
  statusLabel: string
  version: string | null
  meta: StatusMetaLine[]
  monitored: boolean
}

const emit = defineEmits<{
  summary: [payload: { done: boolean; summary: string }]
}>()

const status = ref<SystemStatus | null>(null)
const loading = ref(false)
const loadError = ref('')
const lastUpdatedAt = ref<Date | null>(null)
let refreshTimer: ReturnType<typeof setInterval> | undefined
let requestToken = 0
let inFlight = false

function formattedVersion(version: string | null | undefined): string | null {
  const value = version?.trim()
  if (!value) return null
  return /^v/i.test(value) ? value : `v${value}`
}

function serviceCard(id: string, label: string, icon: string, item: SystemServiceStatus): StatusModuleCard {
  const available = item.status === 'ok'
  const meta: StatusMetaLine[] = [
    { label: '运行方式', value: item.mode === 'Remote' ? '独立进程' : '进程内（随 API 运行）' },
  ]
  if (item.mode === 'Remote' && item.uptimeSeconds !== null) {
    meta.push({ label: '运行时长', value: formatUptime(item.uptimeSeconds) })
  }
  if (item.detail) {
    meta.push({ label: '说明', value: item.detail })
  }
  return {
    id,
    label,
    icon,
    tone: available ? 'success' : 'danger',
    statusLabel: available ? '运行中' : '不可用',
    version: formattedVersion(item.version),
    meta,
    monitored: true,
  }
}

function controllerTone(controllers: SystemStatus['controllers']): FeedbackTone {
  if (controllers.online === null || controllers.total === null || controllers.total === 0) return 'neutral'
  if (controllers.online === controllers.total) return 'success'
  return controllers.online === 0 ? 'danger' : 'warning'
}

function controllerStatusLabel(controllers: SystemStatus['controllers']): string {
  if (controllers.online === null || controllers.total === null) return '未知'
  if (controllers.total === 0) return '未接入'
  if (controllers.online === controllers.total) return '全部在线'
  return controllers.online === 0 ? '全部离线' : '部分离线'
}

const modules = computed<StatusModuleCard[]>(() => {
  const data = status.value
  if (!data) return []
  const databaseOk = data.database.status === 'ok'
  return [
    {
      id: 'web',
      label: 'Web 前端',
      icon: 'globe',
      tone: 'success',
      statusLabel: '运行中',
      version: formattedVersion(webVersion),
      meta: [{ label: '来源', value: '当前浏览器页面' }],
      monitored: true,
    },
    {
      id: 'api',
      label: 'API 服务',
      icon: 'terminal',
      tone: 'success',
      statusLabel: '运行中',
      version: formattedVersion(data.api.version),
      meta: [
        { label: '运行时长', value: formatUptime(data.api.uptimeSeconds) }
      ],
      monitored: true,
    },
    {
      id: 'database',
      label: '核心数据库',
      icon: 'database',
      tone: databaseOk ? 'success' : 'danger',
      statusLabel: databaseOk ? '正常' : '不可用',
      version: null,
      meta: [
        { label: '数据大小', value: formatBytes(data.database.sizeBytes) },
        { label: '磁盘剩余', value: formatBytes(data.database.freeDiskBytes) },
      ],
      monitored: true,
    },
    serviceCard('media', '媒体服务', 'video', data.media),
    serviceCard('controller-gateway', 'CIP 网关', 'connection', data.controllerGateway),
    {
      id: 'mediamtx',
      label: 'MediaMTX',
      icon: 'play',
      tone: data.mediaMtx.status === 'available' ? 'success' : 'danger',
      statusLabel:
        data.mediaMtx.status === 'available'
          ? '运行中'
          : data.mediaMtx.status === 'unavailable'
            ? '不可用'
            : '状态未知',
      version: formattedVersion(data.mediaMtx.version),
      meta: [{ label: '运行方式', value: data.mediaMtx.managed ? '由本服务托管' : '外部实例' }],
      monitored: true,
    },
    {
      id: 'controllers',
      label: '中控设备',
      icon: 'room',
      tone: controllerTone(data.controllers),
      statusLabel: controllerStatusLabel(data.controllers),
      version: null,
      meta: [
        {
          label: '在线 / 总数',
          value:
            data.controllers.online === null || data.controllers.total === null
              ? '—'
              : `${data.controllers.online} / ${data.controllers.total}`,
        },
      ],
      monitored: false,
    },
  ]
})

const issues = computed(() => modules.value.filter((item) => item.monitored && item.tone !== 'success'))
const summaryText = computed(() => {
  if (loadError.value) return '状态读取失败'
  if (!status.value) return '正在读取状态'
  return issues.value.length === 0 ? '全部模块正常' : `${issues.value.length} 个模块异常`
})
const summaryDone = computed(() => {
  if (loadError.value) return false
  return status.value ? issues.value.length === 0 : true
})
const summaryTone = computed<FeedbackTone>(() => {
  if (loadError.value) return 'danger'
  if (!status.value) return 'neutral'
  return issues.value.length === 0 ? 'success' : 'danger'
})
const lastUpdatedLabel = computed(() =>
  lastUpdatedAt.value ? formatDateTime(lastUpdatedAt.value) : '',
)

watch(
  [summaryText, summaryDone],
  () => emit('summary', { done: summaryDone.value, summary: summaryText.value }),
  { immediate: true },
)

async function loadStatus(silent = false) {
  if (inFlight && silent) return
  inFlight = true
  if (!silent) loading.value = true
  const token = ++requestToken
  try {
    const data = await readJson<SystemStatus>('/api/system/status')
    if (token !== requestToken) return
    status.value = data
    loadError.value = ''
    lastUpdatedAt.value = new Date()
  } catch (error) {
    if (token !== requestToken) return
    loadError.value = toErrorMessage(error)
  } finally {
    if (token === requestToken) {
      inFlight = false
      loading.value = false
    }
  }
}

function handleVisibilityChange() {
  if (!document.hidden && !inFlight) void loadStatus(true)
}

onMounted(() => {
  void loadStatus()
  refreshTimer = window.setInterval(() => {
    if (!document.hidden) void loadStatus(true)
  }, AUTO_REFRESH_MS)
  document.addEventListener('visibilitychange', handleVisibilityChange)
})

onBeforeUnmount(() => {
  requestToken += 1
  window.clearInterval(refreshTimer)
  document.removeEventListener('visibilitychange', handleVisibilityChange)
})
</script>

<template>
  <div class="panel-body stack">
    <div class="status-toolbar">
      <div class="settings-section-head is-flush">
        <div>
          <h3>服务模块</h3>
          <p class="panel-sub">汇总各模块运行状态与版本号，每 10 秒自动刷新。</p>
        </div>
      </div>
      <div class="status-toolbar-actions">
        <StatusPill :tone="summaryTone" :label="summaryText" dot />
        <button type="button" class="btn btn-quiet btn-sm" :disabled="loading" @click="loadStatus()">
          <UiIcon name="refresh" :size="14" />
          {{ loading ? '刷新中…' : '刷新' }}
        </button>
      </div>
    </div>

    <div v-if="loadError" class="banner is-danger" role="alert">
      <UiIcon name="alert" :size="16" />
      <div>
        <strong>{{ status ? '状态刷新失败' : '服务状态读取失败' }}</strong>
        <p>{{ loadError }}</p>
      </div>
    </div>

    <div v-if="!status && loading" class="loading-inline">正在读取服务状态…</div>

    <div v-else-if="modules.length" class="status-grid">
      <article v-for="item in modules" :key="item.id" class="status-card" :class="`is-${item.tone}`">
        <header class="status-card-head">
          <span class="status-card-icon" aria-hidden="true">
            <UiIcon :name="item.icon" :size="18" />
          </span>
          <div class="status-card-title">
            <strong>{{ item.label }}</strong>
            <span v-if="item.version" class="status-card-version">{{ item.version }}</span>
          </div>
          <StatusPill :tone="item.tone" :label="item.statusLabel" dot />
        </header>
        <dl class="status-card-meta">
          <div v-for="line in item.meta" :key="line.label" class="status-meta-row">
            <dt>{{ line.label }}</dt>
            <dd :title="line.value">{{ line.value }}</dd>
          </div>
        </dl>
      </article>
    </div>

    <span v-if="lastUpdatedLabel" class="form-note">最后更新：{{ lastUpdatedLabel }}</span>
        <hr class="divider" />
    <h3>OpenAPI 文档</h3>
    <p class="panel-sub">通过 OpenAPI 文档了解系统提供的接口及使用方法。</p>
    <div class="stack">
      <div class="form-actions is-start">
        <a class="btn btn-quiet btn-sm" href="/api/openapi/v1.json" target="_blank" rel="noopener noreferrer">
          查看 OpenAPI 文档
          <UiIcon name="external" :size="14" />
        </a>
      </div>
    </div>
  </div>
</template>
