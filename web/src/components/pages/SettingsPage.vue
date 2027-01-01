<script setup lang="ts">
import { computed, inject, ref, watch } from 'vue'
import { readJson, toErrorMessage } from '../../api'
import { actionSlotKey } from '../../lib/layout'
import { canAccessSettingsSection } from '../../lib/settings'
import { useSlidingIndicator } from '../../lib/sliding-indicator'
import {
  settingsSectionMeta,
  settingsSections,
  themeOptions,
  type AutomationTarget,
  type Branding,
  type BuildingOption,
  type ControllerTypeOption,
  type CurrentUser,
  type Density,
  type FeedbackTone,
  type ManualTask,
  type MotionPreference,
  type Room,
  type Schedule,
  type SettingsSection,
  type ThemeName,
} from '../../types'
import ApiSection from '../settings/ApiSection.vue'
import AppearanceSection from '../settings/AppearanceSection.vue'
import AutomationSection from '../settings/AutomationSection.vue'
import BrandingSection from '../settings/BrandingSection.vue'
import ControllersSection from '../settings/ControllersSection.vue'
import LocationsSection from '../settings/LocationsSection.vue'
import ManualTasksSection from '../settings/ManualTasksSection.vue'
import RoomsSection from '../settings/RoomsSection.vue'
import StatusSection from '../settings/StatusSection.vue'
import UsersSection from '../settings/UsersSection.vue'
import StatusPill from '../ui/StatusPill.vue'
import UiIcon from '../ui/UiIcon.vue'

// 配置页外壳：步骤导航、接入检查与分区渲染；各分区的表单与请求逻辑位于独立的 Section 组件。
// 各分区共享的站点数据由父级注入，子分区通过事件请求重新加载或通知变更。
const props = defineProps<{
  rooms: Room[]
  branding: Branding
  theme: ThemeName
  density: Density
  motion: MotionPreference
  section: SettingsSection
  currentUser: CurrentUser | null
  focusRoomId?: string
  schedules: Schedule[]
  manualTasks: ManualTask[]
  selectedRoomId: string
  automationTarget: AutomationTarget | null
  now: Date
}>()

const emit = defineEmits<{
  roomsChanged: []
  brandingSaved: [branding: Branding]
  notify: [payload: { message: string; isError: boolean }]
  themeChanged: [theme: ThemeName]
  densityChanged: [density: Density]
  motionChanged: [motion: MotionPreference]
  sectionChanged: [section: SettingsSection]
  selectRoom: [roomId: string]
  automationChanged: []
  manualTasksChanged: []
  configImported: []
}>()

// 导航步骤展示项：由 settingsSections 静态信息和实时进度合并而成。
interface SetupStep {
  value: SettingsSection
  title: string
  icon: string
  summary: string
  done: boolean
}

// 接入检查项：指出当前配置缺口，并可跳转到对应分区或教室处理。
interface HealthItem {
  id: string
  tone: FeedbackTone
  text: string
  actionLabel: string
  section: SettingsSection
  roomId?: string
}

// 只有管理员能读取楼栋/中控类型并编辑接入配置。
const canManageSettings = computed(() => props.currentUser?.role === 'admin')
const actionSlot = inject(actionSlotKey, ref<HTMLElement | null>(null))
const setupLoading = ref(false)
const setupLoadError = ref('')
const buildings = ref<BuildingOption[]>([])
const controllerTypes = ref<ControllerTypeOption[]>([])
// 中控分区的选中教室由外壳持有，切换分区后仍保留上次选择；跳转时由 jumpTo 指定目标。
const controllersRoomId = ref('')
// 状态分区加载后把健康摘要回写到导航步骤。
const statusSummary = ref({ done: true, summary: '服务运行状态' })
// API 接口分区读取 OpenAPI 文档后回写接口数量与加载状态。
const apiSummary = ref({ done: true, summary: 'OpenAPI 接口文档' })

const totalFloorCount = computed(() =>
  buildings.value.reduce((sum, building) => sum + building.floors.length, 0),
)

const configuredRoomCount = computed(() => props.rooms.filter((room) => room.controller).length)
const joinCount = computed(() =>
  props.rooms.reduce((sum, room) => sum + (room.controller?.joins.length ?? 0), 0),
)
const roomsWithoutController = computed(() => props.rooms.filter((room) => !room.controller))
const controllersWithoutJoins = computed(() =>
  props.rooms.filter((room) => room.controller && room.controller.joins.length === 0),
)

