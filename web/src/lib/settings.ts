import {
  settingsSubPermissions,
  userPermissions,
  workspaceMeta,
  type SettingsSection,
  type UserRole,
  type Workspace,
} from '../types'

// 每个角色可访问的配置步骤；数组顺序同时决定默认落在哪一步。


export function canAccessSettingsSection(
  section: SettingsSection,
  role: UserRole | undefined,
): boolean {
  return settingsSubPermissions[role ?? 'viewer'].includes(section)
}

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

export interface ParsedWorkspaceHash {
  workspace: Workspace
  section: SettingsSection | null
}

// 解析 #workspace 与 #settings/section；未知或当前角色无权访问的地址返回 null。
export function parseWorkspaceHash(
  hash: string,
  role: UserRole | undefined,
): ParsedWorkspaceHash | null {
  const raw = hash.replace(/^#/, '').trim()
  if (!raw) return null
  const [workspacePart, sectionPart] = raw.split('/')
  if (!Object.prototype.hasOwnProperty.call(workspaceMeta, workspacePart)) return null
  const workspace = workspacePart as Workspace
  if (!canAccessWorkspace(workspace, role)) return null
  if (
    workspace === 'settings' &&
    sectionPart &&
    canAccessSettingsSection(sectionPart as SettingsSection, role)
  ) {
    return { workspace, section: sectionPart as SettingsSection }
  }
  return { workspace, section: null }
}
