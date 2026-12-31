// @ts-expect-error Node 内置模块只在 Vitest 运行期读取 CSS 文件，应用 tsconfig 不引入 Node 全局类型。
import { readFileSync } from 'node:fs'
import { describe, expect, it } from 'vitest'
import { themeOptions } from '../types'

const themesCss = readFileSync(new URL('./themes.css', import.meta.url), 'utf8')
const tokensCss = readFileSync(new URL('./tokens.css', import.meta.url), 'utf8')

// 主题 CSS 块解析：根块视为默认主题 pine，其余取 [data-theme] 名称。
function parseThemes(css: string): Record<string, Record<string, string>> {
  const stripped = css.replace(/\/\*[\s\S]*?\*\//g, '')
  const result: Record<string, Record<string, string>> = {}
  const blockPattern = /(:root|\[data-theme='[a-z]+'\])\s*\{([^}]*)\}/g
  let block: RegExpExecArray | null
  while ((block = blockPattern.exec(stripped))) {
    const selector = block[1]
    const name = selector === ':root' ? 'pine' : /\[data-theme='([a-z]+)'\]/.exec(selector)?.[1]
    if (!name) continue
    const tokens: Record<string, string> = {}
    const tokenPattern = /(--[a-z0-9-]+)\s*:\s*(#[0-9a-fA-F]{6})\s*;/g
    let token: RegExpExecArray | null
    while ((token = tokenPattern.exec(block[2]))) {
      tokens[token[1]] = token[2].toLowerCase()
    }
    result[name] = tokens
  }
  return result
}

function channels(hex: string): [number, number, number] {
  const value = hex.slice(1)
  return [
    parseInt(value.slice(0, 2), 16) / 255,
    parseInt(value.slice(2, 4), 16) / 255,
    parseInt(value.slice(4, 6), 16) / 255,
  ]
}

function relativeLuminance(hex: string): number {
  const linear = channels(hex).map((channel) =>
    channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4,
  )
  return 0.2126 * linear[0] + 0.7152 * linear[1] + 0.0722 * linear[2]
}

function contrastRatio(foreground: string, background: string): number {
  const foregroundLuminance = relativeLuminance(foreground)
  const backgroundLuminance = relativeLuminance(background)
  const lighter = Math.max(foregroundLuminance, backgroundLuminance)
  const darker = Math.min(foregroundLuminance, backgroundLuminance)
  return (lighter + 0.05) / (darker + 0.05)
}

// 与浏览器 sRGB 渐变一致，按通道线性插值取样颜色。
function mixHex(from: string, to: string, ratio: number): string {
  const a = channels(from)
  const b = channels(to)
  const mixed = a.map((channel, index) => Math.round((channel * (1 - ratio) + b[index] * ratio) * 255))
  return `#${mixed.map((channel) => channel.toString(16).padStart(2, '0')).join('')}`
}

const themes = parseThemes(themesCss)
const surfaces = ['--canvas', '--surface', '--surface-subtle', '--surface-raised', '--surface-inset', '--surface-hover']
const textTokens = ['--text', '--text-secondary', '--text-muted', '--text-faint']
const statusTokens = [
  ['--success-text', '--success-soft', '--success'],
  ['--warning-text', '--warning-soft', '--warning'],
  ['--danger-text', '--danger-soft', '--danger'],
  ['--info-text', '--info-soft', '--info'],
  ['--neutral-text', '--neutral-soft', '--neutral'],
] as const

describe('主题语义色对比度', () => {
  it('主题定义与主题选项保持同步', () => {
    expect(Object.keys(themes).sort()).toEqual(themeOptions.map((option) => option.value).sort())
  })

  it('主按钮渐变只使用通过对比度校验的 accent 端点', () => {
    const gradient = /--bg-gradient-accent:\s*([^;]+);/.exec(tokensCss)?.[1] ?? ''
    expect(gradient).toBe('linear-gradient(135deg, var(--accent) 0%, var(--accent-strong) 100%)')
  })

  it.each(themeOptions.map((option) => option.value))('%s 主题所有前景/背景组合达标', (themeName) => {
    const tokens = themes[themeName]
    expect(tokens, `缺少主题 ${themeName} 的 CSS 定义`).toBeDefined()
    const failures: string[] = []
    const check = (foreground: string, background: string, minimum: number) => {
      const fg = tokens[foreground]
      const bg = tokens[background]
      if (!fg || !bg) {
        failures.push(`缺少令牌 ${foreground} 或 ${background}`)
        return
      }
      const ratio = contrastRatio(fg, bg)
      if (ratio < minimum) {
        failures.push(`${foreground} on ${background} = ${ratio.toFixed(2)} < ${minimum}`)
      }
    }

    // 正文与辅助文字在所有表面色上均满足 4.5:1。
    for (const text of textTokens) {
      for (const surface of surfaces) check(text, surface, 4.5)
    }
    // 状态文字在表面色与自身浅底上满足 4.5:1；状态基色作为指示点/描边满足 3:1。
    for (const [text, soft, base] of statusTokens) {
      for (const background of [...surfaces, soft]) {
        check(text, background, 4.5)
        check(base, background, 3)
      }
    }
    // 强调色与深强调色作为文字/图标在表面色和浅强调底上满足 4.5:1。
    for (const accent of ['--accent', '--accent-strong']) {
      for (const background of [...surfaces, '--accent-soft']) check(accent, background, 4.5)
      check('--accent-contrast', accent, 4.5)
    }
    // 渐变按 0/25/50/75/100 取样，确保主按钮文字全程满足 4.5:1。
    for (let step = 0; step <= 4; step += 1) {
      const sample = mixHex(tokens['--accent'], tokens['--accent-strong'], step / 4)
      const ratio = contrastRatio(tokens['--accent-contrast'], sample)
      if (ratio < 4.5) {
        failures.push(`--accent-contrast on 渐变 ${Math.round((step / 4) * 100)}% = ${ratio.toFixed(2)} < 4.5`)
      }
    }
    // 红底徽标、侧栏文字与控件边框。
    check('--danger-contrast', '--danger', 4.5)
    for (const background of ['--rail', '--rail-hover', '--rail-active']) {
      check('--rail-text', background, 4.5)
    }
    check('--rail-muted', '--rail', 4.5)
    for (const surface of surfaces) check('--border-strong', surface, 3)

    expect(failures).toEqual([])
  })
})
