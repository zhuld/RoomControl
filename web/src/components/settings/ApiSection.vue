<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { readJson, toErrorMessage } from '../../api'
import { apiGroups, type ApiGroupId } from '../../lib/apiAnnotations'
import { formatDateTime } from '../../lib/format'
import {
  parseOpenApiOperations,
  withoutInternalPaths,
  type ApiOperationView,
  type OpenApiDocument,
} from '../../lib/openapi'
import { showToast } from '../../lib/toast'
import EmptyState from '../ui/EmptyState.vue'
import UiIcon from '../ui/UiIcon.vue'

// API 接口页：读取服务端 OpenAPI 文档，完整列出全部接口并叠加中文注释。
// 接口清单来自 /api/openapi/v1.json，后端新增接口后刷新即可显示，无需修改前端清单。

// 向设置页上报接口数量与读取状态，用于导航步骤右侧的状态提示。
const emit = defineEmits<{
  summary: [payload: { done: boolean; summary: string }]
}>()

// 参数位置的中文标签。
const parameterLocationLabels: Record<string, string> = {
  path: '路径',
  query: '查询',
  header: '请求头',
  cookie: 'Cookie',
}

// 当前加载的 OpenAPI 文档与加载状态。
const apiDocument = ref<OpenApiDocument | null>(null)
const loading = ref(true)
const saving = ref(false)
const loadError = ref('')
const lastUpdatedAt = ref<Date | null>(null)
// 搜索关键词与当前选中的接口分组。
const search = ref('')
const groupFilter = ref<ApiGroupId | 'all'>('all')
// 已展开详情的接口键集合；刷新文档后保留展开状态。
const expandedKeys = ref<Set<string>>(new Set())
// 请求序号用于丢弃过期响应，卸载或重新加载时旧响应不再覆盖状态。
let requestToken = 0
let unmounted = false

// 解析后的全部接口；始终来自 OpenAPI 文档本身，确保接口清单完整。
const operations = computed(() => (apiDocument.value ? parseOpenApiOperations(apiDocument.value) : []))

// 每个分组的接口数量；分组顺序取自 apiGroups 定义。
const groupsWithCounts = computed(() =>
  apiGroups
    .map((group) => ({
      ...group,
      count: operations.value.filter((operation) => operation.group === group.id).length,
    }))
    .filter((group) => group.count > 0),
)

// 搜索关键词规范化为小写，用于匹配方法、路径、标题、说明与参数名。
const normalizedQuery = computed(() => search.value.trim().toLowerCase())

// 按分组与搜索条件过滤后的接口；无筛选条件时展示全部接口。
const filteredOperations = computed(() => {
  const query = normalizedQuery.value
  return operations.value.filter((operation) => {
    if (groupFilter.value !== 'all' && operation.group !== groupFilter.value) return false
    if (!query) return true
    const haystack = [
      operation.method,
      operation.path,
      operation.summary,
      operation.description,
      operation.permission,
      ...operation.parameters.map((parameter) => parameter.name),
    ]
    return haystack.some((value) => value.toLowerCase().includes(query))
  })
})

// 按分组聚合过滤结果；空分组不渲染。
const groupedOperations = computed(() =>
  groupsWithCounts.value
    .map((group) => ({
      ...group,
      operations: filteredOperations.value.filter((operation) => operation.group === group.id),
    }))
    .filter((group) => group.operations.length > 0),
)

// 尚未匹配到中文注释的接口数量，用于提示文档新增了接口。
const unannotatedCount = computed(
  () => operations.value.filter((operation) => !operation.annotated).length,
)

// OpenAPI 文档的版本与标题信息。
const documentMeta = computed(() => {
  const doc = apiDocument.value
  if (!doc) return ''
  const parts: string[] = []
  if (doc.openapi) parts.push(`OpenAPI ${doc.openapi}`)
  if (doc.info?.title) parts.push(doc.info.title)
  if (doc.info?.version) parts.push(`文档版本 ${doc.info.version}`)
  return parts.join(' · ')
})

const lastUpdatedLabel = computed(() =>
  lastUpdatedAt.value ? formatDateTime(lastUpdatedAt.value) : '',
)

const summaryText = computed(() => {
  if (loadError.value) return '接口文档读取失败'
  if (!apiDocument.value) return '正在读取接口文档'
  return `${operations.value.length} 个接口`
})

