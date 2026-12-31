<script setup lang="ts">
// 登录页背景动画：canvas 粒子系统，粒子缓慢漂浮、靠近时互相连线、指针附近轻微排斥。
// 支持自定义颜色、粒子数量、连线距离和速度；根据容器尺寸自动调整粒子数量，并遵循系统减少动效设置。
import { onBeforeUnmount, onMounted, ref } from 'vue'
import { prefersReducedMotion } from '../../lib/motion'

// 粒子对象：x/y 为画布内位置（CSS 像素），vx/vy 为每帧位移速度。
interface Particle {
  x: number
  y: number
  vx: number
  vy: number
}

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

// 指针排斥半径：粒子进入该范围（CSS 像素）时受到向外推力。
const REPEL_RADIUS = 150

// canvas 元素引用；context 为 2D 渲染上下文，在 resize 时获取并按设备像素比重设变换。
const canvasEl = ref<HTMLCanvasElement | null>(null)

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
// pointer 保存指针相对画布的坐标，NaN 表示尚无有效指针位置。
const pointer = { x: Number.NaN, y: Number.NaN }

// 是否始终运行：为 true 时忽略系统减少动效设置；当前组件未暴露开关，默认持续播放。
let alwaysRun = true

// 未指定颜色时跟随主题强调色；主题切换后由下一次尺寸变化重新读取。
// 如果 props.color 有值，直接返回；否则从 CSS 变量 --accent 获取主题颜色。
function resolveColor() {
  if (props.color) return props.color
  return getComputedStyle(document.documentElement).getPropertyValue('--accent').trim()
}

function particleCount() {
  if (props.count > 0) return props.count
  // 按面积决定数量，窄屏不会过于拥挤。
  // 计算公式：面积除以 14000，取 min(110, max(30, round(...))) 确保粒子数在 30-110 之间。
  return Math.min(110, Math.max(30, Math.round((width * height) / 14_000)))
}

// 在画布内随机位置生成粒子，速度方向随机并乘以 speed 缩放。
function newParticle(): Particle {
  // 创建一个新粒子，随机初始位置并在画布内部
  return {
    x: Math.random() * width,
    y: Math.random() * height,
    vx: (Math.random() - 0.5) * 2 * props.speed,
    vy: (Math.random() - 0.5) * 2 * props.speed,
  }
}

// 容器尺寸变化时只增减粒子，避免拖动窗口时整片粒子重新排布。
// 目标数量多于当前时移除粒子，少于时添加新粒子。
// 现有粒子的位置保留尽可能多，只在超出范围时随机重新定位。
function syncParticles() {
  const target = particleCount()
  while (particles.length > target) particles.pop()
  while (particles.length < target) particles.push(newParticle())
  for (const particle of particles) {
    if (particle.x > width) particle.x = Math.random() * width
    if (particle.y > height) particle.y = Math.random() * height
  }
}

// 同步画布尺寸到容器 CSS 尺寸（高分屏按最多 2 倍 DPR 放大），重建上下文变换、
// 读取当前主题色并调整粒子数量；非动画状态下重绘一帧静态画面。
function resize() {
  const canvas = canvasEl.value
  if (!canvas) return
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
  syncParticles()
  // 减少动态效果时只保留一帧静态粒子；尺寸变化后重绘这一帧。
  if (!running) render()
}

// 每帧推进粒子：碰壁时反转对应方向速度并限制在边界内；
// 指针存在时对半径内的粒子施加随距离衰减的排斥推力。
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
    const dx = particle.x - pointer.x
    const dy = particle.y - pointer.y
    const distanceSq = dx * dx + dy * dy
    if (distanceSq === 0 || distanceSq > REPEL_RADIUS * REPEL_RADIUS) continue
    const distance = Math.sqrt(distanceSq)
    // 排斥力计算：距离越近，排斥力越强
    // 公式：(R² - d²) / R² * 1.4，其中 R 是半径，d 是当前距离
    const push = ((REPEL_RADIUS * REPEL_RADIUS - distanceSq) / (REPEL_RADIUS * REPEL_RADIUS)) * 1.4
    particle.x += (dx / distance) * push
    particle.y += (dy / distance) * push
  }
}

// 清空画布后绘制：按距离衰减透明度连接近邻粒子（及指针），最后绘制半透明圆点粒子。
function render() {
  const ctx = context
  if (!ctx) return
  ctx.clearRect(0, 0, width, height)

  const color = strokeColor
  if (!color) return
  const linkDistanceSq = props.maxDistance * props.maxDistance
  const hasPointer = Number.isFinite(pointer.x) && Number.isFinite(pointer.y)
  ctx.strokeStyle = color
  ctx.fillStyle = color
  ctx.lineWidth = 1

  const drawLink = (x1: number, y1: number, x2: number, y2: number) => {
    const dx = x1 - x2
    const dy = y1 - y2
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
      const other = particles[j]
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
// 动画帧循环：仅运行中推进物理并重绘，再预约下一帧。
function tick() {
  // 仅当动画正在运行时才更新
  if (!running) return
  moveParticles()
  render()
  frameHandle = requestAnimationFrame(tick)
}

// 启动 requestAnimationFrame 循环（重复调用安全）。
function startMotion() {
  // 如果已经在运行则不重复启动
  if (running) return
  running = true
  frameHandle = requestAnimationFrame(tick)
}

// 停止动画循环、取消当前帧并清空指针状态，避免恢复后残留排斥效果。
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
    startMotion()
    return
  }
  if (prefersReducedMotion()) {
    stopMotion()
    render()
    return
  }
  startMotion()
}

// 记录指针在画布内的相对坐标；静止或减少动效时不更新。
function handlePointerMove(event: PointerEvent) {
  // 仅当动画正在运行时才更新指针位置
  if (!running) return
  const canvas = canvasEl.value
  if (!canvas) return
  const rect = canvas.getBoundingClientRect()
  pointer.x = event.clientX - rect.left
  pointer.y = event.clientY - rect.top
}

// 指针离开窗口时清除坐标。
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