// 同一任务可覆盖多间教室，接口会为每间教室返回一个目标；按 GroupId 合并后计数。
const activeAutomationCount = computed(() => {
  const groups = new Set<string>()
  for (const schedule of props.schedules) {
    if (schedule.enabled) groups.add(schedule.groupId ?? schedule.id)
  }
  return groups.size
})

// 外观步骤摘要使用主题的可读名称，未知主题回退原值。
const currentThemeLabel = computed(
  () => themeOptions.find((option) => option.value === props.theme)?.label ?? props.theme,
)

// 步骤顺序与标题取自 settingsSections，这里只补充随数据变化的进度；缺键会由类型检查发现。
const setupSteps = computed<SetupStep[]>(() => {
  const progress: Record<SettingsSection, Pick<SetupStep, 'summary' | 'done'>> = {
    branding: {
      summary: props.branding.displayName || '未命名站点',
      done: Boolean(props.branding.displayName.trim()),
    },
    locations: {
      summary: `${buildings.value.length} 栋 · ${totalFloorCount.value} 层`,
      done: buildings.value.length > 0 && totalFloorCount.value > 0,
    },
    rooms: {
      summary: `${props.rooms.length} 间`,
      done: props.rooms.length > 0,
    },
    controllers: {
      summary: `${configuredRoomCount.value}/${props.rooms.length} 接入 · ${joinCount.value} 个控制点`,
      done: props.rooms.length > 0 && roomsWithoutController.value.length === 0,
    },
    automation: {
      summary: activeAutomationCount.value ? `${activeAutomationCount.value} 个启用任务` : '暂无启用任务',
      done: activeAutomationCount.value > 0,
    },
    'manual-tasks': {
      summary: props.manualTasks.length ? `${props.manualTasks.length} 个手动任务` : '暂无手动任务',
      done: props.manualTasks.length > 0,
    },
    users: {
      summary: '管理员 / 操作员 / 观看员',
      done: true,
    },
    appearance: {
      summary: `主题：${currentThemeLabel.value}`,
      done: currentThemeLabel.value !== null && currentThemeLabel.value !== undefined,
    },
    status: {
      summary: statusSummary.value.summary,
      done: statusSummary.value.done,
    },
    api: {
      summary: apiSummary.value.summary,
      done: apiSummary.value.done,
    },
  }

  return settingsSections.map((section) => ({
    value: section.value,
    title: section.title,
    icon: section.icon,
    ...progress[section.value],
  }))
})

const visibleSteps = computed(() =>
  setupSteps.value.filter((step) => canAccessSettingsSection(step.value, props.currentUser?.role)),
)

// 当前步骤若不在角色可访问范围内，回退到第一个可见步骤，避免越权渲染配置内容。
const activeSection = computed<SettingsSection>(() =>
  visibleSteps.value.some((step) => step.value === props.section)
    ? props.section
    : (visibleSteps.value[0]?.value ?? 'appearance'),
)

const meta = computed(() => settingsSectionMeta[activeSection.value])

// 步骤导航的选中滑块与主侧栏共用同一套测量逻辑。
const {
  trackEl: navTrackEl,
  indicatorStyle: navIndicatorStyle,
  indicatorReady: navIndicatorReady,
  indicatorVisible: navIndicatorVisible,
  setItemRef: setStepRef,
} = useSlidingIndicator(() => activeSection.value)

// 把步骤导航的模板 ref 交给滑动指示器测量位置。
function setNavTrackRef(el: unknown) {
  navTrackEl.value = el instanceof HTMLElement ? el : null
}

// 汇总会导致操作台不可信的配置缺口，供顶部阻塞项面板展示。
const healthItems = computed<HealthItem[]>(() => {
  const items: HealthItem[] = []
  if (!buildings.value.length) {
    items.push({
      id: 'no-buildings',
      tone: 'warning',
      text: '尚未创建楼栋，教室无法选择位置。',
      actionLabel: '去添加',
      section: 'locations',
    })
  }
  if (!props.rooms.length) {
    items.push({
      id: 'no-rooms',
      tone: 'warning',
      text: '尚未创建教室，控制台没有可操作的房间。',
      actionLabel: '去添加',
      section: 'rooms',
    })
  }
  if (roomsWithoutController.value.length) {
    items.push({
      id: 'missing-controllers',
      tone: 'danger',
      text: `${roomsWithoutController.value.length} 间教室尚未接入中控。`,
      actionLabel: '去接入',
      section: 'controllers',
      roomId: roomsWithoutController.value[0]?.id,
    })
  }
  if (controllersWithoutJoins.value.length) {
    items.push({
      id: 'missing-joins',
      tone: 'warning',
      text: `${controllersWithoutJoins.value.length} 个中控还没有控制点，无法下发指令。`,
      actionLabel: '去配置',
      section: 'controllers',
      roomId: controllersWithoutJoins.value[0]?.id,
    })
  }
  return items
})

