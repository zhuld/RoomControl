<script setup lang="ts">
// 登录页背景动画：粒子缓慢漂浮，靠近时互相连线，指针附近轻微排斥。
// 该组件使用 canvas 渲染粒子系统，支持自定义颜色、粒子数量、连线距离和速度。
// 具有响应式设计，会根据容器尺寸自动调整粒子数量，并尊系统减少动效设置。
import { onBeforeUnmount, onMounted, ref } from 'vue'
import { prefersReducedMotion } from '../../lib/motion'

// 登录页背景动画：粒子缓慢漂浮，靠近时互相连线，指针附近轻微排斥。
// 粒子对象，包含位置(x, y)和速度(vx, vy)属性。
// 粒子在画布内移动并相互连线，形成动态背景效果。
interface Particle {
  // x 字段：存放x对应的状态、配置或业务数据。
  x: number
  // y 字段：存放y对应的状态、配置或业务数据。
  y: number
  // vx 字段：存放vx对应的状态、配置或业务数据。
  vx: number
  // vy 字段：存放vy对应的状态、配置或业务数据。
  vy: number
}

// props 常量：保存props的当前状态或计算值。
const props = withDefaults(
  defineProps<{
    // 自定义颜色。如果不指定，将使用主题强调色(--accent)。主题切换后由下一次尺寸变化重新读取。
    color?: string
    // 粒子数量。大于0时使用固定数量，否则根据面积自动计算。
    count?: number
    // 粒子连线的最大距离。超过此距离不绘制连线。
    maxDistance?: number
    // 粒子移动速度。数值越快，粒子移动越快。
    speed?: number
  }>(),
  { color: '', count: 0, maxDistance: 150, speed: 1 },
)

// REPEL_RADIUS 常量：保存REPEL RADIUS的当前状态或计算值。
const REPEL_RADIUS = 150 // 指粒子围绕鼠标位置时的排斥半径，距离该范围内将产生排斥力

// canvasEl 常量：表示对应条件是否成立或功能是否启用。
const canvasEl = ref<HTMLCanvasElement | null>(null) // canvas 画元素引用

// canvas 2D 渲染上下文，在 resize 时初始化
let context: CanvasRenderingContext2D | null = null

// 粒子数组，每个粒子包含位置和速度
let particles: Particle[] = []

// 画布宽度，随容器尺寸变化
let width = 0

// 画布高度，随容器尺寸变化
let height = 0

// requestAnimationFrame 的句柄，用于控制动画循环
let frameHandle = 0

// 动画是否正在运行
let running = false

// 尺寸变化观察器，监控 canvas 容器尺寸变化
let resizeObserver: ResizeObserver | undefined

// 减少动效媒体查询，用于检测系统是否启用了减少动效
let motionQuery: MediaQueryList | null = null

// MutationObserver 用于监听 document 的 data-motion 属性变化
let motionObserver: MutationObserver | null = null

// 当前使用的画笔颜色，由 resolveColor() 决定
let strokeColor = ''

// pointer 对象用于追踪鼠标/触指位置
// 使用 NaN 初始化表示尚未获取有效坐标
const pointer = { x: Number.NaN, y: Number.NaN }

// alwaysRun 变量：保存always Run的当前状态或计算值。
let alwaysRun = true // 是否始终运行，设为 true 将忽略系统减少动效设置

// 未指定颜色时跟随主题强调色；主题切换后由下一次尺寸变化重新读取。
// 如果 props.color 有值，直接返回；否则从 CSS 变量 --accent 获取主题颜色。
function resolveColor() {
  if (props.color) return props.color
  return getComputedStyle(document.documentElement).getPropertyValue('--accent').trim()
}

// particleCount：处理与particle Count相关的输入并更新或返回调用方所需状态。
function particleCount() {
  if (props.count > 0) return props.count
  // 按面积决定数量，窄屏不会过于拥挤。
  // 计算公式：面积除以 14000，取 min(110, max(30, round(...))) 确保粒子数在 30-110 之间。
  return Math.min(110, Math.max(30, Math.round((width * height) / 14_000)))
}

// newParticle：处理与new Particle相关的输入并更新或返回调用方所需状态。
function newParticle(): Particle {
  // 创建一个新粒子，随机初始位置并在画布内部
  return {
    // x 字段：存放x对应的状态、配置或业务数据。
    x: Math.random() * width,
    // y 字段：存放y对应的状态、配置或业务数据。
    y: Math.random() * height,
    // vx 字段：存放vx对应的状态、配置或业务数据。
    vx: (Math.random() - 0.5) * 2 * props.speed,
    // vy 字段：存放vy对应的状态、配置或业务数据。
    vy: (Math.random() - 0.5) * 2 * props.speed,
  }
}

