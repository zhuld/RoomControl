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
  // AutomationTarget 类型：限定Automation Target可用的数据形状或取值。
  type AutomationTarget,
  // Branding 类型：限定Branding可用的数据形状或取值。
  type Branding,
  // BuildingOption 类型：限定Building Option可用的数据形状或取值。
  type BuildingOption,
  // ControllerTypeOption 类型：限定Controller Type Option可用的数据形状或取值。
  type ControllerTypeOption,
  // CurrentUser 类型：限定Current User可用的数据形状或取值。
  type CurrentUser,
  // Density 类型：限定Density可用的数据形状或取值。
  type Density,
  // FeedbackTone 类型：限定Feedback Tone可用的数据形状或取值。
  type FeedbackTone,
  // ManualTask 类型：限定Manual Task可用的数据形状或取值。
  type ManualTask,
  // MotionPreference 类型：限定Motion Preference可用的数据形状或取值。
  type MotionPreference,
  // Room 类型：限定Room可用的数据形状或取值。
  type Room,
  // Schedule 类型：限定Schedule可用的数据形状或取值。
  type Schedule,
  // SettingsSection 类型：限定Settings Section可用的数据形状或取值。
  type SettingsSection,
  // ThemeName 类型：限定Theme Name可用的数据形状或取值。
  type ThemeName,
} from '../../types'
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
const props = defineProps<{
  // rooms 字段：存放供界面展示或处理的集合。
  rooms: Room[]
  // branding 字段：存放branding对应的状态、配置或业务数据。
  branding: Branding
  // theme 字段：存放theme对应的状态、配置或业务数据。
  theme: ThemeName
  // density 字段：存放density对应的状态、配置或业务数据。
  density: Density
  // motion 字段：存放motion对应的状态、配置或业务数据。
  motion: MotionPreference
  // section 字段：存放section对应的状态、配置或业务数据。
  section: SettingsSection
  // currentUser 字段：存放current User对应的状态、配置或业务数据。
  currentUser: CurrentUser | null
  // focusRoomId 字段：存放关联对象的唯一标识。
  focusRoomId?: string
  // schedules 字段：存放schedules对应的状态、配置或业务数据。
  schedules: Schedule[]
  // manualTasks 字段：存放manual Tasks对应的状态、配置或业务数据。
  manualTasks: ManualTask[]
  // selectedRoomId 字段：存放关联对象的唯一标识。
  selectedRoomId: string
  // automationTarget 字段：存放automation Target对应的状态、配置或业务数据。
  automationTarget: AutomationTarget | null
  // now 字段：存放now对应的状态、配置或业务数据。
  now: Date
}>()

// emit 常量：保存emit的当前状态或计算值。
const emit = defineEmits<{
  // roomsChanged 字段：存放rooms Changed对应的状态、配置或业务数据。
  roomsChanged: []
  // brandingSaved 字段：存放branding Saved对应的状态、配置或业务数据。
  brandingSaved: [branding: Branding]
  // notify 字段：存放notify对应的状态、配置或业务数据。
  notify: [payload: { message: string; isError: boolean }]
  // themeChanged 字段：存放theme Changed对应的状态、配置或业务数据。
  themeChanged: [theme: ThemeName]
  // densityChanged 字段：存放density Changed对应的状态、配置或业务数据。
  densityChanged: [density: Density]
  // motionChanged 字段：存放motion Changed对应的状态、配置或业务数据。
  motionChanged: [motion: MotionPreference]
  // sectionChanged 字段：存放section Changed对应的状态、配置或业务数据。
  sectionChanged: [section: SettingsSection]
  // selectRoom 字段：存放select Room对应的状态、配置或业务数据。
  selectRoom: [roomId: string]
  // automationChanged 字段：存放automation Changed对应的状态、配置或业务数据。
  automationChanged: []
  // manualTasksChanged 字段：存放manual Tasks Changed对应的状态、配置或业务数据。
  manualTasksChanged: []
  // configImported 字段：存放config Imported对应的状态、配置或业务数据。
  configImported: []
}>()

