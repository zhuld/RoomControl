import { ref } from 'vue'

type AudioVideo = Pick<HTMLVideoElement, 'muted' | 'play'>

export function useCameraAudio(getVideo: () => AudioVideo | null, onError: (error: unknown) => void) {
  const muted = ref(true)
  let version = 0

  function reset() {
    version += 1
    muted.value = true
    const video = getVideo()
    if (video) video.muted = true
  }

  async function toggle() {
    const video = getVideo()
    if (!video) return

    const current = ++version
    muted.value = !muted.value
    video.muted = muted.value
    if (muted.value) return

    try {
      await video.play()
    } catch (error) {
      if (current !== version || getVideo() !== video) return
      video.muted = true
      muted.value = true
      onError(error)
    }
  }

  return { muted, reset, toggle }
}
