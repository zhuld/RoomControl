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

function writeWithTextArea(value: string): boolean {
  const previousFocus = document.activeElement as HTMLElement | null
  const textarea = document.createElement('textarea')
  textarea.value = value
  // 只读 + 屏幕外定位：不打断滚动，也不会在移动端弹出键盘。
  textarea.setAttribute('readonly', '')
  textarea.style.position = 'fixed'
  textarea.style.top = '0'
  textarea.style.left = '0'
  textarea.style.width = '1px'
  textarea.style.height = '1px'
  textarea.style.padding = '0'
  textarea.style.border = '0'
  textarea.style.opacity = '0'
  textarea.style.pointerEvents = 'none'

  let copied = false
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
export async function copyText(value: string): Promise<boolean> {
  if (!value) return false
  if (await writeWithClipboardApi(value)) return true
  return writeWithTextArea(value)
}
