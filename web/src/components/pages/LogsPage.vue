<script setup lang="ts">
import { computed, inject, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { describeStatusLabel, readJson, toErrorMessage } from '../../api'
import { formatClock, formatDateTime, formatRelative } from '../../lib/format'
import { actionSlotKey } from '../../lib/layout'
import { copyTextNotice } from '../../lib/clipboard'
import { menuSeparator, type MenuItem } from '../../lib/menu'
import { useUiPreferences } from '../../composables/useUiPreferences'
import { showToast } from '../../lib/toast'
import type { AuditLog, AuditLogCounts, AuditLogDayCount, AuditLogPage } from '../../types'
import ContextMenu from '../ui/ContextMenu.vue'
import DateField from '../ui/DateField.vue'
import EmptyState from '../ui/EmptyState.vue'
import SelectField from '../ui/SelectField.vue'
import UiIcon from '../ui/UiIcon.vue'

// 与服务端审计分类一一对应的筛选项；空值表示不限制分类。
const categories = [
  { value: '', label: '全部' },
  { value: 'authentication', label: '认证' },
  { value: 'configuration', label: '配置' },
  { value: 'camera', label: '摄像头' },
  { value: 'connection', label: '连接' },
  { value: 'control', label: '控制' },
  { value: 'state', label: '状态' },
  { value: 'schedule', label: '任务' },
]

// 复制单元格内容；内容为空或浏览器拒绝写入剪贴板时通过 toast 提示。
async function copyValue(value: string, label: string) {
  if (!value) {
    showToast(`没有可复制的${label}。`, true)
    return
  }
  const notice = await copyTextNotice(value, label)
  showToast(notice.message, notice.isError)
}

// 按操作者快速筛选并回到第一页，触发防抖重新查询。
function filterByActor(actor: string) {
  searchText.value = actor
  currentPage.value = 1
}

// 按分类快速筛选并回到第一页。
function filterByCategory(category: string) {
  selectedCategory.value = category
  currentPage.value = 1
}

// 单条日志右键菜单：查看详情、复制字段，或按操作者/分类进一步筛选。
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
      onSelect: () => void copyValue(log.action, '操作'),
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
const { preferences } = useUiPreferences()

// 当前筛选条件：分类、关键词与日期区间均提交给服务端分页查询。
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
// 每页固定行数，选择跟随当前用户保存。
const PAGE_SIZE_OPTIONS = [20, 50, 100, 200]
const pageSize = ref(preferences.auditPageSize)
const currentPage = ref(1)
const logs = ref<AuditLog[]>([])
// 服务端分页后列表只保留当前页；计数与总数覆盖整个筛选区间。
const totalLogs = ref(0)
// 未套用分类筛选时的总条数，供「全部」分类显示。
const allLogsTotal = ref(0)
const categoryCounts = ref<Record<string, number>>({})
// 列表加载态、错误提示、最近刷新时间与自动刷新开关；详情弹层记录当前查看的日志。
const loading = ref(false)
const errorMessage = ref('')
const lastRefreshedAt = ref<Date | null>(null)
const autoRefresh = ref(preferences.auditAutoRefresh)
const detailLog = ref<AuditLog | null>(null)

// 详情弹层打开期间监听 Esc，作为点击遮罩之外的关闭方式。
function handleDetailKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') detailLog.value = null
}

// 详情浮层没有自动聚焦到内部按钮，Esc 由窗口级监听兜底。
watch(detailLog, (value) => {
  if (value) window.addEventListener('keydown', handleDetailKeydown)
  else window.removeEventListener('keydown', handleDetailKeydown)
})
// 自动刷新与筛选防抖定时器；请求串行化避免慢响应覆盖新条件，表格拖选期间暂停自动刷新。
let refreshTimer: ReturnType<typeof setInterval> | undefined
let reloadTimer: ReturnType<typeof setTimeout> | undefined
let requestInFlight = false
let reloadPending = false
let pointerDownInTable = false