// SetupStep 接口：约束Setup Step所需的数据结构及字段类型。
interface SetupStep {
  // value 字段：存放value对应的状态、配置或业务数据。
  value: SettingsSection
  // title 字段：存放title对应的状态、配置或业务数据。
  title: string
  // icon 字段：存放icon对应的状态、配置或业务数据。
  icon: string
  // summary 字段：存放summary对应的状态、配置或业务数据。
  summary: string
  // done 字段：存放done对应的状态、配置或业务数据。
  done: boolean
}

// HealthItem 接口：约束Health Item所需的数据结构及字段类型。
interface HealthItem {
  // id 字段：存放关联对象的唯一标识。
  id: string
  // tone 字段：存放tone对应的状态、配置或业务数据。
  tone: FeedbackTone
  // text 字段：存放text对应的状态、配置或业务数据。
  text: string
  // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
  actionLabel: string
  // section 字段：存放section对应的状态、配置或业务数据。
  section: SettingsSection
  // roomId 字段：存放关联对象的唯一标识。
  roomId?: string
}

// canManageSettings 常量：表示对应条件是否成立或功能是否启用。
const canManageSettings = computed(() => props.currentUser?.role === 'admin')
// actionSlot 常量：保存action Slot的响应式界面状态。
const actionSlot = inject(actionSlotKey, ref<HTMLElement | null>(null))
// setupLoading 常量：指示相应异步操作是否正在进行。
const setupLoading = ref(false)
// setupLoadError 常量：保存当前操作或请求的错误提示。
const setupLoadError = ref('')
// buildings 常量：保存buildings的响应式界面状态。
const buildings = ref<BuildingOption[]>([])
// controllerTypes 常量：保存controller Types的响应式界面状态。
const controllerTypes = ref<ControllerTypeOption[]>([])
// 中控分区的选中教室由外壳持有，切换分区后仍保留上次选择；跳转时由 jumpTo 指定目标。
const controllersRoomId = ref('')
// 状态分区加载后把健康摘要回写到导航步骤。
const statusSummary = ref({ done: true, summary: '服务运行状态' })

// totalFloorCount 常量：保存筛选或汇总后的数量。
const totalFloorCount = computed(() =>
  buildings.value.reduce((sum, building) => sum + building.floors.length, 0),
)

// configuredRoomCount 常量：保存筛选或汇总后的数量。
const configuredRoomCount = computed(() => props.rooms.filter((room) => room.controller).length)
// joinCount 常量：保存筛选或汇总后的数量。
const joinCount = computed(() =>
  props.rooms.reduce((sum, room) => sum + (room.controller?.joins.length ?? 0), 0),
)
// roomsWithoutController 常量：根据依赖状态实时派生rooms Without Controller。
const roomsWithoutController = computed(() => props.rooms.filter((room) => !room.controller))
// controllersWithoutJoins 常量：根据依赖状态实时派生controllers Without Joins。
const controllersWithoutJoins = computed(() =>
  props.rooms.filter((room) => room.controller && room.controller.joins.length === 0),
)

// 同一任务可覆盖多间教室，接口会为每间教室返回一个目标；按 GroupId 合并后计数。
const activeAutomationCount = computed(() => {
  // groups 常量：保存groups的当前状态或计算值。
  const groups = new Set<string>()
  for (const schedule of props.schedules) {
    if (schedule.enabled) groups.add(schedule.groupId ?? schedule.id)
  }
  return groups.size
})

// currentThemeLabel 常量：保存当前选中项或应用状态。
const currentThemeLabel = computed(
  () => themeOptions.find((option) => option.value === props.theme)?.label ?? props.theme,
)

