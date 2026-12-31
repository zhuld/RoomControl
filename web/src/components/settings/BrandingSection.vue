<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
import { confirmAction } from '../../lib/confirm'
import { formatDateTime } from '../../lib/format'
import { useAsyncAction } from '../../lib/action'
import {
  DEFAULT_LOG_RETENTION_DAYS,
  MAX_DISPLAY_NAME_LENGTH,
  MAX_LOG_RETENTION_DAYS,
  MAX_LOGO_BYTES,
  MAX_SUBTITLE_LENGTH,
  type Branding,
} from '../../types'
import BrandLogo from '../ui/BrandLogo.vue'

// 配置文件导入前的预览结构：version 必须是 1，各列表字段在预览时仅用于计数。
interface ConfigPreview {
  version?: number
  exportedAtUtc?: string
  buildings?: unknown
  rooms?: unknown
  schedules?: unknown
  manualTasks?: unknown
}

// 导入成功后服务端返回的各类对象数量汇总，用于提示消息。
interface ImportSummary {
  buildingCount: number
  roomCount: number
  controllerCount: number
  joinCount: number
  scheduleCount: number
  manualTaskCount: number
}

// branding 为当前站点品牌配置；保存成功或配置导入完成后通过事件通知父级。
const props = defineProps<{
  branding: Branding
}>()

const emit = defineEmits<{
  brandingSaved: [branding: Branding]
  configImported: []
  notify: [payload: { message: string; isError: boolean }]
}>()

// busy/run 统一处理请求中禁用与通知。
const { busy, run } = useAsyncAction((payload) => emit('notify', payload))

// 站点信息编辑表单；父级 branding 变化（如重新加载）时同步覆盖本地输入。
const brandingForm = reactive({
  displayName: props.branding.displayName,
  subtitle: props.branding.subtitle,
  logoDataUrl: props.branding.logoDataUrl as string | null,
})

// 日志保留设置：*Days 为服务端当前值（null 表示尚未加载），*Input 为输入框草稿；0 天表示永久保留。
const logRetentionDays = ref<number | null>(null)
const logRetentionInput = ref<number>(DEFAULT_LOG_RETENTION_DAYS)
const logRetentionError = ref('')
// 录像回收站保留设置（1–3650 天），同样区分服务端值与输入草稿。
const trashRetentionDays = ref<number | null>(null)
const trashRetentionInput = ref(7)
const trashRetentionError = ref('')
// 配置导出/导入状态：includeSecrets 控制导出文件是否包含摄像头明文密码；
// configTransferError 展示解析/传输错误；pendingFile 保存已解析待确认的导入文件。
const exporting = ref(false)
const includeSecrets = ref(false)
const importing = ref(false)
const configTransferError = ref('')
const pendingFile = ref<{ name: string; text: string; preview: ConfigPreview } | null>(null)

// 从待导入文件内容统计楼栋、教室、中控（含控制点）及定时/手动任务数量，供导入确认前预览。
const previewCounts = computed(() => {
  const preview = pendingFile.value?.preview
  if (!preview) return []
  const rooms = Array.isArray(preview.rooms)
    ? (preview.rooms as Array<{ controller?: { joins?: unknown[] } | null }>)
    : []
  const controllers = rooms.filter((room) => Boolean(room?.controller))
  const joins = controllers.reduce((sum, room) => sum + (room.controller?.joins?.length ?? 0), 0)
  return [
    { label: '楼栋', value: Array.isArray(preview.buildings) ? preview.buildings.length : 0 },
    { label: '教室', value: rooms.length },
    { label: '中控', value: controllers.length },
    { label: '控制点', value: joins },
    { label: '定时任务', value: Array.isArray(preview.schedules) ? preview.schedules.length : 0 },
    { label: '手动任务', value: Array.isArray(preview.manualTasks) ? preview.manualTasks.length : 0 },
  ]
})

// 配置文件中的导出时间（UTC）转成本地展示文案。
const exportedAtLabel = computed(() => {
  const value = pendingFile.value?.preview.exportedAtUtc
  return value ? formatDateTime(value) : ''
})

// 导入/导出配置的请求超时时间（毫秒），避免大文件传输无限等待。
const TransferTimeoutMs = 60_000

watch(
  () => props.branding,
  (value) => {
    brandingForm.displayName = value.displayName
    brandingForm.subtitle = value.subtitle
    brandingForm.logoDataUrl = value.logoDataUrl
  },
  { deep: true },
)

