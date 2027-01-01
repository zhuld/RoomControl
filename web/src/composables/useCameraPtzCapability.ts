import { ref } from 'vue'
import { readJson } from '../api'

export function useCameraPtzCapability() {
  const supported = ref(false)
  let version = 0

  function reset() {
    version += 1
    supported.value = false
  }

  async function probe(path: string): Promise<boolean> {
    const current = ++version
    supported.value = false
    try {
      const result = await readJson<{ supportsPtz: boolean }>(path)
      if (current !== version) return false
      supported.value = result.supportsPtz
    } catch (reason) {
      if (current !== version) return false
      console.warn('摄像头云台能力检测失败', reason)
    }
    return true
  }

  return { supported, probe, reset }
}
