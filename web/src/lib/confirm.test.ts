import { describe, expect, it } from 'vitest'
import { confirmation, confirmAction, resolveConfirmation, useConfirm } from './confirm'

describe('confirm', () => {
  it('binds defaults and lets the call site override them', async () => {
    const confirm = useConfirm({ title: '删除任务', actionLabel: '确认删除', tone: 'danger' })
    const pending = confirm('确定删除？')

    expect(confirmation.value).toEqual({
      message: '确定删除？',
      title: '删除任务',
      actionLabel: '确认删除',
      tone: 'danger',
      confirmDisabled: false,
    })

    resolveConfirmation(true)
    await expect(pending).resolves.toBe(true)
    expect(confirmation.value).toBeNull()
  })

  it('rejects a second confirmation while one is already open', async () => {
    const pending = confirmAction('第一个确认')

    await expect(confirmAction('第二个确认')).resolves.toBe(false)
    expect(confirmation.value?.message).toBe('第一个确认')

    resolveConfirmation(false)
    await expect(pending).resolves.toBe(false)
    expect(confirmation.value).toBeNull()
  })
})
