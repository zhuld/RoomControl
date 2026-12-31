import {
  settingsSubPermissions,
  userPermissions,
  workspaceMeta,
  type SettingsSection,
  type UserRole,
  type Workspace,
} from '../types'

// 每个角色可访问的配置步骤；数组顺序同时决定默认落在哪一步。


// 判断角色是否可以访问指定配置步骤；未识别的角色按观看员处理。
export function canAccessSettingsSection(
  // 要检查的配置步骤。
  section: SettingsSection,
  // 当前用户角色；未登录或未知时为 undefined。
  role: UserRole | undefined,
): boolean {
  return settingsSubPermissions[role ?? 'viewer'].includes(section)
}

// 返回角色默认进入的配置步骤（该角色可访问列表中的第一项）。
export function defaultSettingsSection(role: UserRole | undefined): SettingsSection {
  return settingsSubPermissions[role ?? 'viewer'][0]
}

// 工作区权限以 userPermissions 为基础；若角色没有任何配置子权限，
// 则不暴露系统配置入口，避免进入空的配置页。
export function canAccessWorkspace(workspace: Workspace, role: UserRole | undefined): boolean {
  if (!role) return workspace === 'overview'
  if (!userPermissions[role].includes(workspace)) return false
  if (workspace === 'settings' && settingsSubPermissions[role].length === 0) return false
  return true
}

// 从地址 hash 解析出的工作区与配置步骤。
export interface ParsedWorkspaceHash {
  // 目标工作区。
  workspace: Workspace
  // 配置页内的步骤；非配置页或未指定步骤时为 null。
  section: SettingsSection | null
}

// 应用只挂在构建基准路径上；任何额外的路径段都属于非法地址。
export function isAppRootPath(pathname: string, root: string): boolean {
  return pathname === root || (root !== '/' && pathname === root.slice(0, -1))
}

// 生成规范的工作区地址：配置页始终带步骤，其余工作区不留子路径。
export function formatWorkspaceHash(
  // 目标工作区。
  workspace: Workspace,
  // 配置页步骤；非配置页传 null。
  section: SettingsSection | null,
): string {
  return workspace === 'settings' && section ? `#settings/${section}` : `#${workspace}`
}

// 解析 #workspace 与 #settings/section；未知、路径多余或当前角色
// 无权访问工作区/配置步骤的地址一律返回 null，由调用方回退到总览。
export function parseWorkspaceHash(
  // 地址 hash（可带前导 #）。
  hash: string,
  // 当前用户角色；影响可访问性校验。
  role: UserRole | undefined,
): ParsedWorkspaceHash | null {
  const raw = hash.replace(/^#/, '').trim()
  if (!raw) return null
  // 最多允许 workspace/section 两段。
  const parts = raw.split('/')
  if (parts.length > 2) return null
  const [workspacePart, sectionPart = ''] = parts
  if (!Object.prototype.hasOwnProperty.call(workspaceMeta, workspacePart)) return null
  const workspace = workspacePart as Workspace
  if (!canAccessWorkspace(workspace, role)) return null
  // 只有配置页允许子路径，其他工作区带任何后缀都属于非法地址。
  if (workspace !== 'settings') return sectionPart ? null : { workspace, section: null }
  if (!sectionPart) return { workspace, section: null }
  // 兼容旧地址 #settings/transfer，映射到站点设置步骤 branding。
  const section = sectionPart === 'transfer' ? 'branding' : sectionPart
  return canAccessSettingsSection(section as SettingsSection, role)
    ? { workspace, section: section as SettingsSection }
    : null
}
