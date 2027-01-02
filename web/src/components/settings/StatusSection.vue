<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { formatBytes, formatDateTime, formatUptime } from '../../lib/format'
import { moduleControls, type ModuleControlState } from '../../lib/status'
import { showToast } from '../../lib/toast'
import type { FeedbackTone, SystemServiceStatus, SystemStatus } from '../../types'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 每个模块的采集间隔；页面隐藏时暂停，回到前台立即刷新。
const AUTO_REFRESH_MS = 10_000

// 当前加载的前端构建版本，由 Vite 在构建期注入。
const webVersion = __APP_VERSION__

// 状态卡片中的一行键值信息（如运行方式、运行时长、数据大小）。
interface StatusMetaLine {
  label: string
  value: string
}

// 状态页单个模块卡片的完整展示与控制模型。
interface StatusModuleCard extends ModuleControlState {
  id: string
  label: string
  icon: string
  tone: FeedbackTone
  statusLabel: string
  version: string | null
  meta: StatusMetaLine[]
  // 是否纳入顶部汇总的异常判定（中控设备仅展示，不计入模块异常）。
  monitored: boolean
}

// 向设置页父组件上报本页汇总状态，用于侧边步骤条的完成/异常提示。
const emit = defineEmits<{
  summary: [payload: { done: boolean; summary: string }]
}>()

// 最近一次成功获取的服务状态与加载/操作状态。
const status = ref<SystemStatus | null>(null)
const loading = ref(false)
const loadError = ref('')
const lastUpdatedAt = ref<Date | null>(null)
// 正在启动的模块 ID；非空时禁用所有模块按钮。
const busyModuleId = ref<string | null>(null)
let refreshTimer: ReturnType<typeof setInterval> | undefined
// 请求序号用于丢弃过期响应：切换/卸载或新请求发出后旧响应不再覆盖状态。
let requestToken = 0
let inFlight = false
let unmounted = false

const busy = computed(() => busyModuleId.value !== null)

// 统一版本号展示格式，缺少 v 前缀时自动补齐；空版本返回 null。
function formattedVersion(version: string | null | undefined): string | null {
  const value = version?.trim()
  if (!value) return null
  return /^v/i.test(value) ? value : `v${value}`
}

// 将宿主状态响应转换为卡片公共字段（可控性由调用方另行合并）。
function serviceCard(
  id: string,
  label: string,
  icon: string,
  item: SystemServiceStatus | undefined,
): Omit<StatusModuleCard, keyof ModuleControlState> {
  if (!item) {
    return {
      id,
      label,
      icon,
      tone: 'warning',
      statusLabel: '状态未知',
      version: null,
      meta: [{ label: '说明', value: 'API 未返回此模块状态，请更新并重启 API 服务。' }],
      monitored: true,
    }
  }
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

// 中控设备汇总色调：未知/未接入为中性，全部在线成功，全部离线危险，其余警告。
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

// 将接口返回的各模块状态映射为页面卡片，并合并对应模块的启动权限。
const modules = computed<StatusModuleCard[]>(() => {
  const data = status.value
  if (!data) return []
  const databaseOk = data.database.status === 'ok'
  const mediaDatabaseOk = data.mediaDatabase.status === 'ok'
  const cards: StatusModuleCard[] = [
    {
      id: 'web',
      label: 'Web 前端',
      icon: 'globe',
      tone: 'success',
      statusLabel: '运行中',
      version: formattedVersion(webVersion),
      meta: [{ label: '来源', value: '当前浏览器页面' }],
      monitored: true,
      ...moduleControls('web', true, data),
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
      ...moduleControls('api', true, data),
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
      ...moduleControls('database', databaseOk, data),
    },
    {
      id: 'media-database',
      label: '媒体数据库',
      icon: 'database',
      tone: mediaDatabaseOk ? 'success' : 'danger',
      statusLabel: mediaDatabaseOk ? '正常' : '不可用',
      version: null,
      meta: [
        { label: '数据大小', value: formatBytes(data.mediaDatabase.sizeBytes) },
        { label: '磁盘剩余', value: formatBytes(data.mediaDatabase.freeDiskBytes) },
      ],
      monitored: true,
      ...moduleControls('media-database', mediaDatabaseOk, data),
    },
    {
      ...serviceCard('media', '媒体服务', 'video', data.media),
      ...moduleControls('media', data.media.status === 'ok', data),
    },
    {
      ...serviceCard('controller-gateway', 'CIP 网关', 'connection', data.controllerGateway),
      ...moduleControls('controller-gateway', data.controllerGateway.status === 'ok', data),
    },
    {
      ...serviceCard('realtime', '实时状态宿主', 'connection', data.realtime),
      ...moduleControls('realtime', data.realtime?.status === 'ok', data),
    },
    {
      ...serviceCard('scheduler', '定时任务宿主', 'clock', data.scheduler),
      ...moduleControls('scheduler', data.scheduler?.status === 'ok', data),
    },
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
      ...moduleControls('mediamtx', data.mediaMtx.status === 'available', data),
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
      ...moduleControls('controllers', false, data),
    },
  ]
  return cards
})

// 汇总文本/完成态/色调供顶部状态胶囊展示；读取失败与正常结果都回传给父组件。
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

// 读取 /api/system/status；silent=true 用于定时刷新，避免闪烁加载状态或并发重复请求。
async function loadStatus(silent = false) {
  if (inFlight && silent) return
  inFlight = true
  if (!silent) loading.value = true
  const token = ++requestToken
  try {
    const data = await readJson<SystemStatus>('/api/system/status')
    // 卸载或已有更新的请求发出时丢弃当前响应，避免旧数据覆盖新状态。
    if (unmounted || token !== requestToken) return
    status.value = data
    loadError.value = ''
    lastUpdatedAt.value = new Date()
  } catch (error) {
    if (unmounted || token !== requestToken) return
    loadError.value = toErrorMessage(error)
  } finally {
    if (token === requestToken) {
      inFlight = false
      loading.value = false
    }
  }
}

function sleep(ms: number) {
  return new Promise((resolve) => setTimeout(resolve, ms))
}

async function startModule(item: StatusModuleCard) {
  if (!item.canStart || busy.value) return
  busyModuleId.value = item.id
  try {
    const response = await request(`/api/system/modules/${item.id}/control`, {
      method: 'POST',
      body: JSON.stringify({ action: 'start' }),
      signal: AbortSignal.timeout(50_000),
    })
    const result = (await response.json().catch(() => null)) as { message?: string } | null
    showToast(result?.message?.trim() || '操作已完成。', false)
    await sleep(300)
    await loadStatus()
  } catch (error) {
    showToast(toErrorMessage(error), true)
    await loadStatus(true)
  } finally {
    busyModuleId.value = null
  }
}

// 页面从后台切回前台时立即补一次刷新；隐藏期间由自动刷新定时器跳过。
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
  unmounted = true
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
        <button type="button" class="btn btn-quiet btn-sm" :disabled="loading || busy" @click="loadStatus()">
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
        <div v-if="item.canStart" class="status-card-actions">
          <button type="button" class="btn btn-quiet btn-sm" :disabled="busy"
            :title="`启动${item.label}`" @click="startModule(item)">
            <UiIcon name="play" :size="12" />
            启动
          </button>
        </div>
        <p v-if="item.hint" class="status-card-hint">{{ item.hint }}</p>
      </article>
    </div>

    <span v-if="lastUpdatedLabel" class="form-note">最后更新：{{ lastUpdatedLabel }}</span>
  </div>
</template>
