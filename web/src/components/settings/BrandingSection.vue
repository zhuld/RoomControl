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
  // Branding 类型：限定Branding可用的数据形状或取值。
  type Branding,
} from '../../types'
import BrandLogo from '../ui/BrandLogo.vue'

// ConfigPreview 接口：约束Config Preview所需的数据结构及字段类型。
interface ConfigPreview {
  // version 字段：存放version对应的状态、配置或业务数据。
  version?: number
  // exportedAtUtc 字段：存放exported At Utc对应的状态、配置或业务数据。
  exportedAtUtc?: string
  // buildings 字段：存放buildings对应的状态、配置或业务数据。
  buildings?: unknown
  // rooms 字段：存放供界面展示或处理的集合。
  rooms?: unknown
  // schedules 字段：存放schedules对应的状态、配置或业务数据。
  schedules?: unknown
  // manualTasks 字段：存放manual Tasks对应的状态、配置或业务数据。
  manualTasks?: unknown
}

// ImportSummary 接口：约束Import Summary所需的数据结构及字段类型。
interface ImportSummary {
  // buildingCount 字段：存放筛选或汇总后的数量。
  buildingCount: number
  // roomCount 字段：存放筛选或汇总后的数量。
  roomCount: number
  // controllerCount 字段：存放筛选或汇总后的数量。
  controllerCount: number
  // joinCount 字段：存放筛选或汇总后的数量。
  joinCount: number
  // scheduleCount 字段：存放筛选或汇总后的数量。
  scheduleCount: number
  // manualTaskCount 字段：存放筛选或汇总后的数量。
  manualTaskCount: number
}

// props 常量：保存props的当前状态或计算值。
const props = defineProps<{
  // branding 字段：存放branding对应的状态、配置或业务数据。
  branding: Branding
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // brandingSaved 字段：存放branding Saved对应的状态、配置或业务数据。
  brandingSaved: [branding: Branding]
  // configImported 字段：存放config Imported对应的状态、配置或业务数据。
  configImported: []
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
}>()

// busy、run 常量：分别保存解构或声明所得的字段或状态。
const { busy, run } = useAsyncAction((payload) => emit('notify', payload))

// brandingForm 常量：保存branding Form的当前状态或计算值。
const brandingForm = reactive({
  // displayName 字段：存放display Name对应的状态、配置或业务数据。
  displayName: props.branding.displayName,
  // subtitle 字段：存放subtitle对应的状态、配置或业务数据。
  subtitle: props.branding.subtitle,
  // logoDataUrl 字段：存放logo Data Url对应的状态、配置或业务数据。
  logoDataUrl: props.branding.logoDataUrl as string | null,
})

// logRetentionDays 常量：保存log Retention Days的响应式界面状态。
const logRetentionDays = ref<number | null>(null)
// logRetentionInput 常量：保存log Retention Input的响应式界面状态。
const logRetentionInput = ref<number>(DEFAULT_LOG_RETENTION_DAYS)
// logRetentionError 常量：保存当前操作或请求的错误提示。
const logRetentionError = ref('')
// trashRetentionDays 常量：保存trash Retention Days的响应式界面状态。
const trashRetentionDays = ref<number | null>(null)
// trashRetentionInput 常量：保存trash Retention Input的响应式界面状态。
const trashRetentionInput = ref(7)
// trashRetentionError 常量：保存当前操作或请求的错误提示。
const trashRetentionError = ref('')
// exporting 常量：保存exporting的响应式界面状态。
const exporting = ref(false)
// includeSecrets 常量：保存include Secrets的响应式界面状态。
const includeSecrets = ref(false)
// importing 常量：保存importing的响应式界面状态。
const importing = ref(false)
// configTransferError 常量：保存当前操作或请求的错误提示。
const configTransferError = ref('')
// pendingFile 常量：保存pending File的响应式界面状态。
const pendingFile = ref<{ name: string; text: string; preview: ConfigPreview } | null>(null)