onMounted(() => {
  void loadLogRetention()
  void loadTrashRetention()
})

// 选择 Logo：先清空 input 值以便重复选择同一文件，校验图片类型与 200KB 上限后
// 用 FileReader 读成 Data URL 写入表单（保存时随站点信息一起提交）。
function onLogoSelected(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  if (!['image/png', 'image/jpeg', 'image/webp', 'image/gif'].includes(file.type)) {
    emit('notify', { message: '请选择 PNG、JPG、GIF 或 WebP 图片。', isError: true })
    return
  }
  if (file.size > MAX_LOGO_BYTES) {
    emit('notify', { message: 'Logo 文件不能超过 200 KB。', isError: true })
    return
  }

  const reader = new FileReader()
  reader.onload = () => {
    brandingForm.logoDataUrl = typeof reader.result === 'string' ? reader.result : null
  }
  reader.onerror = () => emit('notify', { message: '读取图片失败，请重试。', isError: true })
  reader.readAsDataURL(file)
}

// 保存显示名称、副标题与 Logo，并把服务端返回的新品牌配置回传给父级。
async function saveBranding() {
  await run(async () => {
    const saved = await request('/api/branding', {
      method: 'PUT',
      body: JSON.stringify(brandingForm),
    }).then((response) => response.json() as Promise<Branding>)
    emit('brandingSaved', saved)
  }, '站点信息已保存')
}

// 读取服务端日志保留天数并初始化输入框；失败时保留错误信息提示。
async function loadLogRetention() {
  try {
    const settings = await readJson<{ retentionDays: number }>('/api/logs/settings')
    logRetentionDays.value = settings.retentionDays
    logRetentionInput.value = settings.retentionDays
    logRetentionError.value = ''
  } catch (error) {
    logRetentionError.value = toErrorMessage(error)
  }
}

// 保存日志保留天数：校验为 0–上限的整数（0 表示永久保留），以服务端返回值为准。
async function saveLogRetention() {
  const days = logRetentionInput.value
  if (!Number.isInteger(days) || days < 0 || days > MAX_LOG_RETENTION_DAYS) {
    logRetentionError.value = `保留天数需为 0–${MAX_LOG_RETENTION_DAYS} 之间的整数，0 表示永久保留。`
    return
  }

  logRetentionError.value = ''
  await run(async () => {
    const saved = await request('/api/logs/settings', {
      method: 'PUT',
      body: JSON.stringify({ retentionDays: days }),
    }).then((response) => response.json() as Promise<{ retentionDays: number }>)
    logRetentionDays.value = saved.retentionDays
    logRetentionInput.value = saved.retentionDays
  }, days === 0 ? '已保存：永久保留日志' : `已保存：仅保留最近 ${days} 天的记录`)
}

// 读取录像回收站保留天数并回填输入框。
async function loadTrashRetention() {
  try {
    const settings = await readJson<{ retentionDays: number }>('/api/camera/recordings/trash/settings')
    trashRetentionDays.value = settings.retentionDays
    trashRetentionInput.value = settings.retentionDays
    trashRetentionError.value = ''
  } catch (error) {
    trashRetentionError.value = toErrorMessage(error)
  }
}

// 保存回收站保留天数：校验 1–3650 的整数；缩短保留期会波及已有录像，需二次确认。
async function saveTrashRetention() {
  const days = trashRetentionInput.value
  if (!Number.isInteger(days) || days < 1 || days > 3650) {
    trashRetentionError.value = '保留天数需为 1–3650 之间的整数。'
    return
  }
  if (trashRetentionDays.value !== null && days < trashRetentionDays.value &&
    !(await confirmAction('缩短保留时间后，回收站中已有录像可能在下次清理时永久删除。确定继续？',
      { title: '修改录像保留时间', actionLabel: '确认保存', tone: 'danger' }))) return
  trashRetentionError.value = ''
  await run(async () => {
    const saved = await request('/api/camera/recordings/trash/settings', {
      method: 'PUT', body: JSON.stringify({ retentionDays: days }),
    }).then((response) => response.json() as Promise<{ retentionDays: number }>)
    trashRetentionDays.value = saved.retentionDays
    trashRetentionInput.value = saved.retentionDays
  }, `已保存：回收站录像保留 ${days} 天`)
}

