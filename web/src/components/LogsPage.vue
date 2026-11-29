<script setup lang="ts">
import { computed, inject, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import {
  PaginationEllipsis,
  PaginationFirst,
  PaginationLast,
  PaginationList,
  PaginationListItem,
  PaginationNext,
  PaginationPrev,
  PaginationRoot,
  SelectContent,
  SelectIcon,
  SelectItem,
  SelectItemText,
  SelectPortal,
  SelectRoot,
  SelectTrigger,
  SelectValue,
  SelectViewport,
} from 'reka-ui'
import { describeStatusLabel, readJson, toErrorMessage } from '../api'
import { formatClock, formatDateTime, formatRelative } from '../lib/format'
import { actionSlotKey } from '../lib/layout'
import { copyText } from '../lib/clipboard'
import { menuSeparator, type MenuItem } from '../lib/menu'
import { showToast } from '../lib/toast'
import type { AuditLog } from '../types'
import ActionMenu from './ui/ActionMenu.vue'
import ContextMenu from './ui/ContextMenu.vue'
import DateField from './ui/DateField.vue'
import EmptyState from './ui/EmptyState.vue'
import UiIcon from './ui/UiIcon.vue'

const categories = [
  { value: '', label: '全部' },
  { value: 'authentication', label: '认证' },
  { value: 'configuration', label: '配置' },
  { value: 'connection', label: '连接' },
  { value: 'control', label: '控制' },
  { value: 'state', label: '状态' },
  { value: 'schedule', label: '任务' },
]

// 操作列显示可读动作；原始接口保留在悬停提示里，便于排查。
const actionLabels: Record<string, string> = {
  'POST /api/auth/login': '登录',
  'POST /api/auth/logout': '退出登录',
  'POST /api/auth/change-password': '修改密码',
  'POST /api/users': '创建账号',
  'PUT /api/users/{id}': '更新账号',
  'DELETE /api/users/{id}': '删除账号',
  'PUT /api/branding': '更新站点信息',
  'PUT /api/logs/settings': '更新日志保留设置',
  'POST /api/buildings': '创建楼栋',
  'PUT /api/buildings/{buildingId}': '重命名楼栋',
  'DELETE /api/buildings/{buildingId}': '删除楼栋',
  'POST /api/buildings/{buildingId}/floors': '创建楼层',
  'PUT /api/floors/{floorId}': '重命名楼层',
  'DELETE /api/floors/{floorId}': '删除楼层',
  'POST /api/rooms': '创建教室',
  'PUT /api/rooms/{roomId}': '更新教室',
  'DELETE /api/rooms/{roomId}': '删除教室',
  'POST /api/rooms/{roomId}/controller': '配置中控',
  'PUT /api/controllers/{controllerId}': '更新中控',
  'DELETE /api/controllers/{controllerId}': '移除中控',
  'POST /api/controllers/{controllerId}/joins': '创建控制点',
  'PUT /api/controllers/{controllerId}/joins/order': '调整控制点顺序',
  'POST /api/controllers/{controllerId}/joins/copy-all': '复制全部控制点到教室',
  'PUT /api/joins/{mappingId}': '更新控制点',
  'DELETE /api/joins/{mappingId}': '删除控制点',
  'POST /api/joins/{mappingId}/copy': '复制控制点到教室',
  'POST /api/joins/{mappingId}/pulse': '发送',
  'POST /api/schedules': '创建自动任务',
  'PUT /api/schedules/groups/{groupId}': '更新自动任务',
  'DELETE /api/schedules/groups/{groupId}': '删除自动任务',
  'DELETE /api/schedules/{scheduleId}': '删除自动任务',
  'POST /api/schedules/groups/{groupId}/pause': '暂停自动任务',
  'POST /api/schedules/groups/{groupId}/resume': '恢复自动任务',
}

function normalizeAction(action: string) {
  return action.replace(/\{(\w+):[^}]+\}/g, '{$1}')
}

