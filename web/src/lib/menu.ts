// 右键菜单与⋯菜单共用同一份条目定义，页面只描述动作，不关心浮层实现。
export interface MenuItem {
  // key 字段：存放key对应的状态、配置或业务数据。
  key: string
  // label 字段：存放label对应的状态、配置或业务数据。
  label?: string
  // icon 字段：存放icon对应的状态、配置或业务数据。
  icon?: string
  // hint 字段：存放hint对应的状态、配置或业务数据。
  hint?: string
  // danger 字段：存放danger对应的状态、配置或业务数据。
  danger?: boolean
  // disabled 字段：存放disabled对应的状态、配置或业务数据。
  disabled?: boolean
  // separator 字段：存放separator对应的状态、配置或业务数据。
  separator?: boolean
  // onSelect 字段：存放on Select对应的状态、配置或业务数据。
  onSelect?: () => void | Promise<void>
}

// menuSeparator：处理与menu Separator相关的输入并更新或返回调用方所需状态。
export function menuSeparator(key = 'separator'): MenuItem {
  return { key, separator: true }
}
