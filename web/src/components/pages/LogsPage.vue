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

// categories 常量：保存categories的当前状态或计算值。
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

// copyValue：处理与copy Value相关的输入并更新或返回调用方所需状态。
async function copyValue(value: string, label: string) {
  if (!value) {
    // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
    showToast(`没有可复制的${label}。`, true)
    return
  }
  // notice 常量：保存notice的当前状态或计算值。
  const notice = await copyTextNotice(value, label)
  // showToast 方法：执行该对象的show Toast操作并更新或返回所需状态。
  showToast(notice.message, notice.isError)
}

// filterByActor：处理与filter By Actor相关的输入并更新或返回调用方所需状态。
function filterByActor(actor: string) {
  searchText.value = actor
  currentPage.value = 1
}

// filterByCategory：处理与filter By Category相关的输入并更新或返回调用方所需状态。
function filterByCategory(category: string) {
  selectedCategory.value = category
  currentPage.value = 1
}

// logMenuItems：处理与log Menu Items相关的输入并更新或返回调用方所需状态。
function logMenuItems(log: AuditLog): MenuItem[] {
  return [
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'detail',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '查看详情',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'info',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => { detailLog.value = log },
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy-target',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制对象',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void copyValue(log.target, '对象'),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'copy-action',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: '复制操作',
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'copy',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => void copyValue(log.action, '操作'),
    },
    menuSeparator('sep-filter'),
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'filter-actor',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: `按操作者「${log.actor}」筛选`,
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'filter',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => filterByActor(log.actor),
    },
    {
      // key 字段：存放key对应的状态、配置或业务数据。
      key: 'filter-category',
      // label 字段：存放label对应的状态、配置或业务数据。
      label: `按分类「${categoryLabel(log.category)}」筛选`,
      // icon 字段：存放icon对应的状态、配置或业务数据。
      icon: 'filter',
      // onSelect 字段：存放on Select对应的状态、配置或业务数据。
      onSelect: () => filterByCategory(log.category),
    },
  ]
}

// 页面停留期间定时静默拉取；页面隐藏或暂停时停止，切回时立即刷新。
const AUTO_REFRESH_MS = 5000
// preferences 常量：保存preferences的当前状态或计算值。
const { preferences } = useUiPreferences()

// selectedCategory 常量：保存当前选中项或应用状态。
const selectedCategory = ref('')
// actionSlot 常量：保存action Slot的响应式界面状态。
const actionSlot = inject(actionSlotKey, ref<HTMLElement | null>(null))
// searchText 常量：保存search Text的响应式界面状态。
const searchText = ref('')

// 打开页面时默认只读取近 3 天（含今天）的记录，避免一次拉取全部保留日志。
const DEFAULT_RANGE_DAYS = 3

// toDateInputValue：处理与to Date Input Value相关的输入并更新或返回调用方所需状态。
function toDateInputValue(date: Date) {
  // month 常量：保存month的当前状态或计算值。
  const month = String(date.getMonth() + 1).padStart(2, '0')
  // day 常量：保存day的当前状态或计算值。
  const day = String(date.getDate()).padStart(2, '0')
  return `${date.getFullYear()}-${month}-${day}`
}

// resolveDefaultRange：处理与resolve Default Range相关的输入并更新或返回调用方所需状态。
function resolveDefaultRange() {
  // today 常量：保存today的当前状态或计算值。
  const today = new Date()
  // start 常量：保存start的当前状态或计算值。
  const start = new Date(today.getFullYear(), today.getMonth(), today.getDate() - (DEFAULT_RANGE_DAYS - 1))
  return { from: toDateInputValue(start), to: toDateInputValue(today) }
}