function actionLabel(action: string) {
  // 新记录直接保存可读动作；旧记录仍是接口模板，按映射翻译。
  if (!/^(GET|POST|PUT|PATCH|DELETE) \/api\//.test(action)) return action
  const normalized = normalizeAction(action)
  return actionLabels[normalized] ?? normalized
}

async function copyValue(value: string, label: string) {
  if (!value) {
    showToast(`没有可复制的${label}。`, true)
    return
  }
  const ok = await copyText(value)
  showToast(ok ? `已复制${label}。` : `无法访问剪贴板，请手动复制：${value}`, !ok)
}

function filterByActor(actor: string) {
  searchText.value = actor
  currentPage.value = 1
}

function filterByCategory(category: string) {
  selectedCategory.value = category
  currentPage.value = 1
}

function logMenuItems(log: AuditLog): MenuItem[] {
  return [
    {
      key: 'detail',
      label: '查看详情',
      icon: 'info',
      onSelect: () => { detailLog.value = log },
    },
    {
      key: 'copy-target',
      label: '复制对象',
      icon: 'copy',
      onSelect: () => void copyValue(log.target, '对象'),
    },
    {
      key: 'copy-action',
      label: '复制操作',
      icon: 'copy',
      onSelect: () => void copyValue(actionLabel(log.action), '操作'),
    },
    menuSeparator('sep-filter'),
    {
      key: 'filter-actor',
      label: `按操作者「${log.actor}」筛选`,
      icon: 'filter',
      onSelect: () => filterByActor(log.actor),
    },
    {
      key: 'filter-category',
      label: `按分类「${categoryLabel(log.category)}」筛选`,
      icon: 'filter',
      onSelect: () => filterByCategory(log.category),
    },
  ]
}

// 页面停留期间定时静默拉取；页面隐藏或暂停时停止，切回时立即刷新。
const AUTO_REFRESH_MS = 5000
const AUTO_REFRESH_STORAGE_KEY = 'roomcontrol.audit.autorefresh'

const selectedCategory = ref('')
const actionSlot = inject(actionSlotKey, ref<HTMLElement | null>(null))
const searchText = ref('')

// 打开页面时默认只读取近 3 天（含今天）的记录，避免一次拉取全部保留日志。
const DEFAULT_RANGE_DAYS = 3

function toDateInputValue(date: Date) {
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  return `${date.getFullYear()}-${month}-${day}`
}

function resolveDefaultRange() {
  const today = new Date()
  const start = new Date(today.getFullYear(), today.getMonth(), today.getDate() - (DEFAULT_RANGE_DAYS - 1))
  return { from: toDateInputValue(start), to: toDateInputValue(today) }
}

const defaultRange = resolveDefaultRange()
const dateFrom = ref(defaultRange.from)
const dateTo = ref(defaultRange.to)
// 每页固定行数，管理员可按需要切换；选择保存在当前浏览器。
const PAGE_SIZE_OPTIONS = [20, 50, 100, 200]
const PAGE_SIZE_STORAGE_KEY = 'roomcontrol.audit.pagesize'
const storedPageSize = Number(localStorage.getItem(PAGE_SIZE_STORAGE_KEY))
const pageSize = ref(PAGE_SIZE_OPTIONS.includes(storedPageSize) ? storedPageSize : 100)
const currentPage = ref(1)
const logs = ref<AuditLog[]>([])
const loading = ref(false)
const errorMessage = ref('')
const lastRefreshedAt = ref<Date | null>(null)
const autoRefresh = ref(localStorage.getItem(AUTO_REFRESH_STORAGE_KEY) !== '0')
const detailLog = ref<AuditLog | null>(null)

function handleDetailKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') detailLog.value = null
}

// 详情浮层没有自动聚焦到内部按钮，Esc 由窗口级监听兜底。
watch(detailLog, (value) => {
  if (value) window.addEventListener('keydown', handleDetailKeydown)
  else window.removeEventListener('keydown', handleDetailKeydown)
})
let refreshTimer: ReturnType<typeof setInterval> | undefined
let requestInFlight = false
let reloadPending = false
let pointerDownInTable = false

const dateRangeInvalid = computed(
  () => Boolean(dateFrom.value && dateTo.value && dateFrom.value > dateTo.value),
)

