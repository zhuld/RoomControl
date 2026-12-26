// 内网部署通常是普通 HTTP，浏览器只在安全上下文（HTTPS / localhost）提供异步剪贴板 API，
// 因此先尝试 navigator.clipboard，不可用或被拒绝时回退到隐藏 textarea + execCommand。
async function writeWithClipboardApi(value: string): Promise<boolean> {
  if (!window.isSecureContext || !navigator.clipboard?.writeText) return false
  try {
    await navigator.clipboard.writeText(value)
    return true
  } catch {
    return false
  }
}

// writeWithTextArea：处理与write With Text Area相关的输入并更新或返回调用方所需状态。
function writeWithTextArea(value: string): boolean {
  // previousFocus 常量：保存previous Focus的当前状态或计算值。
  const previousFocus = document.activeElement as HTMLElement | null
  // textarea 常量：保存textarea的当前状态或计算值。
  const textarea = document.createElement('textarea')
  textarea.value = value
  // 只读 + 屏幕外定位：不打断滚动，也不会在移动端弹出键盘。
  textarea.setAttribute('readonly', '')
  textarea.classList.add('clipboard-textarea')

  // copied 变量：保存copied的当前状态或计算值。
  let copied: boolean
  try {
    document.body.append(textarea)
    textarea.focus({ preventScroll: true })
    textarea.select()
    textarea.setSelectionRange(0, value.length)
    copied = document.execCommand('copy')
  } catch {
    copied = false
  } finally {
    textarea.remove()
    previousFocus?.focus?.({ preventScroll: true })
  }
  return copied
}

/** 返回是否成功写入剪贴板；失败时调用方应提示用户手动复制。 */
async function copyText(value: string): Promise<boolean> {
  if (!value) return false
  if (await writeWithClipboardApi(value)) return true
  return writeWithTextArea(value)
}

/** 复制并生成统一提示，各页面直接交给通知或 Toast。 */
export async function copyTextNotice(value: string, label: string) {
  // ok 常量：保存ok的当前状态或计算值。
  const ok = await copyText(value)
  return {
    // message 字段：存放操作失败信息或提示文本。
    message: ok ? `已复制${label}。` : `无法访问剪贴板，请手动复制：${value}`,
    // isError 字段：表示对应条件是否成立或功能是否启用。
    isError: !ok,
  }
}
