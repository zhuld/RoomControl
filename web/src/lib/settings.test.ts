import { describe, expect, it } from 'vitest'
import { parseWorkspaceHash } from './settings'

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
    expect(parseWorkspaceHash('#settings/branding', 'operator')).toEqual({
      workspace: 'settings',
      section: null,
    })
    expect(parseWorkspaceHash('#settings', 'admin')).toEqual({ workspace: 'settings', section: null })
  })

  it('rejects unknown or unauthorized addresses', () => {
    expect(parseWorkspaceHash('', 'admin')).toBeNull()
    expect(parseWorkspaceHash('#', 'admin')).toBeNull()
    expect(parseWorkspaceHash('#unknown', 'admin')).toBeNull()
    expect(parseWorkspaceHash('#audit', 'viewer')).toBeNull()
    expect(parseWorkspaceHash('#settings', 'viewer')).toBeNull()
    expect(parseWorkspaceHash('#operate', undefined)).toBeNull()
    expect(parseWorkspaceHash('#overview', undefined)).toEqual({ workspace: 'overview', section: null })
  })
})
