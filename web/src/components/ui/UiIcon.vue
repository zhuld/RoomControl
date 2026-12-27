<script setup lang="ts">
import { computed } from 'vue'

// 单线条图标集，保证不同页面使用同一套视觉语义。
const icons: Record<string, string[]> = {
  // overview 字段：存放overview对应的状态、配置或业务数据。
  overview: ['M4 4h7v7H4z', 'M13 4h7v4h-7z', 'M13 10h7v10h-7z', 'M4 13h7v7H4z'],
  // operate 字段：存放operate对应的状态、配置或业务数据。
  operate: ['M4 7h9', 'M17 7h3', 'M4 17h4', 'M12 17h8', 'M13 4v6', 'M8 14v6'],
  // automation 字段：存放automation对应的状态、配置或业务数据。
  automation: ['M12 3a9 9 0 1 0 9 9', 'M12 7v5l3 2', 'M21 3v5h-5'],
  // settings 字段：存放settings对应的状态、配置或业务数据。
  settings: [
    'M12 15.5a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7z',
    'M19.4 15a1.7 1.7 0 0 0 .34 1.87l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.7 1.7 0 0 0-1.87-.34 1.7 1.7 0 0 0-1 1.55V21a2 2 0 1 1-4 0v-.09a1.7 1.7 0 0 0-1.11-1.55 1.7 1.7 0 0 0-1.87.34l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.7 1.7 0 0 0 .34-1.87 1.7 1.7 0 0 0-1.55-1H3a2 2 0 1 1 0-4h.09a1.7 1.7 0 0 0 1.55-1.11 1.7 1.7 0 0 0-.34-1.87l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.7 1.7 0 0 0 1.87.34H9a1.7 1.7 0 0 0 1-1.55V3a2 2 0 1 1 4 0v.09a1.7 1.7 0 0 0 1 1.55 1.7 1.7 0 0 0 1.87-.34l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.7 1.7 0 0 0-.34 1.87V9a1.7 1.7 0 0 0 1.55 1H21a2 2 0 1 1 0 4h-.09a1.7 1.7 0 0 0-1.51 1z',
  ],
  // audit 字段：存放audit对应的状态、配置或业务数据。
  audit: ['M8 6h13', 'M8 12h13', 'M8 18h13', 'M3 6h.01', 'M3 12h.01', 'M3 18h.01'],
  // grid 字段：存放关联对象的唯一标识。
  grid: ['M4 4h7v7H4z', 'M13 4h7v7h-7z', 'M4 13h7v7H4z', 'M13 13h7v7h-7z'],
  // list 字段：存放供界面展示或处理的集合。
  list: ['M8 6h13', 'M8 12h13', 'M8 18h13', 'M3 6h.01', 'M3 12h.01', 'M3 18h.01'],
  // menu 字段：存放menu对应的状态、配置或业务数据。
  menu: ['M4 6h16', 'M4 12h16', 'M4 18h16'],
  // search 字段：存放search对应的状态、配置或业务数据。
  search: ['M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16z', 'M21 21l-4.3-4.3'],
  // refresh 字段：存放refresh对应的状态、配置或业务数据。
  refresh: ['M20 11a8 8 0 1 0-.6 4', 'M20 4v7h-7'],
  // maximize 字段：存放maximize对应的状态、配置或业务数据。
  maximize: ['M8 3H3v5', 'M16 3h5v5', 'M3 16v5h5', 'M21 16v5h-5'],
  // minimize 字段：存放minimize对应的状态、配置或业务数据。
  minimize: ['M3 8h5V3', 'M21 8h-5V3', 'M3 16h5v5', 'M21 16h-5v5'],
  // check 字段：存放check对应的状态、配置或业务数据。
  check: ['M20 6 9 17l-5-5'],
  // x 字段：存放x对应的状态、配置或业务数据。
  x: ['M18 6 6 18', 'M6 6l12 12'],
  // plus 字段：存放plus对应的状态、配置或业务数据。
  plus: ['M12 5v14', 'M5 12h14'],
  // save 字段：存放save对应的状态、配置或业务数据。
  save: ['M5 3h12l3 3v15H4V3z', 'M8 3v6h8V3', 'M8 21v-8h8v8'],
  // ptz 字段：存放ptz对应的状态、配置或业务数据。
  ptz: ['M12 3v18', 'M3 12h18', 'M9 6l3-3 3 3', 'M9 18l3 3 3-3', 'M6 9l-3 3 3 3', 'M18 9l3 3-3 3'],
  'chevron-up': ['M6 15l6-6 6 6'],
  'chevron-down': ['M6 9l6 6 6-6'],
  'chevron-left': ['M15 6l-6 6 6 6'],
  'chevron-right': ['M9 6l6 6-6 6'],
  // stop 字段：存放stop对应的状态、配置或业务数据。
  stop: ['M6 6h12v12H6z'],
  'zoom-in': ['M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16z', 'M21 21l-4.3-4.3', 'M8 11h6', 'M11 8v6'],
  'zoom-out': ['M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16z', 'M21 21l-4.3-4.3', 'M8 11h6'],
  'chevrons-left': ['M11 6l-6 6 6 6', 'M18 6l-6 6 6 6'],
  'chevrons-right': ['M13 6l6 6-6 6', 'M6 6l6 6-6 6'],
  // drag 字段：存放drag对应的状态、配置或业务数据。
  drag: ['M9 5h.01', 'M9 12h.01', 'M9 19h.01', 'M15 5h.01', 'M15 12h.01', 'M15 19h.01'],
  // logout 字段：存放logout对应的状态、配置或业务数据。
  logout: ['M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4', 'M16 17l5-5-5-5', 'M21 12H9'],
  // room 字段：存放room对应的状态、配置或业务数据。
  room: ['M3 10.5 12 3l9 7.5', 'M5 9.5V21h14V9.5'],
  // globe 字段：存放globe对应的状态、配置或业务数据。
  globe: ['M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z', 'M3 12h18', 'M12 3a14 14 0 0 1 0 18', 'M12 3a14 14 0 0 0 0 18'],
  // building 字段：存放building对应的状态、配置或业务数据。
  building: ['M4 21V5a1 1 0 0 1 1-1h9a1 1 0 0 1 1 1v16', 'M15 9h4a1 1 0 0 1 1 1v11', 'M3 21h18', 'M8 8h.01', 'M11 8h.01', 'M8 12h.01', 'M11 12h.01', 'M8 16h.01', 'M11 16h.01'],
  // users 字段：存放users对应的状态、配置或业务数据。
  users: ['M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2', 'M9 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8z', 'M22 21v-2a4 4 0 0 0-3-3.87', 'M16 3.13a4 4 0 0 1 0 7.75'],
  // palette 字段：存放palette对应的状态、配置或业务数据。
  palette: ['M12 21a9 9 0 1 1 0-18c4.97 0 9 3.58 9 8 0 2.21-1.79 4-4 4h-2a2 2 0 0 0-2 2v.5A2.5 2.5 0 0 1 12 21z', 'M7.5 10.5h.01', 'M10.5 7.5h.01', 'M14.5 7.5h.01', 'M17.5 10.5h.01'],
  // connection 字段：存放connection对应的状态、配置或业务数据。
  connection: ['M10 13a5 5 0 0 0 7.5.5l2-2a5 5 0 0 0-7-7l-1 1', 'M14 11a5 5 0 0 0-7.5-.5l-2 2a5 5 0 0 0 7 7l1-1'],
  // terminal 字段：存放terminal对应的状态、配置或业务数据。
  terminal: ['M4 4h16v16H4z', 'M8 9l3 3-3 3', 'M13 15h4'],
  // transfer 字段：存放transfer对应的状态、配置或业务数据。
  transfer: ['M7 20V4', 'M3 8l4-4 4 4', 'M17 4v16', 'M13 16l4 4 4-4'],
  // edit 字段：存放edit对应的状态、配置或业务数据。
  edit: ['M12 20h9', 'M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z'],
  // pause 字段：存放pause对应的状态、配置或业务数据。
  pause: ['M8 5v14', 'M16 5v14'],
  // play 字段：存放play对应的状态、配置或业务数据。
  play: ['M7 4l13 8-13 8z'],
  // clock 字段：存放clock对应的状态、配置或业务数据。
  clock: ['M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z', 'M12 7v5l3 2'],
  // shield 字段：存放shield对应的状态、配置或业务数据。
  shield: ['M12 3 5 6v6c0 4 3 7 7 9 4-2 7-5 7-9V6z'],
  // eye 字段：存放eye对应的状态、配置或业务数据。
  eye: ['M2 12s3.6-6.5 10-6.5S22 12 22 12s-3.6 6.5-10 6.5S2 12 2 12z', 'M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z'],
  'eye-off': [
    'M3 3l18 18',
    'M10.6 6.1A10.5 10.5 0 0 1 12 6c6.4 0 10 6 10 6a17 17 0 0 1-3.2 3.9',
    'M6.2 7.9A17.6 17.6 0 0 0 2 12s3.6 6 10 6a10.4 10.4 0 0 0 4.1-.8',
    'M9.9 9.9a3 3 0 0 0 4.2 4.2',
  ],
  // inbox 字段：存放inbox对应的状态、配置或业务数据。
  inbox: ['M4 4h16v16H4z', 'M4 13h5l2 3h2l2-3h5'],
  // calendar 字段：存放calendar对应的状态、配置或业务数据。
  calendar: ['M4 6h16v15H4z', 'M8 3v4', 'M16 3v4', 'M4 11h16'],
  // dot 字段：存放dot对应的状态、配置或业务数据。
  dot: ['M12 17a5 5 0 1 0 0-10 5 5 0 0 0 0 10z'],
  // alert 字段：存放alert对应的状态、配置或业务数据。
  alert: ['M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z', 'M12 9v4', 'M12 17h.01'],
  'dots-vertical': ['M6 8a2 2 0 1 0 0-4 2 2 0 0 0 0 4z', 'M6 12a2 2 0 1 0 0-4 2 2 0 0 0 0 4z', 'M6 16a2 2 0 1 0 0-4 2 2 0 0 0 0 4z'],
  // video 字段：存放video对应的状态、配置或业务数据。
  video: ['M15 6H4a1 1 0 0 0-1 1v10a1 1 0 0 0 1 1h11a1 1 0 0 0 1-1V7a1 1 0 0 0-1-1z', 'M21 8l-5 4 5 4z'],
  // copy 字段：存放copy对应的状态、配置或业务数据。
  copy: ['M9 9h10v12H9z', 'M5 15H3V3h12v2'],
  // external 字段：存放external对应的状态、配置或业务数据。
  external: ['M14 4h6v6', 'M20 4l-9 9', 'M20 14v6H4V4h6'],
  // info 字段：存放info对应的状态、配置或业务数据。
  info: ['M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z', 'M12 11v5', 'M12 8h.01'],
  // activity 字段：状态脉搏折线，用于服务状态入口与监测。
  activity: ['M3 12h4l3-7 4 14 3-7h4'],
  // database 字段：圆柱形数据库，用于核心数据库模块。
  database: [
    'M12 3c4.4 0 8 1.3 8 3s-3.6 3-8 3-8-1.3-8-3 3.6-3 8-3z',
    'M4 6v6c0 1.7 3.6 3 8 3s8-1.3 8-3V6',
    'M4 12v6c0 1.7 3.6 3 8 3s8-1.3 8-3v-6',
  ],
  // filter 字段：存放filter对应的状态、配置或业务数据。
  filter: ['M3 5h18', 'M6 12h12', 'M10 19h4'],
  // user 字段：存放user对应的状态、配置或业务数据。
  user: ['M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2', 'M12 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8z'],
  'slider-expand': ['M4 12h16', 'M12 4v16'],
}
// props 常量：保存props的当前状态或计算值。
const props = withDefaults(
  defineProps<{
    // name 字段：存放name对应的状态、配置或业务数据。
    name: string
    // size 字段：存放筛选或汇总后的数量。
    size?: number
    // strokeWidth 字段：存放stroke Width对应的状态、配置或业务数据。
    strokeWidth?: number
  }>(),
  { size: 18, strokeWidth: 1.7 },
)

// paths 常量：根据依赖状态实时派生paths。
const paths = computed(() => icons[props.name] ?? icons.dot)
</script>

<template>
  <svg :width="size" :height="size" viewBox="0 0 24 24" fill="none" stroke="currentColor" :stroke-width="strokeWidth"
    stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false">
    <path v-for="(path, index) in paths" :key="index" :d="path" />
  </svg>
</template>
