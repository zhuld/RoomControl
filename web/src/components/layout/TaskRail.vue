<script setup lang="ts">
import { computed } from 'vue'
import type { CurrentUser, Workspace } from '../../types'
import { userRoles, workspaces } from '../../types'
import { canAccessWorkspace } from '../../lib/settings'
import { useSlidingIndicator } from '../../lib/sliding-indicator'
import UiIcon from '../ui/UiIcon.vue'

// 任务导航按「值守 → 操作 → 自动化 → 管理」排列，不暴露实现页面。
const props = defineProps<{
  // 当前登录用户，用于角色过滤与底部用户信息；未登录时为空。
  currentUser: CurrentUser | null
  // 当前激活的工作区，驱动导航高亮与滑动指示器位置。
  workspace: Workspace
  // 总览页摘要：教室总数、在线数与待处理告警数。
  roomCount: number
  onlineCount: number
  attentionCount: number
  // 侧栏是否收起为窄栏。
  railCollapsed: boolean
}>()

const emit = defineEmits<{
  navigate: [workspace: Workspace]
  logout: []
  toggleCollapse: []
}>()

// 访客只读，不能进入设备操作与需要操作权限的提示文案。
const canOperate = computed(() => props.currentUser?.role !== 'viewer')

// 侧栏按角色权限渲染；没有可访问配置步骤的角色不显示系统配置入口。
const railItems = computed(() =>
  workspaces.filter((item) => canAccessWorkspace(item.value, props.currentUser?.role)),
)

// 运行类任务与配置管理分组，降低桌面端扫视成本。
const railGroups = computed(() => [
  { key: 'run', label: '运行', items: railItems.value.filter((item) => item.value === 'overview' || item.value === 'operate' ) },
  { key: 'manage', label: '管理', items: railItems.value.filter((item) => item.value !== 'overview' && item.value !== 'operate' ) },
].filter((group) => group.items.length > 0))

// 角色显示名与头像首字母在用户信息缺失时分别回退为“访客”和“访”。
const roleLabel = computed(
  () => userRoles.find((role) => role.value === props.currentUser?.role)?.label ?? '访客',
)

const initials = computed(() => props.currentUser?.username.charAt(0).toUpperCase() || '访')

// 鼠标点击后释放焦点，让自动收起的导航在指针离开后立即收起；
// 键盘激活（detail === 0）保留焦点，以便继续用键盘浏览。
function openWorkspace(target: Workspace, event: MouseEvent) {
  if (event.detail > 0) (event.currentTarget as HTMLElement | null)?.blur()
  emit('navigate', target)
}

// 切换侧栏折叠状态，由父组件持久化到界面偏好。
function toggleCollapse(event: MouseEvent) {
  if (event.detail > 0) (event.currentTarget as HTMLElement | null)?.blur()
  emit('toggleCollapse')
}

// 选中指示器与配置步骤、教室列表共用同一套滑动逻辑。
const { trackEl, indicatorStyle, indicatorReady, indicatorVisible, setItemRef } = useSlidingIndicator(() => props.workspace)

// 把模板 ref 绑定到滑动指示器所在的轨道容器。
function setTrackRef(el: unknown) {
  trackEl.value = el instanceof HTMLElement ? el : null
}

</script>

<template>
  <aside class="task-rail" aria-label="任务导航">
    <div class="rail-head">
      <button type="button" class="rail-collapse" :aria-expanded="!railCollapsed"
        :aria-label="railCollapsed ? '展开任务导航' : '收起任务导航'"
        :title="railCollapsed ? '展开导航' : '收起导航'" @click="toggleCollapse">
        <UiIcon class="rail-collapse-icon" :name="railCollapsed ? 'chevrons-right' : 'chevrons-left'" :size="16" />
        <span class="rail-collapse-copy">{{ railCollapsed ? '展开导航' : '收起导航' }}</span>
      </button>
    </div>
    <div class="rail-scroll">
      <div :ref="setTrackRef" class="rail-track">
        <span class="slide-indicator is-rail"
          :class="{ 'is-ready': indicatorReady, 'is-visible': indicatorVisible }" :style="indicatorStyle"
          aria-hidden="true"></span>
        <section v-for="group in railGroups" :key="group.key" class="rail-section">
          <p class="rail-group-label">{{ group.label }}</p>
          <template v-for="item in group.items" :key="item.value">
            <button :ref="(el) => setItemRef(item.value, el)" type="button" class="rail-link"
              :class="{ active: workspace === item.value }" :title="item.label"
              :aria-label="item.value === 'overview' && canOperate && attentionCount
                ? `${item.label}，${attentionCount} 项待处理`
                : item.label" :aria-current="workspace === item.value ? 'page' : undefined"
              @click="openWorkspace(item.value, $event)">
              <UiIcon class="rail-icon" :name="item.icon" />
              <span class="rail-label">{{ item.label }}</span>
              <span v-if="item.value === 'overview' " :key="attentionCount" class="rail-badge"
                :class="{ 'is-alert': attentionCount > 0 }">{{ attentionCount }}</span>
            </button>
            <template v-if="item.value === 'overview'">
              <p v-if="!roomCount" class="rail-note">尚未接入教室，先完成配置。</p>
              <p v-else-if="canOperate && attentionCount" class="rail-note">{{ attentionCount }} 项需要处理，进入总览查看。</p>
              <p v-else class="rail-note">{{ roomCount }} 间教室 · {{ onlineCount }} 间在线。</p>
            </template>
          </template>
        </section>
      </div>
    </div>

    <div class="rail-footer">
      <div class="rail-user" :title="currentUser?.username">
        <span class="rail-avatar" aria-hidden="true">{{ initials }}</span>
        <span class="rail-user-copy">
          <strong>{{ currentUser?.username ?? '未登录' }}</strong>
          <span>{{ roleLabel }}</span>
        </span>
        <button type="button" class="rail-logout" title="退出登录" aria-label="退出登录" @click="emit('logout')">
          <UiIcon name="logout" :size="15" />
        </button>
      </div>
    </div>
  </aside>
</template>
