// 右键菜单与⋯菜单共用同一份条目定义，页面只描述动作，不关心浮层实现。
export interface MenuItem {
  key: string
  label?: string
  icon?: string
  hint?: string
  danger?: boolean
  disabled?: boolean
  separator?: boolean
  onSelect?: () => void | Promise<void>
}

export function menuSeparator(key = 'separator'): MenuItem {
  return { key, separator: true }
}