watch(autoRefresh, (enabled) => {
  localStorage.setItem(AUTO_REFRESH_STORAGE_KEY, enabled ? '1' : '0')
})

watch(pageSize, (size) => {
  localStorage.setItem(PAGE_SIZE_STORAGE_KEY, String(size))
  currentPage.value = 1
})

// 分类、关键词与日期变化后回到第一页，避免停留在超出范围的页码。
watch([selectedCategory, searchText], () => {
  currentPage.value = 1
})

// 日期区间由服务端筛选，变更后立即重新读取；分类与搜索仍在前端组合过滤。
watch([dateFrom, dateTo], () => {
  currentPage.value = 1
  void loadLogs()
})

const categoryCounts = computed(() => {
  const counts = new Map<string, number>()
  for (const log of logs.value) {
    counts.set(log.category, (counts.get(log.category) ?? 0) + 1)
  }
  return counts
})

const filteredLogs = computed(() => {
  const search = searchText.value.trim().toLocaleLowerCase()
  return logs.value.filter((log) => {
    if (selectedCategory.value && log.category !== selectedCategory.value) return false
    if (!search) return true
    return `${log.action} ${actionLabel(log.action)} ${log.target} ${log.actor}`
      .toLocaleLowerCase()
      .includes(search)
  })
})

const failureCount = computed(
  () => filteredLogs.value.filter((log) => log.statusCode >= 400).length,
)

// 默认日期区间不算用户筛选，空状态文案据此区分「没有记录」与「筛选无结果」。
const hasCustomFilters = computed(
  () =>
    Boolean(selectedCategory.value || searchText.value) ||
    dateFrom.value !== defaultRange.from ||
    dateTo.value !== defaultRange.to,
)

const totalPages = computed(
  () => Math.max(1, Math.ceil(filteredLogs.value.length / pageSize.value)),
)

const pagedLogs = computed(() => {
  const start = (currentPage.value - 1) * pageSize.value
  return filteredLogs.value.slice(start, start + pageSize.value)
})

const rangeStart = computed(() =>
  filteredLogs.value.length ? (currentPage.value - 1) * pageSize.value + 1 : 0,
)

const rangeEnd = computed(() =>
  Math.min(currentPage.value * pageSize.value, filteredLogs.value.length),
)

watch(totalPages, (pages) => {
  if (currentPage.value > pages) currentPage.value = pages
})

function onPageSizeSelect(value: unknown) {
  const next = Number(value)
  if (PAGE_SIZE_OPTIONS.includes(next)) pageSize.value = next
}

function toDateBoundary(date: string, endOfDay: boolean) {
  // 日期输入是浏览器本地日期，转换为 UTC 时间点交给服务端筛选。
  return new Date(`${date}T${endOfDay ? '23:59:59.999' : '00:00:00'}`).toISOString()
}

function buildLogsUrl() {
  const params = new URLSearchParams()
  if (dateFrom.value) params.set('from', toDateBoundary(dateFrom.value, false))
  if (dateTo.value) params.set('to', toDateBoundary(dateTo.value, true))
  const query = params.toString()
  return query ? `/api/logs?${query}` : '/api/logs'
}

function clearDateRange() {
  dateFrom.value = ''
  dateTo.value = ''
}

async function loadLogs(options: { silent?: boolean } = {}) {
  if (dateRangeInvalid.value) {
    errorMessage.value = '开始日期不能晚于结束日期，请调整筛选区间。'
    return
  }
  // 手动刷新与自动刷新不并发；期间产生的刷新请求在本次完成后补读一次。
  if (requestInFlight) {
    reloadPending = true
    return
  }
  requestInFlight = true
  const silent = options.silent === true
  if (!silent) {
    loading.value = true
    errorMessage.value = ''
  }
  try {
    logs.value = await readJson<AuditLog[]>(buildLogsUrl())
    errorMessage.value = ''
    lastRefreshedAt.value = new Date()
  } catch (error) {
    if (!silent || !logs.value.length) {
      errorMessage.value = toErrorMessage(error)
    }
  } finally {
    requestInFlight = false
    if (!silent) loading.value = false
    if (reloadPending) {
      reloadPending = false
      void loadLogs()
    }
  }
}

