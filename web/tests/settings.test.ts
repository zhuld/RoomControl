import { describe, expect, it } from 'vitest'
import { formatWorkspaceHash, isAppRootPath, parseWorkspaceHash } from '../src/lib/settings'

describe('workspace hash parsing', () => {
  it('accepts a plain workspace the role can access', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#overview', 'viewer')).toEqual({ workspace: 'overview', section: null })
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#operate', 'operator')).toEqual({ workspace: 'operate', section: null })
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#audit', 'admin')).toEqual({ workspace: 'audit', section: null })
  })

  it('keeps settings section only when the role can open it', () => {
    expect(parseWorkspaceHash('#settings/automation', 'operator')).toEqual({
      // workspace 字段：存放workspace对应的状态、配置或业务数据。
      workspace: 'settings',
      // section 字段：存放section对应的状态、配置或业务数据。
      section: 'automation',
    })
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#settings', 'admin')).toEqual({ workspace: 'settings', section: null })
  })

  it('keeps service status available only to administrators', () => {
    expect(parseWorkspaceHash('#settings/status', 'admin')).toEqual({
      workspace: 'settings',
      section: 'status',
    })
    expect(parseWorkspaceHash('#settings/status', 'operator')).toBeNull()
    expect(parseWorkspaceHash('#settings/status', 'viewer')).toBeNull()
  })

  it('keeps API documentation available only to administrators', () => {
    expect(parseWorkspaceHash('#settings/api', 'admin')).toEqual({
      workspace: 'settings',
      section: 'api',
    })
    expect(parseWorkspaceHash('#settings/api', 'operator')).toBeNull()
    expect(parseWorkspaceHash('#settings/api', 'viewer')).toBeNull()
  })

  it('rejects unknown or unauthorized addresses', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('', 'admin')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#', 'admin')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#unknown', 'admin')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#audit', 'viewer')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#settings', 'viewer')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#settings/branding', 'operator')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#operate', undefined)).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#overview', undefined)).toEqual({ workspace: 'overview', section: null })
  })

  it('redirects the old transfer link to site settings only for administrators', () => {
    expect(parseWorkspaceHash('#settings/transfer', 'admin')).toEqual({
      // workspace 字段：存放workspace对应的状态、配置或业务数据。
      workspace: 'settings',
      // section 字段：存放section对应的状态、配置或业务数据。
      section: 'branding',
    })
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#settings/transfer', 'operator')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#settings/transfer', 'viewer')).toBeNull()
  })

  it('only allows operators and administrators to open recordings', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#recordings', 'admin')).toEqual({ workspace: 'recordings', section: null })
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#recordings', 'operator')).toEqual({ workspace: 'recordings', section: null })
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#recordings', 'viewer')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#recordings', undefined)).toBeNull()
  })

  it('rejects any extra path segment', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#overview/extra', 'admin')).toBeNull()
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#settings/automation/extra', 'admin')).toBeNull()
  })

  it('accepts a trailing slash and leaves it to be canonicalized', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parseWorkspaceHash('#operate/', 'admin')).toEqual({ workspace: 'operate', section: null })
  })
})

describe('app root path detection', () => {
  it('allows only the app entry path', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isAppRootPath('/', '/')).toBe(true)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isAppRootPath('/operate', '/')).toBe(false)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isAppRootPath('/settings/automation', '/')).toBe(false)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isAppRootPath('/app/', '/app/')).toBe(true)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isAppRootPath('/app', '/app/')).toBe(true)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(isAppRootPath('/app/rooms', '/app/')).toBe(false)
  })
})

describe('workspace hash formatting', () => {
  it('writes settings with a section and other workspaces without one', () => {
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatWorkspaceHash('settings', 'automation')).toBe('#settings/automation')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatWorkspaceHash('settings', null)).toBe('#settings')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatWorkspaceHash('overview', null)).toBe('#overview')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(formatWorkspaceHash('overview', 'automation')).toBe('#overview')
  })

  it('turns a parsed result back into a canonical address', () => {
    // parsed 常量：保存parsed的当前状态或计算值。
    const parsed = parseWorkspaceHash('#settings', 'operator')
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(parsed).toEqual({ workspace: 'settings', section: null })
    expect(formatWorkspaceHash('settings', parsed?.section ?? 'automation')).toBe(
      '#settings/automation',
    )
  })
})
