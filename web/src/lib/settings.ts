import {
  settingsSubPermissions,
  userPermissions,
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