// 跨天后让默认区间跟随到新的「近 3 天」；用户改过日期时保留其选择。
function followDefaultRange() {
  if (dateFrom.value !== defaultRange.from || dateTo.value !== defaultRange.to) return false
  const next = resolveDefaultRange()
  if (next.from === defaultRange.from && next.to === defaultRange.to) return false
  defaultRange.from = next.from
  defaultRange.to = next.to
  dateFrom.value = next.from
  dateTo.value = next.to
  return true
}

function refreshInBackground() {
  // 正在表格内选择文本时暂停自动刷新，避免重渲染清除已选内容。
  if (!autoRefresh.value || document.hidden || pointerDownInTable || hasLogTableSelection()) return
  // 区间已跟随新日期时由日期监听触发读取，这里不再重复请求。
  if (followDefaultRange()) return
  void loadLogs({ silent: true })
}

function hasLogTableSelection() {
  const selection = window.getSelection()
  if (!selection || selection.isCollapsed || !selection.toString()) return false
  const table = document.querySelector('.audit-table')
  if (!table) return false
  // 选中范围可能从表格内拖到表格外，anchor 或 focus 任一在表内即视为正在选择。
  return [selection.anchorNode, selection.focusNode].some(
    (node) => node !== null && table.contains(node),
  )
}

function handleTablePointerDown() {
  pointerDownInTable = true
}

function handlePointerUp() {
  pointerDownInTable = false
}

function handleVisibilityChange() {
  if (!document.hidden) refreshInBackground()
}

function categoryLabel(category: string) {
  return categories.find((item) => item.value === category)?.label ?? category
}

function countForCategory(category: string) {
  if (!category) return logs.value.length
  return categoryCounts.value.get(category) ?? 0
}

onMounted(() => {
  void loadLogs()
  refreshTimer = setInterval(refreshInBackground, AUTO_REFRESH_MS)
  document.addEventListener('visibilitychange', handleVisibilityChange)
  document.addEventListener('pointerup', handlePointerUp)
  document.addEventListener('pointercancel', handlePointerUp)
})

onBeforeUnmount(() => {
  if (refreshTimer !== undefined) clearInterval(refreshTimer)
  document.removeEventListener('visibilitychange', handleVisibilityChange)
  document.removeEventListener('pointerup', handlePointerUp)
  document.removeEventListener('pointercancel', handlePointerUp)
  window.removeEventListener('keydown', handleDetailKeydown)
})
</script>