// previewCounts 常量：根据依赖状态实时派生preview Counts。
const previewCounts = computed(() => {
  // preview 常量：保存preview的当前状态或计算值。
  const preview = pendingFile.value?.preview
  if (!preview) return []
  // rooms 常量：保存待展示或处理的对象集合。
  const rooms = Array.isArray(preview.rooms)
    ? (preview.rooms as Array<{ controller?: { joins?: unknown[] } | null }>)
    : []
  // controllers 常量：保存controllers的当前状态或计算值。
  const controllers = rooms.filter((room) => Boolean(room?.controller))
  // joins 常量：保存joins的当前状态或计算值。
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

// exportedAtLabel 常量：根据依赖状态实时派生exported At Label。
const exportedAtLabel = computed(() => {
  // value 常量：保存value的当前状态或计算值。
  const value = pendingFile.value?.preview.exportedAtUtc
  return value ? formatDateTime(value) : ''
})

// TransferTimeoutMs 常量：保存Transfer Timeout Ms的当前状态或计算值。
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

// onLogoSelected：响应对应事件并同步应用状态。
function onLogoSelected(event: Event) {
  // input 常量：保存input的当前状态或计算值。
  const input = event.target as HTMLInputElement
  // file 常量：保存file的当前状态或计算值。
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  if (!file.type.startsWith('image/')) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: '请选择 PNG、JPG、SVG 或 WebP 图片。', isError: true })
    return
  }
  if (file.size > MAX_LOGO_BYTES) {
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('notify', { message: 'Logo 文件不能超过 200 KB。', isError: true })
    return
  }

  // reader 常量：保存reader的当前状态或计算值。
  const reader = new FileReader()
  reader.onload = () => {
    brandingForm.logoDataUrl = typeof reader.result === 'string' ? reader.result : null
  }
  reader.onerror = () => emit('notify', { message: '读取图片失败，请重试。', isError: true })
  reader.readAsDataURL(file)
}

// saveBranding：处理与save Branding相关的输入并更新或返回调用方所需状态。
async function saveBranding() {
  await run(async () => {
    // saved 常量：保存saved的当前状态或计算值。
    const saved = await request('/api/branding', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify(brandingForm),
    }).then((response) => response.json() as Promise<Branding>)
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('brandingSaved', saved)
  }, '站点信息已保存')
}

// loadLogRetention：读取所需数据并返回调用方需要的结果。
async function loadLogRetention() {
  try {
    // settings 常量：保存settings的当前状态或计算值。
    const settings = await readJson<{ retentionDays: number }>('/api/logs/settings')
    logRetentionDays.value = settings.retentionDays
    logRetentionInput.value = settings.retentionDays
    logRetentionError.value = ''
  } catch (error) {
    logRetentionError.value = toErrorMessage(error)
  }
}

// saveLogRetention：处理与save Log Retention相关的输入并更新或返回调用方所需状态。
async function saveLogRetention() {
  // days 常量：保存days的当前状态或计算值。
  const days = logRetentionInput.value
  if (!Number.isInteger(days) || days < 0 || days > MAX_LOG_RETENTION_DAYS) {
    logRetentionError.value = `保留天数需为 0–${MAX_LOG_RETENTION_DAYS} 之间的整数，0 表示永久保留。`
    return
  }

  logRetentionError.value = ''
  await run(async () => {
    // saved 常量：保存saved的当前状态或计算值。
    const saved = await request('/api/logs/settings', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: JSON.stringify({ retentionDays: days }),
    }).then((response) => response.json() as Promise<{ retentionDays: number }>)
    logRetentionDays.value = saved.retentionDays
    logRetentionInput.value = saved.retentionDays
  }, days === 0 ? '已保存：永久保留日志' : `已保存：仅保留最近 ${days} 天的记录`)
}

// loadTrashRetention：读取所需数据并返回调用方需要的结果。
async function loadTrashRetention() {
  try {
    // settings 常量：保存settings的当前状态或计算值。
    const settings = await readJson<{ retentionDays: number }>('/api/camera/recordings/trash/settings')
    trashRetentionDays.value = settings.retentionDays
    trashRetentionInput.value = settings.retentionDays
    trashRetentionError.value = ''
  } catch (error) {
    trashRetentionError.value = toErrorMessage(error)
  }
}

// saveTrashRetention：处理与save Trash Retention相关的输入并更新或返回调用方所需状态。
async function saveTrashRetention() {
  // days 常量：保存days的当前状态或计算值。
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
    // saved 常量：保存saved的当前状态或计算值。
    const saved = await request('/api/camera/recordings/trash/settings', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'PUT', body: JSON.stringify({ retentionDays: days }),
    }).then((response) => response.json() as Promise<{ retentionDays: number }>)
    trashRetentionDays.value = saved.retentionDays
    trashRetentionInput.value = saved.retentionDays
  }, `已保存：回收站录像保留 ${days} 天`)
}

// exportFileName：处理与export File Name相关的输入并更新或返回调用方所需状态。
function exportFileName() {
  // now 常量：保存now的当前状态或计算值。
  const now = new Date()
  // pad 常量：保存pad的当前状态或计算值。
  const pad = (value: number) => String(value).padStart(2, '0')
  return `roomcontrol-config-${now.getFullYear()}${pad(now.getMonth() + 1)}${pad(now.getDate())}-${pad(now.getHours())}${pad(now.getMinutes())}.json`
}