// 步骤顺序与标题取自 settingsSections，这里只补充随数据变化的进度；缺键会由类型检查发现。
const setupSteps = computed<SetupStep[]>(() => {
  // progress 常量：保存progress的当前状态或计算值。
  const progress: Record<SettingsSection, Pick<SetupStep, 'summary' | 'done'>> = {
    // branding 字段：存放branding对应的状态、配置或业务数据。
    branding: {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: props.branding.displayName || '未命名站点',
      // done 字段：存放done对应的状态、配置或业务数据。
      done: Boolean(props.branding.displayName.trim()),
    },
    // locations 字段：存放locations对应的状态、配置或业务数据。
    locations: {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: `${buildings.value.length} 栋 · ${totalFloorCount.value} 层`,
      // done 字段：存放done对应的状态、配置或业务数据。
      done: buildings.value.length > 0 && totalFloorCount.value > 0,
    },
    // rooms 字段：存放供界面展示或处理的集合。
    rooms: {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: `${props.rooms.length} 间`,
      // done 字段：存放done对应的状态、配置或业务数据。
      done: props.rooms.length > 0,
    },
    // controllers 字段：存放controllers对应的状态、配置或业务数据。
    controllers: {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: `${configuredRoomCount.value}/${props.rooms.length} 接入 · ${joinCount.value} 个控制点`,
      // done 字段：存放done对应的状态、配置或业务数据。
      done: props.rooms.length > 0 && roomsWithoutController.value.length === 0,
    },
    // automation 字段：存放automation对应的状态、配置或业务数据。
    automation: {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: activeAutomationCount.value ? `${activeAutomationCount.value} 个启用任务` : '暂无启用任务',
      // done 字段：存放done对应的状态、配置或业务数据。
      done: activeAutomationCount.value > 0,
    },
    'manual-tasks': {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: props.manualTasks.length ? `${props.manualTasks.length} 个手动任务` : '暂无手动任务',
      // done 字段：存放done对应的状态、配置或业务数据。
      done: props.manualTasks.length > 0,
    },
    // users 字段：存放users对应的状态、配置或业务数据。
    users: {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: '管理员 / 操作员 / 观看员',
      // done 字段：存放done对应的状态、配置或业务数据。
      done: true,
    },
    // appearance 字段：存放appearance对应的状态、配置或业务数据。
    appearance: {
      // summary 字段：存放summary对应的状态、配置或业务数据。
      summary: `主题：${currentThemeLabel.value}`,
      // done 字段：存放done对应的状态、配置或业务数据。
      done: currentThemeLabel.value !== null && currentThemeLabel.value !== undefined,
    },
    status: {
      summary: statusSummary.value.summary,
      done: statusSummary.value.done,
    },
  }

  return settingsSections.map((section) => ({
    // value 字段：存放value对应的状态、配置或业务数据。
    value: section.value,
    // title 字段：存放title对应的状态、配置或业务数据。
    title: section.title,
    // icon 字段：存放icon对应的状态、配置或业务数据。
    icon: section.icon,
    ...progress[section.value],
  }))
})

// visibleSteps 常量：表示对应条件是否成立或功能是否启用。
const visibleSteps = computed(() =>
  setupSteps.value.filter((step) => canAccessSettingsSection(step.value, props.currentUser?.role)),
)

// 当前步骤若不在角色可访问范围内，回退到第一个可见步骤，避免越权渲染配置内容。
const activeSection = computed<SettingsSection>(() =>
  visibleSteps.value.some((step) => step.value === props.section)
    ? props.section
    : (visibleSteps.value[0]?.value ?? 'appearance'),
)

// meta 常量：根据依赖状态实时派生meta。
const meta = computed(() => settingsSectionMeta[activeSection.value])

