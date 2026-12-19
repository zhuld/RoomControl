<script setup lang="ts">
import { onMounted, reactive, ref, watch } from 'vue'
import { readJson, request, toErrorMessage } from '../../api'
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

const props = defineProps<{
  branding: Branding
}>()

const emit = defineEmits<{
  brandingSaved: [branding: Branding]
  notify: [payload: { message: string; isError: boolean }]
}>()

const { busy, run } = useAsyncAction((payload) => emit('notify', payload))

const brandingForm = reactive({
  displayName: props.branding.displayName,
  subtitle: props.branding.subtitle,
  logoDataUrl: props.branding.logoDataUrl as string | null,
})

const logRetentionDays = ref<number | null>(null)
const logRetentionInput = ref<number>(DEFAULT_LOG_RETENTION_DAYS)
const logRetentionError = ref('')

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
})

function onLogoSelected(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  if (!file.type.startsWith('image/')) {
    emit('notify', { message: '请选择 PNG、JPG、SVG 或 WebP 图片。', isError: true })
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

async function saveBranding() {
  await run(async () => {
    const saved = await request('/api/branding', {
      method: 'PUT',
      body: JSON.stringify(brandingForm),
    }).then((response) => response.json() as Promise<Branding>)
    emit('brandingSaved', saved)
  }, '站点信息已保存')
}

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
  </div>
</template>