// 生成带本地时间戳的导出文件名（roomcontrol-config-yyyyMMdd-HHmm.json）。
function exportFileName() {
  const now = new Date()
  const pad = (value: number) => String(value).padStart(2, '0')
  return `roomcontrol-config-${now.getFullYear()}${pad(now.getMonth() + 1)}${pad(now.getDate())}-${pad(now.getHours())}${pad(now.getMinutes())}.json`
}

// 导出配置：可选附带明文摄像头密码，将响应保存为 Blob 并触发浏览器下载，
// 下载完成后立即释放对象 URL；请求受 TransferTimeoutMs 超时限制。
async function exportConfig() {
  if (exporting.value) return
  exporting.value = true
  configTransferError.value = ''
  try {
    const query = includeSecrets.value ? '?includeSecrets=true' : ''
    const response = await request(`/api/config/export${query}`, { signal: AbortSignal.timeout(TransferTimeoutMs) })
    const blob = await response.blob()
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = url
    link.download = exportFileName()
    document.body.append(link)
    link.click()
    link.remove()
    URL.revokeObjectURL(url)
    emit('notify', {
      message: includeSecrets.value
        ? '配置已导出（含摄像头密码明文），请妥善保管备份文件。'
        : '配置已导出，请妥善保管备份文件。',
      isError: false,
    })
  } catch (error) {
    configTransferError.value = toErrorMessage(error)
  } finally {
    exporting.value = false
  }
}

// 选择导入文件：解析 JSON 并要求为 version=1 的对象，成功后展示预览并弹出
// 「清空并替换全部配置」的危险确认；取消则清空待导入文件。
async function onFileSelected(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return

  configTransferError.value = ''
  pendingFile.value = null
  let text: string
  let preview: ConfigPreview
  try {
    text = await file.text()
    const parsed: unknown = JSON.parse(text)
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      throw new Error('文件内容不是有效的配置对象。')
    }
    preview = parsed as ConfigPreview
  } catch (error) {
    configTransferError.value = error instanceof SyntaxError ? '所选文件不是有效的 JSON。' : toErrorMessage(error)
    return
  }

  if (preview.version !== 1) {
    configTransferError.value = `不支持的配置文件版本（${preview.version ?? '未知'}），请使用当前版本导出的文件。`
    return
  }

  pendingFile.value = { name: file.name, text, preview }
  const confirmed = await confirmAction(
    `导入「${file.name}」将清空并替换当前全部配置，且无法撤销。账号与操作日志不会被修改。`,
    { title: '导入配置', actionLabel: '清空并导入', tone: 'danger' },
  )
  if (!confirmed) {
    cancelImport()
    return
  }
  await confirmImport()
}

// 放弃本次导入并清除待处理文件与错误提示。
function cancelImport() {
  pendingFile.value = null
  configTransferError.value = ''
}

// 执行导入：把原始 JSON 文本作为请求体 POST（带超时），成功后通知父级刷新全部配置，
// 并用返回的统计数量生成提示。
async function confirmImport() {
  const pending = pendingFile.value
  if (!pending || importing.value) return
  pendingFile.value = null
  importing.value = true
  configTransferError.value = ''
  try {
    const response = await request('/api/config/import', {
      method: 'POST',
      body: pending.text,
      signal: AbortSignal.timeout(TransferTimeoutMs),
    })
    const summary = (await response.json()) as ImportSummary
    emit('configImported')
    emit('notify', {
      message: `已导入 ${summary.buildingCount} 个楼栋、${summary.roomCount} 间教室、${summary.controllerCount} 个中控与 ${summary.joinCount} 个控制点。`,
      isError: false,
    })
  } catch (error) {
    configTransferError.value = toErrorMessage(error)
  } finally {
    importing.value = false
  }
}

</script>