// 容器尺寸变化时只增减粒子，避免拖动窗口时整片粒子重新排布。
// 目标数量多于当前时移除粒子，少于时添加新粒子。
// 现有粒子的位置保留尽可能多，只在超出范围时随机重新定位。
function syncParticles() {
  // target 常量：保存target的当前状态或计算值。
  const target = particleCount()
  while (particles.length > target) particles.pop()
  while (particles.length < target) particles.push(newParticle())
  for (const particle of particles) {
    if (particle.x > width) particle.x = Math.random() * width
    if (particle.y > height) particle.y = Math.random() * height
  }
}

// resize：处理与resize相关的输入并更新或返回调用方所需状态。
function resize() {
  // canvas 常量：表示对应条件是否成立或功能是否启用。
  const canvas = canvasEl.value
  if (!canvas) return
  // rect 常量：保存rect的当前状态或计算值。
  const rect = canvas.getBoundingClientRect()
  width = Math.max(1, Math.round(rect.width))
  height = Math.max(1, Math.round(rect.height))
  // 高分屏按设备像素比放大画布，超过 2 倍只会增加开销。
  // devicePixelRatio 可能很大（如 2+），所以上限设为 2 以平衡性能和质量。
  const ratio = Math.min(window.devicePixelRatio || 1, 2)
  canvas.width = Math.round(width * ratio)
  canvas.height = Math.round(height * ratio)
  context = canvas.getContext('2d')
  context?.setTransform(ratio, 0, 0, ratio, 0, 0)
  strokeColor = resolveColor()
  // syncParticles 方法：执行该对象的sync Particles操作并更新或返回所需状态。
  syncParticles()
  // 减少动态效果时只保留一帧静态粒子；尺寸变化后重绘这一帧。
  if (!running) render()
}

// moveParticles：处理与move Particles相关的输入并更新或返回调用方所需状态。
function moveParticles() {
  for (const particle of particles) {
    particle.x += particle.vx
    particle.y += particle.vy
    if (particle.x <= 0 || particle.x >= width) {
      particle.vx = -particle.vx
      particle.x = Math.min(Math.max(particle.x, 0), width)
    }
    if (particle.y <= 0 || particle.y >= height) {
      particle.vy = -particle.vy
      particle.y = Math.min(Math.max(particle.y, 0), height)
    }
  }

  if (!Number.isFinite(pointer.x) || !Number.isFinite(pointer.y)) return
  for (const particle of particles) {
    // dx 常量：保存dx的当前状态或计算值。
    const dx = particle.x - pointer.x
    // dy 常量：保存dy的当前状态或计算值。
    const dy = particle.y - pointer.y
    // distanceSq 常量：保存distance Sq的当前状态或计算值。
    const distanceSq = dx * dx + dy * dy
    if (distanceSq === 0 || distanceSq > REPEL_RADIUS * REPEL_RADIUS) continue
    // distance 常量：保存distance的当前状态或计算值。
    const distance = Math.sqrt(distanceSq)
    // 排斥力计算：距离越近，排斥力越强
    // 公式：(R² - d²) / R² * 1.4，其中 R 是半径，d 是当前距离
    const push = ((REPEL_RADIUS * REPEL_RADIUS - distanceSq) / (REPEL_RADIUS * REPEL_RADIUS)) * 1.4
    particle.x += (dx / distance) * push
    particle.y += (dy / distance) * push
  }
}

// render：处理与render相关的输入并更新或返回调用方所需状态。
function render() {
  // ctx 常量：保存ctx的当前状态或计算值。
  const ctx = context
  if (!ctx) return
  ctx.clearRect(0, 0, width, height)

  // color 常量：保存color的当前状态或计算值。
  const color = strokeColor
  if (!color) return
  // linkDistanceSq 常量：保存link Distance Sq的当前状态或计算值。
  const linkDistanceSq = props.maxDistance * props.maxDistance
  // hasPointer 常量：表示对应条件是否成立或功能是否启用。
  const hasPointer = Number.isFinite(pointer.x) && Number.isFinite(pointer.y)
  ctx.strokeStyle = color
  ctx.fillStyle = color
  ctx.lineWidth = 1

  // drawLink 常量：保存draw Link的当前状态或计算值。
  const drawLink = (x1: number, y1: number, x2: number, y2: number) => {
    // dx 常量：保存dx的当前状态或计算值。
    const dx = x1 - x2
    // dy 常量：保存dy的当前状态或计算值。
    const dy = y1 - y2
    // distanceSq 常量：保存distance Sq的当前状态或计算值。
    const distanceSq = dx * dx + dy * dy
    if (distanceSq > linkDistanceSq) return
    ctx.globalAlpha = (1 - distanceSq / linkDistanceSq) * 0.35 // 根据距离计算透明度：距离越近，线条越明显
    ctx.beginPath()
    ctx.moveTo(x1, y1)
    ctx.lineTo(x2, y2)
    ctx.stroke()
  }

  for (let i = 0; i < particles.length; i += 1) {
    // 遍历每个粒子，绘制与其他粒子的连线，以及与指针的连线
    const particle = particles[i]
    for (let j = i + 1; j < particles.length; j += 1) {
      // other 常量：保存other的当前状态或计算值。
      const other = particles[j]
      // drawLink 方法：执行该对象的draw Link操作并更新或返回所需状态。
      drawLink(particle.x, particle.y, other.x, other.y)
    }
    // 如果有指针位置，绘制粒子到指针的连线
    if (hasPointer) drawLink(particle.x, particle.y, pointer.x, pointer.y)
  }

  ctx.globalAlpha = 0.5 // 粒子填充半透明效果
  for (const particle of particles) {
    // 绘制粒子：在粒子位置绘制半径为1.6的圆形
    ctx.beginPath()
    ctx.arc(particle.x, particle.y, 1.6, 0, Math.PI * 2)
    ctx.fill()
  }
  ctx.globalAlpha = 1
}
// tick：处理与tick相关的输入并更新或返回调用方所需状态。
function tick() {
  // 仅当动画正在运行时才更新
  if (!running) return
  // moveParticles 方法：执行该对象的move Particles操作并更新或返回所需状态。
  moveParticles()
  // render 方法：执行该对象的render操作并更新或返回所需状态。
  render()
  frameHandle = requestAnimationFrame(tick)
}