const summaryDone = computed(() => !loadError.value)

watch(
  [summaryText, summaryDone],
  () => emit('summary', { done: summaryDone.value, summary: summaryText.value }),
  { immediate: true },
)

// 读取 OpenAPI 文档；失败时保留已有文档，避免刷新失败清空当前内容。
async function loadDocument() {
  const token = ++requestToken
  loading.value = true
  loadError.value = ''
  try {
    const doc = await readJson<OpenApiDocument>('/api/openapi/v1.json')
    if (unmounted || token !== requestToken) return
    apiDocument.value = doc
    lastUpdatedAt.value = new Date()
  } catch (error) {
    if (unmounted || token !== requestToken) return
    loadError.value = toErrorMessage(error)
  } finally {
    if (token === requestToken) loading.value = false
  }
}

// 切换单个接口的详情展开状态；创建新集合以触发视图更新。
function toggleDetails(key: string) {
  const next = new Set(expandedKeys.value)
  if (next.has(key)) next.delete(key)
  else next.add(key)
  expandedKeys.value = next
}

// 清空搜索与分组筛选，恢复完整接口列表。
function clearFilters() {
  search.value = ''
  groupFilter.value = 'all'
}

// 保存当前 OpenAPI 文档为本地 JSON 文件；保存前删除内部接口路径，避免内部契约随文件外传。
function saveOpenApiDocument() {
  if (!apiDocument.value || saving.value) return
  saving.value = true
  try {
    const content = `${JSON.stringify(withoutInternalPaths(apiDocument.value), null, 2)}\n`
    const blob = new Blob([content], { type: 'application/json;charset=utf-8' })
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = url
    link.download = 'RoomControl.OpenApi.json'
    document.body.append(link)
    link.click()
    link.remove()
    URL.revokeObjectURL(url)
    showToast('OpenAPI 文档已保存。', false)
  } catch (error) {
    showToast(toErrorMessage(error), true)
  } finally {
    saving.value = false
  }
}

// 参数位置的中文标签，未知位置保持原值。
function locationLabel(location: string) {
  return parameterLocationLabels[location] ?? location
}

// 状态码的语义色调：2xx 成功、3xx 提示、4xx 警告、5xx 错误。
function statusTone(status: string) {
  if (status.startsWith('2')) return 'success'
  if (status.startsWith('3')) return 'info'
  if (status.startsWith('4')) return 'warning'
  if (status.startsWith('5')) return 'danger'
  return 'neutral'
}

// 字段附加说明拼接为一行文本；无附加信息时显示占位符。
function fieldNotes(field: { notes: string[] }) {
  return field.notes.length > 0 ? field.notes.join('；') : '—'
}

// 判断筛选后是否没有任何结果，用于展示空状态。
const hasActiveFilter = computed(
  () => groupFilter.value !== 'all' || normalizedQuery.value.length > 0,
)

// 接口行是否展开；独立函数供模板复用。
function isExpanded(operation: ApiOperationView) {
  return expandedKeys.value.has(operation.key)
}

onMounted(() => {
  void loadDocument()
})

onBeforeUnmount(() => {
  unmounted = true
  requestToken += 1
})
</script>