// 起止日期都填写且顺序颠倒时禁止请求，直接给出校验提示。
const dateRangeInvalid = computed(
  () => Boolean(dateFrom.value && dateTo.value && dateFrom.value > dateTo.value),
)

watch(autoRefresh, (enabled) => {
  preferences.auditAutoRefresh = enabled
})

// 用户改动筛选后回到第一页，并合并短时间内的重复请求。
function scheduleReload(delay = 0) {
  if (reloadTimer !== undefined) clearTimeout(reloadTimer)
  reloadTimer = setTimeout(() => {
    reloadTimer = undefined
    void loadLogs()
  }, delay)
}

watch(pageSize, (size) => {
  preferences.auditPageSize = size
  currentPage.value = 1
  scheduleReload()
})

watch([selectedCategory, currentPage], () => {
  scheduleReload()
})

// 关键词由服务端筛选，输入停顿后再请求，避免逐字符查询。
watch(searchText, () => {
  currentPage.value = 1
  scheduleReload(300)
})

// 日期区间由服务端筛选，变更后立即重新读取。
watch([dateFrom, dateTo], () => {
  currentPage.value = 1
  scheduleReload()
})

const failureCount = computed(
  () => logs.value.filter((log) => log.statusCode >= 400).length,
)

// 默认日期区间不算用户筛选，空状态文案据此区分「没有记录」与「筛选无结果」。
const hasCustomFilters = computed(
  () =>
    Boolean(selectedCategory.value || searchText.value) ||
    dateFrom.value !== defaultRange.from ||
    dateTo.value !== defaultRange.to,
)

const totalPages = computed(
  () => Math.max(1, Math.ceil(totalLogs.value / pageSize.value)),
)

// 页码序列：首尾常驻，当前页两侧各留一页，间距过大时折叠为省略号。
const pageItems = computed<(number | 'ellipsis')[]>(() => {
  const total = totalPages.value
  const current = currentPage.value
  if (total <= 7) return Array.from({ length: total }, (_, index) => index + 1)
  const start = Math.max(2, current - 1)
  const end = Math.min(total - 1, current + 1)
  const items: (number | 'ellipsis')[] = [1]
  if (start > 2) items.push('ellipsis')
  for (let page = start; page <= end; page += 1) items.push(page)
  if (end < total - 1) items.push('ellipsis')
  items.push(total)
  return items
})

// 下拉选项由固定页大小列表生成，字符串值以适配 SelectField 的 v-model。
const pageSizeOptions = PAGE_SIZE_OPTIONS.map((size) => ({ value: String(size), label: String(size) }))

const rangeStart = computed(() =>
  totalLogs.value ? (currentPage.value - 1) * pageSize.value + 1 : 0,
)

const rangeEnd = computed(() => (currentPage.value - 1) * pageSize.value + logs.value.length)

watch(totalPages, (pages) => {
  if (currentPage.value > pages) currentPage.value = pages
})

function onPageSizeSelect(value: string) {
  const next = Number(value)
  if (PAGE_SIZE_OPTIONS.includes(next)) pageSize.value = next
}

function toDateBoundary(date: string, endOfDay: boolean) {
  // 日期输入是浏览器本地日期，转换为 UTC 时间点交给服务端筛选。
  return new Date(`${date}T${endOfDay ? '23:59:59.999' : '00:00:00'}`).toISOString()
}

function buildDateParams() {
  const params = new URLSearchParams()
  if (dateFrom.value) params.set('from', toDateBoundary(dateFrom.value, false))
  if (dateTo.value) params.set('to', toDateBoundary(dateTo.value, true))
  return params
}

// 日志分页请求：分类、关键词、日期区间与 pageSize/offset 一起交给服务端筛选。
function buildLogsUrl() {
  const params = buildDateParams()
  if (selectedCategory.value) params.set('category', selectedCategory.value)
  const search = searchText.value.trim()
  if (search) params.set('q', search)
  params.set('limit', String(pageSize.value))
  params.set('offset', String((currentPage.value - 1) * pageSize.value))
  return `/api/logs?${params}`
}

