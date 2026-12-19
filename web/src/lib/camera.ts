import type { CameraRecording } from '../types'

export type CameraBrand = 'custom' | 'hikvision' | 'dahua' | 'uniview' | 'kedacom'
export type CameraStream = 'main' | 'sub'

export function isRecordingInterrupted(
  recordingId: string | null | undefined,
  recordings: ReadonlyArray<Pick<CameraRecording, 'id' | 'status'>>,
): boolean {
  return !!recordingId && recordings.some((recording) => recording.id === recordingId && recording.status === 'Failed')
}

export interface CameraAddress {
  brand: CameraBrand
  host: string
  port: number
  channel: number
  stream: CameraStream
  rtspUrl: string
}

export const cameraBrandOptions: { value: CameraBrand; label: string }[] = [
  { value: 'hikvision', label: '海康威视' },
  { value: 'dahua', label: '大华' },
  { value: 'uniview', label: '宇视' },
  { value: 'kedacom', label: '科达' },
  { value: 'custom', label: '自定义' },
]

export const cameraStreamOptions: { value: CameraStream; label: string }[] = [
  { value: 'main', label: '主码流' },
  { value: 'sub', label: '子码流' },
]

export function cameraRtspUrl(address: CameraAddress): string {
  if (address.brand === 'custom') return address.rtspUrl.trim()

  const base = `rtsp://${address.host.trim()}:${address.port}`
  const sub = address.stream === 'sub'
  switch (address.brand) {
    case 'hikvision':
      return `${base}/Streaming/Channels/${address.channel * 100 + (sub ? 2 : 1)}`
    case 'dahua':
      return `${base}/cam/realmonitor?channel=${address.channel}&subtype=${sub ? 1 : 0}`
    case 'uniview':
      return `${base}/unicast/c${address.channel}/s${sub ? 1 : 0}/live`
    case 'kedacom':
      return `${base}/id=${sub ? 1 : 0}`
  }
}

export function cameraAddressFromUrl(rtspUrl: string): CameraAddress {
  const result: CameraAddress = {
    brand: 'custom',
    host: '',
    port: 554,
    channel: 1,
    stream: 'main',
    rtspUrl,
  }
  const match = /^rtsp:\/\/([^:/?#@]+):([0-9]+)\/(.+)$/.exec(rtspUrl)
  if (!match) return result

  const [, host, portText, path] = match
  const port = Number(portText)
  if (port < 1 || port > 65535) return result

  let brand: CameraBrand = 'custom'
  let channel = 1
  let stream: CameraStream = 'main'
  const hikvision = /^Streaming\/Channels\/([1-9][0-9]?)(01|02)$/.exec(path)
  const dahua = /^cam\/realmonitor\?channel=([1-9][0-9]?)&subtype=([01])$/.exec(path)
  const uniview = /^unicast\/c([1-9][0-9]?)\/s([01])\/live$/.exec(path)
  const kedacom = /^id=([01])$/.exec(path)
  if (hikvision) {
    brand = 'hikvision'
    channel = Number(hikvision[1])
    stream = hikvision[2] === '02' ? 'sub' : 'main'
  } else if (dahua) {
    brand = 'dahua'
    channel = Number(dahua[1])
    stream = dahua[2] === '1' ? 'sub' : 'main'
  } else if (uniview) {
    brand = 'uniview'
    channel = Number(uniview[1])
    stream = uniview[2] === '1' ? 'sub' : 'main'
  } else if (kedacom) {
    brand = 'kedacom'
    stream = kedacom[1] === '1' ? 'sub' : 'main'
  }

  if (brand === 'custom') return result
  const parsed = { brand, host, port, channel, stream, rtspUrl }
  return cameraRtspUrl(parsed) === rtspUrl ? parsed : result
}
