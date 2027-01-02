import { describe, expect, it } from 'vitest'
import { confirmation, confirmAction, resolveConfirmation, useConfirm } from '../src/lib/confirm'

describe('confirm', () => {
  it('binds defaults and lets the call site override them', async () => {
    // confirm 常量：保存confirm的当前状态或计算值。
    const confirm = useConfirm({ title: '删除任务', actionLabel: '确认删除', tone: 'danger' })
    // pending 常量：指示相应异步操作是否正在进行。
    const pending = confirm('确认删除？')

    expect(confirmation.value).toEqual({
      // message 字段：存放操作失败信息或提示文本。
      message: '确认删除？',
      // title 字段：存放title对应的状态、配置或业务数据。
      title: '删除任务',
      // actionLabel 字段：存放action Label对应的状态、配置或业务数据。
      actionLabel: '确认删除',
      // tone 字段：存放tone对应的状态、配置或业务数据。
      tone: 'danger',
      // confirmDisabled 字段：存放confirm Disabled对应的状态、配置或业务数据。
      confirmDisabled: false,
    })

    // resolveConfirmation 方法：执行该对象的resolve Confirmation操作并更新或返回所需状态。
    resolveConfirmation(true)
    await expect(pending).resolves.toBe(true)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(confirmation.value).toBeNull()
  })

  it('rejects a second confirmation while one is already open', async () => {
    // pending 常量：指示相应异步操作是否正在进行。
    const pending = confirmAction('第一个确认')

    await expect(confirmAction('第二个确认')).resolves.toBe(false)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(confirmation.value?.message).toBe('第一个确认')

    // resolveConfirmation 方法：执行该对象的resolve Confirmation操作并更新或返回所需状态。
    resolveConfirmation(false)
    await expect(pending).resolves.toBe(false)
    // expect 方法：执行该对象的expect操作并更新或返回所需状态。
    expect(confirmation.value).toBeNull()
  })
})