<template>
  <div class="panel-body stack api-section">
    <div class="api-toolbar">
      <div class="settings-section-head is-flush">
        <div>
          <h3>OpenAPI 接口目录</h3>
          <p class="panel-sub">
            读取服务端 /api/openapi/v1.json，完整展示全部对外接口与中文注释。
            <span v-if="documentMeta">{{ documentMeta }}</span>
          </p>
        </div>
      </div>
      <div class="status-toolbar-actions">
        <label class="api-search">
          <span class="sr-only">搜索接口</span>
          <UiIcon name="search" :size="14" />
          <input v-model="search" class="input" type="search" placeholder="搜索方法、路径、说明或参数名…" autocomplete="off" />
        </label>
        <button type="button" class="btn btn-quiet btn-sm" :disabled="loading" @click="loadDocument">
          <UiIcon name="refresh" :size="14" />
          {{ loading ? '刷新中…' : '刷新' }}
        </button>
        <button type="button" class="btn btn-quiet btn-sm" :disabled="!apiDocument || saving"
          @click="saveOpenApiDocument">
          <UiIcon name="save" :size="14" />
          {{ saving ? '保存中…' : '保存' }}
        </button>
      </div>
    </div>

    <div v-if="loadError" class="banner is-danger" role="alert">
      <UiIcon name="alert" :size="16" />
      <div>
        <strong>{{ apiDocument ? '接口文档刷新失败' : '接口文档读取失败' }}</strong>
        <p>{{ loadError }}</p>
      </div>
      <button type="button" class="btn btn-quiet btn-sm" :disabled="loading" @click="loadDocument">
        {{ loading ? '正在重试…' : '重试' }}
      </button>
    </div>

    <div v-if="apiDocument && unannotatedCount > 0" class="banner is-warning" role="status">
      <UiIcon name="info" :size="16" />
      <div>
        <strong>有 {{ unannotatedCount }} 个接口尚未补充中文注释</strong>
        <p>这些接口按 OpenAPI 原文展示，可在 web/src/lib/apiAnnotations.ts 中补充说明。</p>
      </div>
    </div>

    <div v-if="!apiDocument && loading" class="loading-inline">正在读取 OpenAPI 文档…</div>

    <template v-if="apiDocument">
      <div class="api-controls">
        <div class="chip-row api-groups" role="group" aria-label="按接口分组筛选">
          <button type="button" class="chip" :class="{ active: groupFilter === 'all' }" @click="groupFilter = 'all'">
            全部
            <span class="chip-count">{{ operations.length }}</span>
          </button>
          <button v-for="group in groupsWithCounts" :key="group.id" type="button" class="chip"
            :class="{ active: groupFilter === group.id }" :title="group.description" @click="groupFilter = group.id">
            {{ group.label }}
            <span class="chip-count">{{ group.count }}</span>
          </button>
        </div>
      </div>

      <div v-if="!operations.length" class="api-empty">
        <EmptyState icon="terminal" title="OpenAPI 文档中没有接口" description="请确认后端已正确导出 /api/openapi/v1.json 文档。" />
      </div>

      <div v-else-if="!filteredOperations.length" class="api-empty">
        <EmptyState icon="search" title="没有匹配的接口" description="尝试调整搜索关键词或切换接口分组。">
          <button v-if="hasActiveFilter" type="button" class="btn btn-quiet btn-sm" @click="clearFilters">
            清除筛选
          </button>
        </EmptyState>
      </div>

      <template v-else>
        <section v-for="group in groupedOperations" :key="group.id" class="api-group" :aria-label="group.label">
          <header class="api-group-head">
            <div class="api-group-title">
              <h4>{{ group.label }}</h4>
              <span class="api-group-desc">{{ group.description }}</span>
            </div>
            <span class="api-group-count">{{ group.operations.length }} 个接口</span>
          </header>

          <div class="api-list">
            <article v-for="operation in group.operations" :key="operation.key" class="api-op"
              :class="{ 'is-open': isExpanded(operation) }">
              <div class="api-op-head">
                <span class="api-method" :class="`is-${operation.method.toLowerCase()}`">
                  {{ operation.method }}
                </span>
                <code class="api-path">{{ operation.path }}</code>
                <span class="api-permission" :title="`访问权限：${operation.permission}`">
                  {{ operation.permission }}
                </span>
                <button type="button" class="btn btn-ghost btn-sm api-toggle" :aria-expanded="isExpanded(operation)"
                  :title="isExpanded(operation) ? '收起接口详情' : '展开接口详情'" @click="toggleDetails(operation.key)">
                  {{ isExpanded(operation) ? '收起' : '详情' }}
                  <UiIcon :name="isExpanded(operation) ? 'chevron-up' : 'chevron-down'" :size="12" />
                </button>
              </div>

              <div class="api-op-copy">
                <strong class="api-op-summary">{{ operation.summary }}</strong>
                <span v-if="operation.method !== 'GET' || !isExpanded(operation)" class="api-op-desc">
                  {{ operation.description }}
                </span>
              </div>

              <div v-if="isExpanded(operation)" class="api-op-detail">
                <div v-if="!operation.annotated" class="form-note is-warning">
                  该接口来自 OpenAPI 自动生成，尚未补充中文注释。
                </div>

                <section v-if="operation.parameters.length" class="api-detail-block">
                  <h5>请求参数</h5>
                  <div class="table-wrap">
                    <table class="api-table">
                      <thead>
                        <tr>
                          <th>参数名</th>
                          <th>位置</th>
                          <th>必填</th>
                          <th>类型</th>
                          <th>说明</th>
                        </tr>
                      </thead>
                      <tbody>
                        <tr v-for="parameter in operation.parameters" :key="`${parameter.location}-${parameter.name}`">
                          <td><code>{{ parameter.name }}</code></td>
                          <td>{{ locationLabel(parameter.location) }}</td>
                          <td>{{ parameter.required ? '是' : '否' }}</td>
                          <td><code>{{ parameter.type }}</code></td>
                          <td>{{ parameter.description || '—' }}</td>
                        </tr>
                      </tbody>
                    </table>
                  </div>
                </section>

                <section v-if="operation.requestBody" class="api-detail-block">
                  <div class="api-detail-title">
                    <h5>请求体</h5>
                    <span v-if="operation.requestBody.required" class="api-required">必填</span>
                    <code class="api-content-type">{{ operation.requestBody.contentType }}</code>
                  </div>
                  <div class="api-schema-line">
                    <span class="api-schema-label">类型</span>
                    <code>{{ operation.requestBody.type }}</code>
                  </div>
                  <div v-if="operation.requestBody.fields.length" class="table-wrap">
                    <table class="api-table">
                      <thead>
                        <tr>
                          <th>字段</th>
                          <th>类型</th>
                          <th>必填</th>
                          <th>说明</th>
                        </tr>
                      </thead>
                      <tbody>
                        <tr v-for="field in operation.requestBody.fields" :key="field.name">
                          <td><code>{{ field.name }}</code></td>
                          <td><code>{{ field.type }}</code></td>
                          <td>{{ field.required ? '是' : '否' }}</td>
                          <td>{{ fieldNotes(field) }}</td>
                        </tr>
                      </tbody>
                    </table>
                  </div>
                </section>

                <section v-if="operation.responses.length" class="api-detail-block">
                  <h5>响应</h5>
                  <p v-if="operation.method === 'GET'" class="api-get-data-description">
                    <strong>获取的数据说明：</strong>{{ operation.description }}
                  </p>
                  <div class="api-response-list">
                    <div v-for="response in operation.responses" :key="response.status" class="api-response">
                      <div class="api-response-head">
                        <span class="api-status" :class="`is-${statusTone(response.status)}`">
                          {{ response.status }}
                        </span>
                        <span class="api-status-text">{{ response.statusText }}</span>
                        <code v-if="response.schema" class="api-model-ref">{{ response.schema.type }}</code>
                        <span v-if="response.description" class="api-response-desc">
                          {{ response.description }}
                        </span>
                      </div>
                      <template v-if="response.schema && response.schema.fields.length">
                        <div class="table-wrap">
                          <table class="api-table">
                            <thead>
                              <tr>
                                <th>字段</th>
                                <th>类型</th>
                                <th>必填</th>
                                <th>说明</th>
                              </tr>
                            </thead>
                            <tbody>
                              <tr v-for="field in response.schema.fields" :key="field.name">
                                <td><code>{{ field.name }}</code></td>
                                <td><code>{{ field.type }}</code></td>
                                <td>{{ field.required ? '是' : '否' }}</td>
                                <td>{{ fieldNotes(field) }}</td>
                              </tr>
                            </tbody>
                          </table>
                        </div>
                      </template>
                    </div>
                  </div>
                  <div
                    v-if="operation.method === 'GET' &&
                      operation.responseFields.length &&
                      !operation.responses.some((response) =>
                        response.status.startsWith('2') &&
                        response.schema?.fields.length,
                      )"
                    class="api-response-fields"
                  >
                    <h5>返回字段说明</h5>
                    <div class="table-wrap">
                      <table class="api-table">
                        <thead>
                          <tr>
                            <th>数据项</th>
                            <th>类型</th>
                            <th>说明</th>
                          </tr>
                        </thead>
                        <tbody>
                          <tr v-for="field in operation.responseFields" :key="field.name">
                            <td><code>{{ field.name }}</code></td>
                            <td><code>{{ field.type }}</code></td>
                            <td>{{ field.description }}</td>
                          </tr>
                        </tbody>
                      </table>
                    </div>
                  </div>
                </section>
              </div>
            </article>
          </div>
        </section>
      </template>

      <span v-if="lastUpdatedLabel" class="form-note">最后更新：{{ lastUpdatedLabel }}</span>
    </template>
  </div>
</template>