// 分类计数只按关键词和日期区间统计，不带当前分类筛选，供分类标签显示全局数量。
function buildCountsUrl() {
  const params = buildDateParams()
  const search = searchText.value.trim()
  if (search) params.set('q', search)
  return `/api/logs/counts?${params}`
}

// 清空起止日期后恢复为不限制日期范围。
function clearDateRange() {
  dateFrom.value = ''
  dateTo.value = ''
}

// 日历标记：按月份缓存有记录的日期；日期选择器每次打开或切换月份时重新读取当月标记。
const monthMarks = ref<Record<string, string[]>>({})
const monthMarkRequests = new Map<string, Promise<void>>()
const markedDates = computed(() => Object.values(monthMarks.value).flat())

function loadMonthMarks(year: number, month: number) {
  // 先归一化月份，让上一年的 12 月与日历中的 12 月共用同一份缓存。
  const start = new Date(year, month, 1)
  const end = new Date(start.getFullYear(), start.getMonth() + 1, 0, 23, 59, 59, 999)
  const key = `${start.getFullYear()}-${start.getMonth()}`
  // 同一月份的重复请求复用进行中的 Promise，避免日历反复打开时重复拉取。
  const pending = monthMarkRequests.get(key)
  if (pending) return pending
  const params = new URLSearchParams({
    from: start.toISOString(),
    to: end.toISOString(),
    utcOffsetMinutes: String(-start.getTimezoneOffset()),
  })
  const request = (async () => {
    try {
      const days = await readJson<AuditLogDayCount[]>(`/api/logs/days?${params}`)
      monthMarks.value = {
        ...monthMarks.value,
        [key]: days.filter((day) => day.count > 0).map((day) => day.date),
      }
    } catch {
      // 标记只是辅助信息，读取失败时保持原样，不影响日志列表。
    } finally {
      monthMarkRequests.delete(key)
    }
  })()
  monthMarkRequests.set(key, request)
  return request
}

function handleDateViewMonth(year: number, month: number) {
  void loadMonthMarks(year, month)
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
    const page = await readJson<AuditLogPage>(buildLogsUrl())
    const counts = await readJson<AuditLogCounts>(buildCountsUrl()).catch(() => null)
    logs.value = page.items
    totalLogs.value = page.total
    if (counts) {
      allLogsTotal.value = counts.total
      categoryCounts.value = Object.fromEntries(
        counts.categories.map((item) => [item.category, item.count]),
      )
    }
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
  if (!category) return allLogsTotal.value
  return categoryCounts.value[category] ?? 0
}

onMounted(() => {
  void loadLogs()
  // 预取当月与上月标记，首次打开日期选择器时即可看到圆点。
  const now = new Date()
  void loadMonthMarks(now.getFullYear(), now.getMonth())
  void loadMonthMarks(now.getFullYear(), now.getMonth() - 1)
  refreshTimer = setInterval(refreshInBackground, AUTO_REFRESH_MS)
  document.addEventListener('visibilitychange', handleVisibilityChange)
  document.addEventListener('pointerup', handlePointerUp)
  document.addEventListener('pointercancel', handlePointerUp)
})