const healthOk = computed(() => healthItems.value.length === 0)

watch(
  () => props.focusRoomId,
  (roomId) => {
    if (roomId && props.rooms.some((room) => room.id === roomId)) {
      controllersRoomId.value = roomId
    }
  },
  { immediate: true },
)

watch(
  () => props.rooms,
  (rooms) => {
    if (!rooms.some((room) => room.id === controllersRoomId.value)) {
      controllersRoomId.value = rooms[0]?.id ?? ''
    }
  },
  { immediate: true },
)

// 并行加载楼栋与中控类型；任一失败都保留错误供页面提示并允许重试。
async function loadSetupData() {
  setupLoading.value = true
  setupLoadError.value = ''
  try {
    await Promise.all([loadBuildings(), loadControllerTypes()])
  } catch (error) {
    setupLoadError.value = toErrorMessage(error)
  } finally {
    setupLoading.value = false
  }
}

// 楼栋、中控类型接口仅管理员可读，操作员只维护定时任务时无需拉取。
watch(
  canManageSettings,
  (allowed) => {
    if (allowed) {
      void loadSetupData()
    }
  },
  { immediate: true },
)

async function loadBuildings() {
  buildings.value = await readJson<BuildingOption[]>('/api/buildings')
}

// 分区内的增删改成功后只刷新楼栋数据，避免重复拉取中控类型。
async function refreshBuildings() {
  try {
    await loadBuildings()
  } catch (error) {
    setupLoadError.value = toErrorMessage(error)
    throw error
  }
}

async function loadControllerTypes() {
  controllerTypes.value = await readJson<ControllerTypeOption[]>('/api/controller-types')
}

// 配置导入会替换楼栋与中控定义：通知父级后重新拉取设置页依赖数据。
function handleConfigImported() {
  emit('configImported')
  void loadSetupData()
}

// 步骤右侧状态图标的悬浮说明；状态步骤按模块是否异常区分文案。
function stepStateTitle(step: SetupStep) {
  if (step.value === 'status') return step.done ? '全部模块正常' : '存在异常模块'
  return step.done ? '已完成配置' : '待补齐'
}

// 切换设置分区；若带教室定位参数则同步中控分区的选中教室。
function jumpTo(section: SettingsSection, roomId?: string) {
  if (roomId && props.rooms.some((room) => room.id === roomId)) {
    controllersRoomId.value = roomId
  }
  emit('sectionChanged', section)
}
</script>