// defaultRange 常量：保存default Range的当前状态或计算值。
const defaultRange = resolveDefaultRange()
// dateFrom 常量：保存date From的响应式界面状态。
const dateFrom = ref(defaultRange.from)
// dateTo 常量：保存date To的响应式界面状态。
const dateTo = ref(defaultRange.to)
// 每页固定行数，选择跟随当前用户保存。
const PAGE_SIZE_OPTIONS = [20, 50, 100, 200]
// pageSize 常量：保存筛选或汇总后的数量。
const pageSize = ref(preferences.auditPageSize)
// currentPage 常量：保存当前选中项或应用状态。
const currentPage = ref(1)
// logs 常量：保存待展示或处理的对象集合。
const logs = ref<AuditLog[]>([])
// 服务端分页后列表只保留当前页；计数与总数覆盖整个筛选区间。
const totalLogs = ref(0)
// 未套用分类筛选时的总条数，供「全部」分类显示。
const allLogsTotal = ref(0)
// categoryCounts 常量：保存category Counts的响应式界面状态。
const categoryCounts = ref<Record<string, number>>({})
// loading 常量：指示相应异步操作是否正在进行。
const loading = ref(false)
// errorMessage 常量：保存当前操作或请求的错误提示。
const errorMessage = ref('')
// lastRefreshedAt 常量：保存相关事件或状态的时间值。
const lastRefreshedAt = ref<Date | null>(null)
// autoRefresh 常量：保存auto Refresh的响应式界面状态。
const autoRefresh = ref(preferences.auditAutoRefresh)
// detailLog 常量：保存detail Log的响应式界面状态。
const detailLog = ref<AuditLog | null>(null)

// handleDetailKeydown：响应对应事件并同步应用状态。
function handleDetailKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') detailLog.value = null
}

// 详情浮层没有自动聚焦到内部按钮，Esc 由窗口级监听兜底。
watch(detailLog, (value) => {
  if (value) window.addEventListener('keydown', handleDetailKeydown)
  else window.removeEventListener('keydown', handleDetailKeydown)
})
// refreshTimer 变量：保存定时器句柄，用于启动或清理。
let refreshTimer: ReturnType<typeof setInterval> | undefined
// reloadTimer 变量：保存定时器句柄，用于启动或清理。
let reloadTimer: ReturnType<typeof setTimeout> | undefined
// requestInFlight 变量：保存request In Flight的当前状态或计算值。
let requestInFlight = false
// reloadPending 变量：指示相应异步操作是否正在进行。
let reloadPending = false
// pointerDownInTable 变量：保存pointer Down In Table的当前状态或计算值。
let pointerDownInTable = false

// dateRangeInvalid 常量：保存关联对象的唯一标识。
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
  // scheduleReload 方法：执行该对象的schedule Reload操作并更新或返回所需状态。
  scheduleReload()
})

watch([selectedCategory, currentPage], () => {
  // scheduleReload 方法：执行该对象的schedule Reload操作并更新或返回所需状态。
  scheduleReload()
})

// 关键词由服务端筛选，输入停顿后再请求，避免逐字符查询。
watch(searchText, () => {
  currentPage.value = 1
  // scheduleReload 方法：执行该对象的schedule Reload操作并更新或返回所需状态。
  scheduleReload(300)
})

// 日期区间由服务端筛选，变更后立即重新读取。
watch([dateFrom, dateTo], () => {
  currentPage.value = 1
  // scheduleReload 方法：执行该对象的schedule Reload操作并更新或返回所需状态。
  scheduleReload()
})

// failureCount 常量：保存筛选或汇总后的数量。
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

// totalPages 常量：根据依赖状态实时派生total Pages。
const totalPages = computed(
  () => Math.max(1, Math.ceil(totalLogs.value / pageSize.value)),
)