<template>
  <div class="workspace-inner">
    <Teleport v-if="actionSlot" :to="actionSlot">
      <div class="workspace-actions">
        <button type="button" class="btn btn-quiet btn-sm" :aria-pressed="autoRefresh"
          @click="autoRefresh = !autoRefresh">
          <UiIcon :name="autoRefresh ? 'pause' : 'play'" :size="14" />
          {{ autoRefresh ? '暂停' : '继续' }}
        </button>
        <button type="button" class="btn btn-quiet" :disabled="loading" @click="loadLogs()">
          <UiIcon name="refresh" :size="16" />{{ loading ? '正在读取…' : '刷新' }}
        </button>
      </div>
    </Teleport>

    <section class="panel" aria-label="操作记录">
      <div class="log-toolbar">
        <div class="audit-toolbar-left">
          <div class="chip-row" role="group" aria-label="按分类筛选">
            <button v-for="category in categories" :key="category.value" type="button" class="chip"
              :class="{ active: selectedCategory === category.value }"
              :aria-pressed="selectedCategory === category.value" @click="selectedCategory = category.value">
              {{ category.label }}
              <span class="chip-count">{{ countForCategory(category.value) }}</span>
            </button>
          </div>
        </div>
        <div class="audit-toolbar-right">
          <div class="audit-date-range" role="group" aria-label="按日期区间筛选">
            <UiIcon name="calendar" :size="15" />
            <DateField v-model="dateFrom" label="开始日期" placeholder="开始日期" class="audit-date-field" />
            <span class="muted">至</span>
            <DateField v-model="dateTo" label="结束日期" placeholder="结束日期" class="audit-date-field" />
            <button v-if="dateFrom || dateTo" type="button" class="btn btn-quiet btn-sm" @click="clearDateRange">
              清除
            </button>
          </div>
          <div class="search-field">
            <UiIcon name="search" :size="15" />
            <input name="searchText" v-model="searchText" class="input" type="search" placeholder="搜索对象或操作"
              aria-label="搜索对象或操作" />
          </div>
        </div>
      </div>

      <div v-if="errorMessage" class="banner is-danger audit-banner" role="alert">
        <UiIcon name="alert" :size="16" />
        <div>
          <strong>读取记录失败</strong>
          <p>{{ errorMessage }}</p>
          <p v-if="logs.length">下方仍显示上一次成功读取的记录。</p>
        </div>
      </div>
      <div class="main-table-head audit-table">
        <div>时间</div>
        <div>分类</div>
        <div>对象</div>
        <div>操作</div>
        <div>操作者</div>
        <div>结果</div>
        <div aria-hidden="true"></div>
      </div>
      <div v-if="loading && !logs.length" class="audit-message" role="status">
        <span class="loading-inline"><span class="spinner"></span>正在加载操作记录…</span>
      </div>

      <EmptyState v-else-if="!filteredLogs.length" icon="audit" :title="hasCustomFilters ? '没有符合条件的记录' : '近 3 天暂无操作记录'"
        :description="hasCustomFilters
          ? '调整分类、搜索词或日期区间后再试。'
          : '清除日期区间或调整起始日期可查看更早的记录。'" />

      <div v-else class="table-wrap audit-table-wrap" @pointerdown="handleTablePointerDown">

        <ContextMenu v-for="log in pagedLogs" :key="log.id" :items="logMenuItems(log)"
          :label="`操作记录 ${log.id} 快捷操作`">
          <div class="main-table-body audit-table">
            <div class="log-time">
              <span class="is-strong">{{ formatDateTime(log.occurredAtUtc) }}</span>
              <span class="block text-2xs muted">{{ formatRelative(log.occurredAtUtc) }}</span>
            </div>
            <div>
              <span class="log-category" :class="`category-${log.category}`">{{ categoryLabel(log.category) }}</span>
            </div>
            <div><span class="log-target" :title="log.target">{{ log.target || '—' }}</span></div>
            <div class="log-action" :title="log.action">{{ actionLabel(log.action) }}</div>
            <div>{{ log.actor }}</div>
            <div>
              <span v-if="log.statusCode > 0" class="log-status" :class="{ 'is-failed': log.statusCode >= 400 }">
                <span class="dot" :class="log.statusCode >= 400 ? 'is-danger' : 'is-success'"></span>
                {{ describeStatusLabel(log.statusCode) }}
                <span class="log-status-code">{{ log.statusCode }}</span>
              </span>
              <span v-else class="log-status is-pending">—</span>
            </div>
            <div class="table-actions">
              <ActionMenu :items="logMenuItems(log)" :label="`操作记录 ${log.id} 快捷操作`" />
            </div>
          </div>
        </ContextMenu>
      </div>

      <footer class="panel-foot audit-foot">
        <span>
          显示 {{ rangeStart }}–{{ rangeEnd }} 条 / 共 {{ filteredLogs.length }} 条
          <template v-if="logs.length !== filteredLogs.length">（已读取 {{ logs.length }} 条）</template>
          <template v-if="failureCount"> · 其中 {{ failureCount }} 条失败</template>
        </span>
        <div class="audit-pagination">
          <label class="audit-page-size">
            每页
            <SelectRoot :model-value="String(pageSize)" @update:model-value="onPageSizeSelect">
              <SelectTrigger as-child>
                <button type="button" class="select select-trigger audit-page-size-trigger" aria-label="每页行数">
                  <SelectValue as-child>
                    <span class="select-label">{{ pageSize }}</span>
                  </SelectValue>
                  <SelectIcon as-child>
                    <UiIcon class="select-chevron" name="chevron-right" :size="12" />
                  </SelectIcon>
                </button>
              </SelectTrigger>
              <SelectPortal>
                <SelectContent class="select-popover" position="popper" :side-offset="4" align="start">
                  <SelectViewport>
                    <SelectItem v-for="size in PAGE_SIZE_OPTIONS" :key="size" :value="String(size)" class="select-option">
                      <SelectItemText>{{ size }}</SelectItemText>
                    </SelectItem>
                  </SelectViewport>
                </SelectContent>
              </SelectPortal>
            </SelectRoot>
            条
          </label>
          <PaginationRoot v-model:page="currentPage" :items-per-page="pageSize" :total="filteredLogs.length"
            :sibling-count="1" show-edges>
            <PaginationList v-slot="{ items }" class="pagination-list">
              <PaginationFirst class="btn btn-quiet btn-sm pagination-edge" aria-label="第一页">
                <UiIcon name="chevrons-left" :size="14" />
              </PaginationFirst>
              <PaginationPrev class="btn btn-quiet btn-sm">上一页</PaginationPrev>
              <template v-for="(item, index) in items" :key="index">
                <PaginationListItem v-if="item.type === 'page'" :value="item.value!" class="btn btn-quiet btn-sm
                  pagination-page">
                  {{ item.value }}
                </PaginationListItem>
                <PaginationEllipsis v-else class="pagination-ellipsis">…</PaginationEllipsis>
              </template>
              <PaginationNext class="btn btn-quiet btn-sm">下一页</PaginationNext>
              <PaginationLast class="btn btn-quiet btn-sm pagination-edge" aria-label="最后一页">
                <UiIcon name="chevrons-right" :size="14" />
              </PaginationLast>
            </PaginationList>
          </PaginationRoot>
        </div>
        <span>
          {{ autoRefresh ? '每 5 秒自动刷新' : '自动刷新已暂停' }} · 最近刷新
          {{ lastRefreshedAt ? formatClock(lastRefreshedAt) : '—' }}
        </span>
      </footer>
    </section>

    <div v-if="detailLog" class="dialog-overlay" @click.self="detailLog = null" @keydown.esc.stop.prevent="detailLog = null">
      <section class="dialog is-wide" role="dialog" aria-modal="true" aria-labelledby="log-detail-title">
        <header class="dialog-head">
          <span class="dialog-icon">
            <UiIcon name="audit" :size="20" />
          </span>
          <div class="dialog-head-copy">
            <h2 id="log-detail-title">操作记录详情</h2>
            <span>{{ formatDateTime(detailLog.occurredAtUtc) }} · {{ formatRelative(detailLog.occurredAtUtc) }}</span>
          </div>
        </header>
        <dl class="log-detail-grid dialog-body">
          <dt>分类</dt>
          <dd>{{ categoryLabel(detailLog.category) }}</dd>
          <dt>对象</dt>
          <dd class="mono">{{ detailLog.target || '—' }}</dd>
          <dt>操作</dt>
          <dd>
            {{ actionLabel(detailLog.action) }}
            <span v-if="actionLabel(detailLog.action) !== detailLog.action" class="block text-2xs muted mono">
              {{ detailLog.action }}
            </span>
          </dd>
          <dt>操作者</dt>
          <dd>{{ detailLog.actor }}</dd>
          <dt>结果</dt>
          <dd>
            <span v-if="detailLog.statusCode > 0" class="log-status" :class="{ 'is-failed': detailLog.statusCode >= 400 }">
              <span class="dot" :class="detailLog.statusCode >= 400 ? 'is-danger' : 'is-success'"></span>
              {{ describeStatusLabel(detailLog.statusCode) }}
              <span class="log-status-code">{{ detailLog.statusCode }}</span>
            </span>
            <span v-else class="muted">—</span>
          </dd>
          <dt>记录编号</dt>
          <dd class="mono text-xs">{{ detailLog.id }}</dd>
        </dl>
        <div class="dialog-actions">
          <button type="button" class="btn btn-quiet" @click="detailLog = null">关闭</button>
        </div>
      </section>
    </div>
  </div>
</template>