<template>
  <div class="workspace-inner">
    <Teleport v-if="actionSlot" :to="actionSlot">
      <div class="workspace-actions">
        <StatusPill v-if="canManageSettings" :tone="healthOk ? 'success' : 'warning'"
          :label="healthOk ? '接入检查通过' : `${healthItems.length} 项待补齐`" dot />
        <StatusPill v-if="currentUser?.role !== 'viewer'" :tone="activeAutomationCount ? 'info' : 'neutral'"
          :label="activeAutomationCount ? `${activeAutomationCount} 个启用任务` : '暂无启用任务'" dot />
      </div>
    </Teleport>

    <div class="settings-layout">
      <nav :ref="setNavTrackRef" class="panel setup-nav" aria-label="设置步骤">
        <span class="slide-indicator" :class="{ 'is-ready': navIndicatorReady, 'is-visible': navIndicatorVisible }"
          :style="navIndicatorStyle" aria-hidden="true"></span>
        <button v-for="(step) in visibleSteps" :key="step.value" :ref="(el) => setStepRef(step.value, el)" type="button"
          class="setup-step" :class="{ active: activeSection === step.value }"
          :aria-current="activeSection === step.value ? 'step' : undefined" @click="jumpTo(step.value)">
          <span class="setup-step-icon" aria-hidden="true">
            <UiIcon :name="step.icon" :size="16" />
          </span>
          <span class="setup-step-copy">
            <strong>{{ step.title }}</strong>
            <span>{{ step.summary }}</span>
          </span>
          <span class="setup-step-state" :class="{ 'is-pending': !step.done }" :title="stepStateTitle(step)">
            <UiIcon :name="step.done ? 'check' : 'alert'" :size="12" />
            <span class="sr-only">{{ stepStateTitle(step) }}</span>
          </span>
        </button>
      </nav>

      <main class="setup-main">
        <div v-if="setupLoadError && canManageSettings" class="banner is-danger" role="alert">
          <UiIcon name="alert" :size="16" />
          <div>
            <strong>配置数据读取失败</strong>
            <p>{{ setupLoadError }}。下方的楼栋、楼层与中控类型可能不完整。</p>
          </div>
          <button type="button" class="btn btn-quiet btn-sm" :disabled="setupLoading" @click="loadSetupData">
            {{ setupLoading ? '正在重试…' : '重试' }}
          </button>
        </div>

        <section v-if="canManageSettings && !healthOk" class="panel" aria-label="接入检查">
          <header class="panel-head">
            <div class="panel-head-copy">
              <p class="eyebrow">阻塞项</p>
              <h2>接入检查</h2>
              <p class="panel-sub">补齐后才能保证操作台显示可信状态。</p>
            </div>
            <StatusPill tone="warning" :label="`${healthItems.length} 项`" dot />
          </header>
          <div class="panel-body">
            <div class="health-list">
              <div v-for="item in healthItems" :key="item.id" class="health-item">
                <span class="dot" :class="`is-${item.tone}`"></span>
                <span class="grow">{{ item.text }}</span>
                <button type="button" class="btn btn-quiet btn-sm" @click="jumpTo(item.section, item.roomId)">
                  {{ item.actionLabel }}
                </button>
              </div>
            </div>
          </div>
        </section>

        <section class="panel">
          <header class="panel-head">
            <div class="settings-section-head is-flush">
              <div>
                <h2>{{ meta.title }}</h2>
                <p>{{ meta.description }}</p>
              </div>
            </div>
          </header>

          <Transition name="swap" mode="out-in">
            <div :key="activeSection" class="settings-section-body">
              <UsersSection v-if="activeSection === 'users' && currentUser" :current-user="currentUser"
                @notify="emit('notify', $event)" />

              <AutomationSection v-if="activeSection === 'automation'" :rooms="rooms" :schedules="schedules"
                :current-user="currentUser" :selected-room-id="selectedRoomId" :target="automationTarget" :now="now"
                :time-zone-id="branding.timeZoneId ?? ''" @changed="emit('automationChanged')"
                @notify="emit('notify', $event)" />

              <ManualTasksSection v-if="activeSection === 'manual-tasks'" :rooms="rooms" :manual-tasks="manualTasks"
                :current-user="currentUser" :selected-room-id="selectedRoomId" @changed="emit('manualTasksChanged')"
                @notify="emit('notify', $event)" />

              <AppearanceSection v-if="activeSection === 'appearance'" :theme="theme" :density="density"
                :motion="motion" @theme-changed="emit('themeChanged', $event)"
                @density-changed="emit('densityChanged', $event)" @motion-changed="emit('motionChanged', $event)" />

              <BrandingSection v-if="activeSection === 'branding'" :branding="branding"
                @branding-saved="emit('brandingSaved', $event)" @config-imported="handleConfigImported"
                @notify="emit('notify', $event)" />

              <LocationsSection v-if="activeSection === 'locations'" :buildings="buildings" :rooms="rooms"
                :reload-buildings="refreshBuildings" @rooms-changed="emit('roomsChanged')"
                @notify="emit('notify', $event)" />

              <RoomsSection v-if="activeSection === 'rooms'" :buildings="buildings" :rooms="rooms"
                :can-manage="canManageSettings" @rooms-changed="emit('roomsChanged')" @notify="emit('notify', $event)"
                @navigate="jumpTo" />

              <ControllersSection v-if="activeSection === 'controllers'" v-model="controllersRoomId" :rooms="rooms"
                :controller-types="controllerTypes" @rooms-changed="emit('roomsChanged')"
                @notify="emit('notify', $event)" @navigate="jumpTo" @select-room="emit('selectRoom', $event)" />

              <StatusSection v-if="activeSection === 'status'" @summary="statusSummary = $event" />

              <ApiSection v-if="activeSection === 'api'" @summary="apiSummary = $event" />
            </div>
          </Transition>
        </section>
      </main>
    </div>
  </div>
</template>