// 页码序列：首尾常驻，当前页两侧各留一页，间距过大时折叠为省略号。
const pageItems = computed<(number | 'ellipsis')[]>(() => {
  // total 常量：保存筛选或汇总后的数量。
  const total = totalPages.value
  // current 常量：保存当前选中项或应用状态。
  const current = currentPage.value
  if (total <= 7) return Array.from({ length: total }, (_, index) => index + 1)
  // start 常量：保存start的当前状态或计算值。
  const start = Math.max(2, current - 1)
  // end 常量：保存end的当前状态或计算值。
  const end = Math.min(total - 1, current + 1)
  // items 常量：保存待展示或处理的对象集合。
  const items: (number | 'ellipsis')[] = [1]
  if (start > 2) items.push('ellipsis')
  for (let page = start; page <= end; page += 1) items.push(page)
  if (end < total - 1) items.push('ellipsis')
  items.push(total)
  return items
})

// pageSizeOptions 常量：保存界面选项及展示元数据。
const pageSizeOptions = PAGE_SIZE_OPTIONS.map((size) => ({ value: String(size), label: String(size) }))

// rangeStart 常量：根据依赖状态实时派生range Start。
const rangeStart = computed(() =>
  totalLogs.value ? (currentPage.value - 1) * pageSize.value + 1 : 0,
)

// rangeEnd 常量：根据依赖状态实时派生range End。
const rangeEnd = computed(() => (currentPage.value - 1) * pageSize.value + logs.value.length)

watch(totalPages, (pages) => {
  if (currentPage.value > pages) currentPage.value = pages
})

// onPageSizeSelect：响应对应事件并同步应用状态。
function onPageSizeSelect(value: string) {
  // next 常量：保存next的当前状态或计算值。
  const next = Number(value)
  if (PAGE_SIZE_OPTIONS.includes(next)) pageSize.value = next
}

// toDateBoundary：处理与to Date Boundary相关的输入并更新或返回调用方所需状态。
function toDateBoundary(date: string, endOfDay: boolean) {
  // 日期输入是浏览器本地日期，转换为 UTC 时间点交给服务端筛选。
  return new Date(`${date}T${endOfDay ? '23:59:59.999' : '00:00:00'}`).toISOString()
}

// buildDateParams：根据输入参数构造供后续流程使用的数据。
function buildDateParams() {
  // params 常量：保存params的当前状态或计算值。
  const params = new URLSearchParams()
  if (dateFrom.value) params.set('from', toDateBoundary(dateFrom.value, false))
  if (dateTo.value) params.set('to', toDateBoundary(dateTo.value, true))
  return params
}

// buildLogsUrl：根据输入参数构造供后续流程使用的数据。
function buildLogsUrl() {
  // params 常量：保存params的当前状态或计算值。
  const params = buildDateParams()
  if (selectedCategory.value) params.set('category', selectedCategory.value)
  // search 常量：保存用户输入的筛选条件。
  const search = searchText.value.trim()
  if (search) params.set('q', search)
  params.set('limit', String(pageSize.value))
  params.set('offset', String((currentPage.value - 1) * pageSize.value))
  return `/api/logs?${params}`
}

// buildCountsUrl：根据输入参数构造供后续流程使用的数据。
function buildCountsUrl() {
  // params 常量：保存params的当前状态或计算值。
  const params = buildDateParams()
  // search 常量：保存用户输入的筛选条件。
  const search = searchText.value.trim()
  if (search) params.set('q', search)
  return `/api/logs/counts?${params}`
}

// clearDateRange：清空相应状态、选择或提示。
function clearDateRange() {
  dateFrom.value = ''
  dateTo.value = ''
}

// 日历标记：按月份缓存有记录的日期；日期选择器每次打开或切换月份时重新读取当月标记。
const monthMarks = ref<Record<string, string[]>>({})
// monthMarkRequests 常量：保存month Mark Requests的当前状态或计算值。
const monthMarkRequests = new Map<string, Promise<void>>()
// markedDates 常量：根据依赖状态实时派生marked Dates。
const markedDates = computed(() => Object.values(monthMarks.value).flat())

