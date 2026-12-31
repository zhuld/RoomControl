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

// 用隐藏 textarea + execCommand 复制，兼容非安全上下文。
function writeWithTextArea(value: string): boolean {
  // 复制前记录焦点，结束后恢复以免焦点遗留在临时元素上。
  const previousFocus = document.activeElement as HTMLElement | null
  const textarea = document.createElement('textarea')
  textarea.value = value
  // 只读 + 屏幕外定位：不打断滚动，也不会在移动端弹出键盘。
  textarea.setAttribute('readonly', '')
  textarea.classList.add('clipboard-textarea')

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
  // 根据复制结果生成成功提示或携带原文的降级提示，便于用户手动复制。
  const ok = await copyText(value)
  return {
    // 成功时说明已复制的对象，失败时给出可手动复制的原文。
    message: ok ? `已复制${label}。` : `无法访问剪贴板，请手动复制：${value}`,
    // 失败时标记为错误提示。
    isError: !ok,
  }
}