// 步骤导航的选中滑块与主侧栏共用同一套测量逻辑。
const {
  // trackEl 字段：存放track El对应的状态、配置或业务数据。
  trackEl: navTrackEl,
  // indicatorStyle 字段：存放indicator Style对应的状态、配置或业务数据。
  indicatorStyle: navIndicatorStyle,
  // indicatorReady 字段：存放indicator Ready对应的状态、配置或业务数据。
  indicatorReady: navIndicatorReady,
  // indicatorVisible 字段：表示对应条件是否成立或功能是否启用。
  indicatorVisible: navIndicatorVisible,
  // setItemRef 字段：存放set Item Ref对应的状态、配置或业务数据。
  setItemRef: setStepRef,
} = useSlidingIndicator(() => activeSection.value)

// setNavTrackRef：更新相应状态并同步派生结果。
function setNavTrackRef(el: unknown) {
  navTrackEl.value = el instanceof HTMLElement ? el : null
}

// healthItems 常量：保存待展示或处理的对象集合。
const healthItems = computed<HealthItem[]>(() => {
  // items 常量：保存待展示或处理的对象集合。
  const items: HealthItem[] = []
  if (!buildings.value.length) {
    items.push({
      // id 字段：存放关联对象的唯一标识。
      id: 'no-buildings',
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'warning',
      // text 字段：存放text对应的状态、配置或业务数据。
      text: '尚未创建楼栋，教室无法选择位置。',
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '去添加',
      // section 字段：存放section对应的状态、配置或业务数据。
      section: 'locations',
    })
  }
  if (!props.rooms.length) {
    items.push({
      // id 字段：存放关联对象的唯一标识。
      id: 'no-rooms',
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'warning',
      // text 字段：存放text对应的状态、配置或业务数据。
      text: '尚未创建教室，控制台没有可操作的房间。',
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '去添加',
      // section 字段：存放section对应的状态、配置或业务数据。
      section: 'rooms',
    })
  }
  if (roomsWithoutController.value.length) {
    items.push({
      // id 字段：存放关联对象的唯一标识。
      id: 'missing-controllers',
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'danger',
      // text 字段：存放text对应的状态、配置或业务数据。
      text: `${roomsWithoutController.value.length} 间教室尚未接入中控。`,
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '去接入',
      // section 字段：存放section对应的状态、配置或业务数据。
      section: 'controllers',
      // roomId 字段：存放关联对象的唯一标识。
      roomId: roomsWithoutController.value[0]?.id,
    })
  }
  if (controllersWithoutJoins.value.length) {
    items.push({
      // id 字段：存放关联对象的唯一标识。
      id: 'missing-joins',
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'warning',
      // text 字段：存放text对应的状态、配置或业务数据。
      text: `${controllersWithoutJoins.value.length} 个中控还没有控制点，无法下发指令。`,
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '去配置',
      // section 字段：存放section对应的状态、配置或业务数据。
      section: 'controllers',
      // roomId 字段：存放关联对象的唯一标识。
      roomId: controllersWithoutJoins.value[0]?.id,
    })
  }
  return items
})

// healthOk 常量：根据依赖状态实时派生health Ok。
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

// loadSetupData：读取所需数据并返回调用方需要的结果。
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

// loadBuildings：读取所需数据并返回调用方需要的结果。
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

// loadControllerTypes：读取所需数据并返回调用方需要的结果。
async function loadControllerTypes() {
  controllerTypes.value = await readJson<ControllerTypeOption[]>('/api/controller-types')
}

// handleConfigImported：响应对应事件并同步应用状态。
function handleConfigImported() {
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
  emit('configImported')
  void loadSetupData()
}

function stepStateTitle(step: SetupStep) {
  if (step.value === 'status') return step.done ? '全部模块正常' : '存在异常模块'
  return step.done ? '已完成配置' : '待补齐'
}

// jumpTo：处理与jump To相关的输入并更新或返回调用方所需状态。
function jumpTo(section: SettingsSection, roomId?: string) {
  if (roomId && props.rooms.some((room) => room.id === roomId)) {
    controllersRoomId.value = roomId
  }
  // emit 方法：执行该对象的emit操作并更新或返回所需状态。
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
            </div>
          </Transition>
        </section>
      </main>
    </div>
  </div>
</template>