// startMotion：处理与start Motion相关的输入并更新或返回调用方所需状态。
function startMotion() {
  // 如果已经在运行则不重复启动
  if (running) return
  running = true
  frameHandle = requestAnimationFrame(tick)
}

// stopMotion：处理与stop Motion相关的输入并更新或返回调用方所需状态。
function stopMotion() {
  // 停止动画运行
  running = false
  // 重置指针位置为 NaN，防止残留效果
  pointer.x = Number.NaN
  pointer.y = Number.NaN
  // 取消当前的动画帧
  if (frameHandle) cancelAnimationFrame(frameHandle)
  frameHandle = 0
}

// 偏好变化时原地启停，不重建画布：关闭动效保留当前静态画面。
function syncMotion() {
  if (alwaysRun) {
    // startMotion 方法：执行该对象的start Motion操作并更新或返回所需状态。
    startMotion()
    return
  }
  if (prefersReducedMotion()) {
    // stopMotion 方法：执行该对象的stop Motion操作并更新或返回所需状态。
    stopMotion()
    // render 方法：执行该对象的render操作并更新或返回所需状态。
    render()
    return
  }
  // startMotion 方法：执行该对象的start Motion操作并更新或返回所需状态。
  startMotion()
}

// handlePointerMove：响应对应事件并同步应用状态。
function handlePointerMove(event: PointerEvent) {
  // 仅当动画正在运行时才更新指针位置
  if (!running) return
  // canvas 常量：表示对应条件是否成立或功能是否启用。
  const canvas = canvasEl.value
  if (!canvas) return
  // rect 常量：保存rect的当前状态或计算值。
  const rect = canvas.getBoundingClientRect()
  pointer.x = event.clientX - rect.left
  pointer.y = event.clientY - rect.top
}

// handlePointerOut：响应对应事件并同步应用状态。
function handlePointerOut(event: PointerEvent) {
  // 指针离开窗口时才取消吸附，窗口内移动保持跟随。
  if (event.relatedTarget === null) {
    pointer.x = Number.NaN
    pointer.y = Number.NaN
  }
}

onMounted(() => {
  // 初始化：获取 canvas 引用并进行初始化设置
  const canvas = canvasEl.value
  if (!canvas) return
  // resize 方法：执行该对象的resize操作并更新或返回所需状态。
  resize()
  resizeObserver = new ResizeObserver(resize)
  resizeObserver.observe(canvas)
  window.addEventListener('pointermove', handlePointerMove, { passive: true })
  window.addEventListener('pointerout', handlePointerOut, { passive: true })

  // 设置减少动效媒体查询，当系统设置变化时同步动画状态
  motionQuery = window.matchMedia('(prefers-reduced-motion: reduce)')
  motionQuery.addEventListener('change', syncMotion)
  // 监听 data-motion 属性变化，用于响应主题或设置变化
  motionObserver = new MutationObserver(syncMotion)
  motionObserver.observe(document.documentElement, { attributes: true, attributeFilter: ['data-motion'] })

  // 启动或停止动画，根据系统设置决定
  syncMotion()
})

onBeforeUnmount(() => {
  // 清理：停止动画并移除所有事件监听器和观察器
  stopMotion()
  resizeObserver?.disconnect()
  motionQuery?.removeEventListener('change', syncMotion)
  motionObserver?.disconnect()
  window.removeEventListener('pointermove', handlePointerMove)
  window.removeEventListener('pointerout', handlePointerOut)
})
</script>

<template>
  <div class="canvas-nest" aria-hidden="true">
    <canvas ref="canvasEl"></canvas>
  </div>
</template>