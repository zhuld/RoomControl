// 右键菜单与⋯菜单共用同一份条目定义，页面只描述动作，不关心浮层实现。
export interface MenuItem {
  // 条目唯一标识，同时用作列表渲染 key。
  key: string
  // 显示文案；分隔线条目不需要。
  label?: string
  // 图标名称。
  icon?: string
  // 右侧辅助说明或快捷键提示。
  hint?: string
  // 是否为危险操作，使用警示色展示。
  danger?: boolean
  // 是否禁用点击。
  disabled?: boolean
  // 是否为分隔线；为 true 时忽略其他交互字段。
  separator?: boolean
  // 选择该条目时执行的回调，支持异步。
  onSelect?: () => void | Promise<void>
}

// 创建分隔线条目，key 需在该菜单内唯一。
export function menuSeparator(key = 'separator'): MenuItem {
  return { key, separator: true }
}