<template>
  <div class="panel-body stack">
    <form class="branding-grid" @submit.prevent="saveBranding">
      <div class="logo-preview">
        <BrandLogo :logo-data-url="brandingForm.logoDataUrl" :label="brandingForm.displayName || 'RoomControl'" />
        <div class="logo-actions">
          <label class="btn btn-outline btn-sm">
            上传 Logo
            <input name="logo" type="file" accept="image/png,image/jpeg,image/gif,image/webp" hidden
              @change="onLogoSelected" />
          </label>
          <button v-if="brandingForm.logoDataUrl" type="button" class="btn btn-danger-quiet btn-sm"
            @click="brandingForm.logoDataUrl = null">
            清除 Logo
          </button>
          <span v-else class="form-note">正方形图片，不超过 200 KB。</span>
        </div>
      </div>
      <div class="branding-fields">
        <label class="field">
          显示名称
          <input name="displayName" v-model="brandingForm.displayName" class="input"
            :maxlength="MAX_DISPLAY_NAME_LENGTH" required />
        </label>
        <label class="field">
          副标题
          <input name="subtitle" v-model="brandingForm.subtitle" class="input" :maxlength="MAX_SUBTITLE_LENGTH"
            placeholder="例如：教室中控平台" />
        </label>
        <div class="form-actions is-start">
          <button class="btn btn-primary" :disabled="busy">保存站点信息</button>
        </div>
      </div>
    </form>

    <hr class="divider" />

    <div class="stack">
      <div class="settings-section-head is-flush">
        <div>
          <h3>录像回收站</h3>
          <p class="panel-sub">删除的录像按当前保留天数计算到期时间，到期后自动永久删除；修改天数也影响已有录像。</p>
        </div>
      </div>
      <form class="retention-form" @submit.prevent="saveTrashRetention">
        <label class="field">
          保留天数
          <input name="trashRetentionDays" v-model.number="trashRetentionInput" class="input" type="number" min="1"
            max="3650" step="1" />
        </label>
        <button class="btn btn-primary"
          :disabled="busy || trashRetentionDays === null || trashRetentionInput === trashRetentionDays">
          保存录像设置
        </button>
      </form>
      <p v-if="trashRetentionError" class="form-note is-warning">{{ trashRetentionError }}</p>
    </div>

    <hr class="divider" />

    <div class="stack">
      <div class="settings-section-head is-flush">
        <div>
          <h3>操作日志</h3>
          <p class="panel-sub">
            超过保留天数的记录每天凌晨 3 点自动清理，保存设置后立即清理一次；0 表示永久保留。
          </p>
        </div>
      </div>
      <form class="retention-form" @submit.prevent="saveLogRetention">
        <label class="field">
          保留天数
          <input name="logRetentionDays" v-model.number="logRetentionInput" class="input" type="number" min="0"
            :max="MAX_LOG_RETENTION_DAYS" step="1" />
        </label>
        <button class="btn btn-primary" :disabled="busy || logRetentionInput === logRetentionDays">
          保存日志设置
        </button>
      </form>
      <p v-if="logRetentionError" class="form-note is-warning">{{ logRetentionError }}</p>
    </div>

    <hr class="divider" />

    <div class="stack">
      <div class="settings-section-head is-flush">
        <div>
          <h3>配置导入与导出</h3>
          <p class="panel-sub">备份或恢复站点配置；账号与操作日志不参与导入导出。</p>
        </div>
      </div>
      <div class="panel-split-body">
        <div class="stack">
          <div class="settings-section-head is-flush">
            <div>
              <h3>导出配置</h3>
              <p class="panel-sub">生成 JSON 备份文件，可用于恢复或迁移到其他实例。</p>
            </div>
          </div>
          <div class="stack">
            <div class="form-actions is-start">
              <button type="button" class="btn btn-primary" :disabled="exporting" @click="exportConfig">
                {{ exporting ? '正在导出…' : '导出配置文件' }}
              </button>
            </div>
            <label class="checkbox">
              <input v-model="includeSecrets" type="checkbox" :disabled="exporting" />
              <span>同时导出摄像头密码（文件将包含明文凭据）</span>
            </label>
          </div>
        </div>

        <div class="stack">
          <div class="settings-section-head is-flush">
            <div>
              <h3>导入配置</h3>
              <p class="panel-sub">
                导入会清空并替换当前全部配置，账号与操作日志不受影响；请先导出备份。
              </p>
            </div>
          </div>
          <div class="form-actions is-start">
            <label class="btn btn-primary">
              选择配置文件
              <input type="file" name="configFile" accept="application/json,.json" hidden
                :disabled="importing || exporting" @change="onFileSelected" />
            </label>
          </div>
        </div>
        <div v-if="pendingFile" class="config-summary">
          <strong>{{ pendingFile.name }}</strong>
          <span v-if="exportedAtLabel" class="form-note">导出于 {{ exportedAtLabel }}</span>
          <ul>
            <li v-for="item in previewCounts" :key="item.label">{{ item.label }}：{{ item.value }}</li>
          </ul>
        </div>
        <p v-if="importing" class="form-note">正在导入配置，请稍候…</p>
        <p v-if="configTransferError" class="form-note is-error">{{ configTransferError }}</p>
      </div>
    </div>
  </div>
</template>
