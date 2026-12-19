import { describe, expect, it } from 'vitest'
import { formatWorkspaceHash, isAppRootPath, parseWorkspaceHash } from './settings'

describe('workspace hash parsing', () => {
  it('accepts a plain workspace the role can access', () => {
    expect(parseWorkspaceHash('#overview', 'viewer')).toEqual({ workspace: 'overview', section: null })
    expect(parseWorkspaceHash('#operate', 'operator')).toEqual({ workspace: 'operate', section: null })
    expect(parseWorkspaceHash('#audit', 'admin')).toEqual({ workspace: 'audit', section: null })
  })

  it('keeps settings section only when the role can open it', () => {
    expect(parseWorkspaceHash('#settings/automation', 'operator')).toEqual({
      workspace: 'settings',
      section: 'automation',
    })
    expect(parseWorkspaceHash('#settings', 'admin')).toEqual({ workspace: 'settings', section: null })
  })

  it('rejects unknown or unauthorized addresses', () => {
    expect(parseWorkspaceHash('', 'admin')).toBeNull()
    expect(parseWorkspaceHash('#', 'admin')).toBeNull()
    expect(parseWorkspaceHash('#unknown', 'admin')).toBeNull()
    expect(parseWorkspaceHash('#audit', 'viewer')).toBeNull()
    expect(parseWorkspaceHash('#settings', 'viewer')).toBeNull()
    expect(parseWorkspaceHash('#settings/branding', 'operator')).toBeNull()
    expect(parseWorkspaceHash('#operate', undefined)).toBeNull()
    expect(parseWorkspaceHash('#overview', undefined)).toEqual({ workspace: 'overview', section: null })
  })

  it('redirects the old transfer link to site settings only for administrators', () => {
    expect(parseWorkspaceHash('#settings/transfer', 'admin')).toEqual({
      workspace: 'settings',
      section: 'branding',
    })
    expect(parseWorkspaceHash('#settings/transfer', 'operator')).toBeNull()
    expect(parseWorkspaceHash('#settings/transfer', 'viewer')).toBeNull()
  })

  it('only allows operators and administrators to open recordings', () => {
    expect(parseWorkspaceHash('#recordings', 'admin')).toEqual({ workspace: 'recordings', section: null })
    expect(parseWorkspaceHash('#recordings', 'operator')).toEqual({ workspace: 'recordings', section: null })
    expect(parseWorkspaceHash('#recordings', 'viewer')).toBeNull()
    expect(parseWorkspaceHash('#recordings', undefined)).toBeNull()
  })

  it('rejects any extra path segment', () => {
    expect(parseWorkspaceHash('#overview/extra', 'admin')).toBeNull()
    expect(parseWorkspaceHash('#settings/automation/extra', 'admin')).toBeNull()
  })

  it('accepts a trailing slash and leaves it to be canonicalized', () => {
    expect(parseWorkspaceHash('#operate/', 'admin')).toEqual({ workspace: 'operate', section: null })
  })
})

describe('app root path detection', () => {
  it('allows only the app entry path', () => {
    expect(isAppRootPath('/', '/')).toBe(true)
    expect(isAppRootPath('/operate', '/')).toBe(false)
    expect(isAppRootPath('/settings/automation', '/')).toBe(false)
    expect(isAppRootPath('/app/', '/app/')).toBe(true)
    expect(isAppRootPath('/app', '/app/')).toBe(true)
    expect(isAppRootPath('/app/rooms', '/app/')).toBe(false)
  })
})

describe('workspace hash formatting', () => {
  it('writes settings with a section and other workspaces without one', () => {
    expect(formatWorkspaceHash('settings', 'automation')).toBe('#settings/automation')
    expect(formatWorkspaceHash('settings', null)).toBe('#settings')
    expect(formatWorkspaceHash('overview', null)).toBe('#overview')
    expect(formatWorkspaceHash('overview', 'automation')).toBe('#overview')
  })

  it('turns a parsed result back into a canonical address', () => {
    const parsed = parseWorkspaceHash('#settings', 'operator')
    expect(parsed).toEqual({ workspace: 'settings', section: null })
    expect(formatWorkspaceHash('settings', parsed?.section ?? 'automation')).toBe(
      '#settings/automation',
    )
  })
})