// exportConfig：处理与export Config相关的输入并更新或返回调用方所需状态。
async function exportConfig() {
  if (exporting.value) return
  exporting.value = true
  configTransferError.value = ''
  try {
    // query 常量：保存用户输入的筛选条件。
    const query = includeSecrets.value ? '?includeSecrets=true' : ''
    // response 常量：保存response的当前状态或计算值。
    const response = await request(`/api/config/export${query}`, { signal: AbortSignal.timeout(TransferTimeoutMs) })
    // blob 常量：保存blob的当前状态或计算值。
    const blob = await response.blob()
    // url 常量：保存url的当前状态或计算值。
    const url = URL.createObjectURL(blob)
    // link 常量：保存link的当前状态或计算值。
    const link = document.createElement('a')
    link.href = url
    link.download = exportFileName()
    document.body.append(link)
    link.click()
    link.remove()
    URL.revokeObjectURL(url)
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: includeSecrets.value
        ? '配置已导出（含摄像头密码明文），请妥善保管备份文件。'
        : '配置已导出，请妥善保管备份文件。',
      // isError 字段：表示对应条件是否成立或功能是否启用。
      isError: false,
    })
  } catch (error) {
    configTransferError.value = toErrorMessage(error)
  } finally {
    exporting.value = false
  }
}

// onFileSelected：响应对应事件并同步应用状态。
async function onFileSelected(event: Event) {
  // input 常量：保存input的当前状态或计算值。
  const input = event.target as HTMLInputElement
  // file 常量：保存file的当前状态或计算值。
  const file = input.files?.[0]
  input.value = ''
  if (!file) return

  configTransferError.value = ''
  pendingFile.value = null
  // text 变量：保存text的当前状态或计算值。
  let text: string
  // preview 变量：保存preview的当前状态或计算值。
  let preview: ConfigPreview
  try {
    text = await file.text()
    // parsed 常量：保存parsed的当前状态或计算值。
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
  // confirmed 常量：保存confirmed的当前状态或计算值。
  const confirmed = await confirmAction(
    `导入「${file.name}」将清空并替换当前全部配置，且无法撤销。账号与操作日志不会被修改。`,
    { title: '导入配置', actionLabel: '清空并导入', tone: 'danger' },
  )
  if (!confirmed) {
    // cancelImport 方法：执行该对象的cancel Import操作并更新或返回所需状态。
    cancelImport()
    return
  }
  await confirmImport()
}

// cancelImport：处理与cancel Import相关的输入并更新或返回调用方所需状态。
function cancelImport() {
  pendingFile.value = null
  configTransferError.value = ''
}

// confirmImport：处理与confirm Import相关的输入并更新或返回调用方所需状态。
async function confirmImport() {
  // pending 常量：指示相应异步操作是否正在进行。
  const pending = pendingFile.value
  if (!pending || importing.value) return
  pendingFile.value = null
  importing.value = true
  configTransferError.value = ''
  try {
    // response 常量：保存response的当前状态或计算值。
    const response = await request('/api/config/import', {
      // method 字段：存放method对应的状态、配置或业务数据。
      method: 'POST',
      // body 字段：存放body对应的状态、配置或业务数据。
      body: pending.text,
      // signal 字段：存放signal对应的状态、配置或业务数据。
      signal: AbortSignal.timeout(TransferTimeoutMs),
    })
    // summary 常量：保存summary的当前状态或计算值。
    const summary = (await response.json()) as ImportSummary
    // emit 方法：执行该对象的emit操作并更新或返回所需状态。
    emit('configImported')
    emit('notify', {
      // message 字段：存放操作失败信息或提示文本。
      message: `已导入 ${summary.buildingCount} 个楼栋、${summary.roomCount} 间教室、${summary.controllerCount} 个中控与 ${summary.joinCount} 个控制点。`,
      // isError 字段：表示对应条件是否成立或功能是否启用。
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
        <BrandLogo :logo-data-url="brandingForm.logoDataUrl"
          :label="brandingForm.displayName || 'RoomControl'" />
        <div class="logo-actions">
          <label class="btn btn-outline btn-sm">
            上传 Logo
            <input name="logo" type="file" accept="image/png,image/jpeg,image/svg+xml,image/webp" hidden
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
          <input name="trashRetentionDays" v-model.number="trashRetentionInput" class="input" type="number"
            min="1" max="3650" step="1" />
        </label>
        <button class="btn btn-primary" :disabled="busy || trashRetentionDays === null || trashRetentionInput === trashRetentionDays">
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
