import { settingsSections, type SettingsSection, type UserRole } from '../types'

// 每个角色可访问的配置步骤；数组顺序同时决定默认落在哪一步。
const roleSections: Record<UserRole, SettingsSection[]> = {
  admin: settingsSections.map((section) => section.value),
  operator: ['automation', 'manual-tasks', 'appearance'],
  viewer: ['appearance'],
}

export function canAccessSettingsSection(
  section: SettingsSection,
  role: UserRole | undefined,
): boolean {
  return roleSections[role ?? 'viewer'].includes(section)
}

export function defaultSettingsSection(role: UserRole | undefined): SettingsSection {
  return roleSections[role ?? 'viewer'][0]
}