onBeforeUnmount(() => {
  if (refreshTimer !== undefined) clearInterval(refreshTimer)
  if (reloadTimer !== undefined) clearTimeout(reloadTimer)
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
              <span class="chip-count" :key="countForCategory(category.value)">{{ countForCategory(category.value)
                }}</span>
            </button>
          </div>
        </div>
        <div class="audit-toolbar-right">
          <div class="audit-date-range" role="group" aria-label="按日期区间筛选">
            <DateField v-model="dateFrom" label="开始日期" placeholder="开始日期" class="audit-date-field"
              :marked-dates="markedDates" @view-month-change="handleDateViewMonth" />
            <span class="muted">至</span>
            <DateField v-model="dateTo" label="结束日期" placeholder="结束日期" class="audit-date-field"
              :marked-dates="markedDates" @view-month-change="handleDateViewMonth" />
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
          <span>{{ errorMessage }}</span>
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
      </div>
      <div v-if="loading && !logs.length" class="audit-message" role="status">
        <span class="loading-inline"><span class="spinner"></span>正在加载操作记录…</span>
      </div>

      <EmptyState v-else-if="!logs.length" icon="audit" :title="hasCustomFilters ? '没有符合条件的记录' : '近 3 天暂无操作记录'"
        :description="hasCustomFilters
          ? '调整分类、搜索词或日期区间后再试。'
          : '清除日期区间或调整起始日期可查看更早的记录。'" />

      <div v-else class="table-wrap audit-table-wrap" @pointerdown="handleTablePointerDown">

        <ContextMenu v-for="log in logs" :key="log.id" :items="logMenuItems(log)"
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
            <div class="log-action" :title="log.action">{{ log.action }}</div>
            <div>{{ log.actor }}</div>
            <div>
              <span v-if="log.statusCode > 0" class="log-status" :class="{ 'is-failed': log.statusCode >= 400 }">
                <span class="dot" :class="log.statusCode >= 400 ? 'is-danger' : 'is-success'"></span>
                {{ describeStatusLabel(log.statusCode) }}
                <span class="log-status-code" :title="`HTTP 状态码 ${log.statusCode}`">{{ log.statusCode }}</span>
              </span>
              <span v-else class="log-status is-pending">—</span>
            </div>

          </div>
        </ContextMenu>
      </div>

      <footer class="panel-foot audit-foot">
        <span>
          显示 {{ rangeStart }}–{{ rangeEnd }} 条 / 共 {{ totalLogs }} 条
          <template v-if="failureCount"> · 本页 {{ failureCount }} 条失败</template>
        </span>
        <div class="audit-pagination">
          <label class="audit-page-size">
            每页
            <SelectField :model-value="String(pageSize)" :options="pageSizeOptions" label="每页行数"
              @update:model-value="onPageSizeSelect" />
            条
          </label>
          <nav class="pagination-list" aria-label="分页">
            <button type="button" class="btn btn-quiet btn-sm pagination-edge" aria-label="第一页"
              :disabled="currentPage <= 1" @click="currentPage = 1">
              <UiIcon name="chevrons-left" :size="14" />
            </button>
            <button type="button" class="btn btn-quiet btn-sm" :disabled="currentPage <= 1"
              @click="currentPage -= 1">上一页</button>
            <template v-for="(item, index) in pageItems" :key="index">
              <button v-if="item !== 'ellipsis'" type="button" class="btn btn-quiet btn-sm pagination-page"
                :class="{ 'is-selected': item === currentPage }"
                :aria-current="item === currentPage ? 'page' : undefined" @click="currentPage = item">
                {{ item }}
              </button>
              <span v-else class="pagination-ellipsis">…</span>
            </template>
            <button type="button" class="btn btn-quiet btn-sm" :disabled="currentPage >= totalPages"
              @click="currentPage += 1">下一页</button>
            <button type="button" class="btn btn-quiet btn-sm pagination-edge" aria-label="最后一页"
              :disabled="currentPage >= totalPages" @click="currentPage = totalPages">
              <UiIcon name="chevrons-right" :size="14" />
            </button>
          </nav>
        </div>
        <span>
          {{ autoRefresh ? '每 5 秒自动刷新' : '自动刷新已暂停' }} · 最近刷新
          {{ lastRefreshedAt ? formatClock(lastRefreshedAt) : '—' }}
        </span>
      </footer>
    </section>

    <Transition name="modal">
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
            <dd>{{ detailLog.action }}</dd>
            <dt>操作者</dt>
            <dd>{{ detailLog.actor }}</dd>
            <dt>结果</dt>
            <dd>
              <span v-if="detailLog.statusCode > 0" class="log-status" :class="{ 'is-failed': detailLog.statusCode >= 400 }">
                <span class="dot" :class="detailLog.statusCode >= 400 ? 'is-danger' : 'is-success'"></span>
                {{ describeStatusLabel(detailLog.statusCode) }}
                <span class="log-status-code" :title="`HTTP 状态码 ${detailLog.statusCode}`">{{ detailLog.statusCode }}</span>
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
    </Transition>
  </div>
</template>