// loadMonthMarks：读取所需数据并返回调用方需要的结果。
function loadMonthMarks(year: number, month: number) {
  // 先归一化月份，让上一年的 12 月与日历中的 12 月共用同一份缓存。
  const start = new Date(year, month, 1)
  // end 常量：保存end的当前状态或计算值。
  const end = new Date(start.getFullYear(), start.getMonth() + 1, 0, 23, 59, 59, 999)
  // key 常量：保存key的当前状态或计算值。
  const key = `${start.getFullYear()}-${start.getMonth()}`
  // pending 常量：指示相应异步操作是否正在进行。
  const pending = monthMarkRequests.get(key)
  if (pending) return pending
  // params 常量：保存params的当前状态或计算值。
  const params = new URLSearchParams({
    // from 字段：存放from对应的状态、配置或业务数据。
    from: start.toISOString(),
    // to 字段：存放to对应的状态、配置或业务数据。
    to: end.toISOString(),
    // utcOffsetMinutes 字段：存放utc Offset Minutes对应的状态、配置或业务数据。
    utcOffsetMinutes: String(-start.getTimezoneOffset()),
  })
  // request 常量：保存request的当前状态或计算值。
  const request = (async () => {
    try {
      // days 常量：保存days的当前状态或计算值。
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

// handleDateViewMonth：响应对应事件并同步应用状态。
function handleDateViewMonth(year: number, month: number) {
  void loadMonthMarks(year, month)
}

// loadLogs：读取所需数据并返回调用方需要的结果。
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
  // silent 常量：保存silent的当前状态或计算值。
  const silent = options.silent === true
  if (!silent) {
    loading.value = true
    errorMessage.value = ''
  }
  try {
    // page 常量：保存page的当前状态或计算值。
    const page = await readJson<AuditLogPage>(buildLogsUrl())
    // counts 常量：保存counts的当前状态或计算值。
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
  // next 常量：保存next的当前状态或计算值。
  const next = resolveDefaultRange()
  if (next.from === defaultRange.from && next.to === defaultRange.to) return false
  defaultRange.from = next.from
  defaultRange.to = next.to
  dateFrom.value = next.from
  dateTo.value = next.to
  return true
}

// refreshInBackground：重新读取相关状态并刷新界面或缓存。
function refreshInBackground() {
  // 正在表格内选择文本时暂停自动刷新，避免重渲染清除已选内容。
  if (!autoRefresh.value || document.hidden || pointerDownInTable || hasLogTableSelection()) return
  // 区间已跟随新日期时由日期监听触发读取，这里不再重复请求。
  if (followDefaultRange()) return
  void loadLogs({ silent: true })
}

// hasLogTableSelection：判断输入是否满足相应条件并返回布尔结果。
function hasLogTableSelection() {
  // selection 常量：保存selection的当前状态或计算值。
  const selection = window.getSelection()
  if (!selection || selection.isCollapsed || !selection.toString()) return false
  // table 常量：保存table的当前状态或计算值。
  const table = document.querySelector('.audit-table')
  if (!table) return false
  // 选中范围可能从表格内拖到表格外，anchor 或 focus 任一在表内即视为正在选择。
  return [selection.anchorNode, selection.focusNode].some(
    (node) => node !== null && table.contains(node),
  )
}

// handleTablePointerDown：响应对应事件并同步应用状态。
function handleTablePointerDown() {
  pointerDownInTable = true
}

// handlePointerUp：响应对应事件并同步应用状态。
function handlePointerUp() {
  pointerDownInTable = false
}

// handleVisibilityChange：响应对应事件并同步应用状态。
function handleVisibilityChange() {
  if (!document.hidden) refreshInBackground()
}

// categoryLabel：处理与category Label相关的输入并更新或返回调用方所需状态。
function categoryLabel(category: string) {
  return categories.find((item) => item.value === category)?.label ?? category
}

// countForCategory：处理与count For Category相关的输入并更新或返回调用方所需状态。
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
                <span class="log-status-code">{{ log.statusCode }}</span>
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
    </Transition>
  </div>
</template>
