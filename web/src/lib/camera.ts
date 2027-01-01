import type { CameraRecording, RoomCamera } from '../types'

// 摄像头品牌；custom 表示直接使用用户填写的完整 RTSP 地址。
export type CameraBrand = 'custom' | 'hikvision' | 'dahua' | 'uniview' | 'kedacom'
// 摄像头码流：主码流或子码流。
export type CameraStream = 'main' | 'sub'

// 读取教室内全部摄像头；优先使用多摄像头列表，旧数据回退到单个摄像头字段。
export function roomCameras(
  room: Pick<{ camera: RoomCamera | null; cameras?: RoomCamera[] }, 'camera' | 'cameras'> | null | undefined,
): RoomCamera[] {
  if (!room) return []
  if (room.cameras && room.cameras.length > 0) return room.cameras
  return room.camera ? [room.camera] : []
}

// 返回摄像头显示名称；旧数据缺少名称时按序号生成可读名称。
export function cameraDisplayName(camera: RoomCamera, index = 0): string {
  return camera.name?.trim() || `摄像头 ${index + 1}`
}

// 判断指定录像是否在列表中且状态为 Failed（即录像中断）。
export function isRecordingInterrupted(
  // 当前录像 ID；为空时视为未中断。
  recordingId: string | null | undefined,
  // 最近录像列表，只读取 id 与 status。
  recordings: ReadonlyArray<Pick<CameraRecording, 'id' | 'status'>>,
): boolean {
  return !!recordingId && recordings.some((recording) => recording.id === recordingId && recording.status === 'Failed')
}

// 摄像头连接参数，可生成或解析出 RTSP 地址。
export interface CameraAddress {
  // 摄像头品牌。
  brand: CameraBrand
  // 主机地址（不含协议与端口）。
  host: string
  // RTSP 端口，默认 554。
  port: number
  // 通道号，从 1 开始。
  channel: number
  // 码流类型。
  stream: CameraStream
  // 品牌为 custom 时使用的完整 RTSP 地址。
  rtspUrl: string
}

// 摄像头品牌下拉选项。
export const cameraBrandOptions: { value: CameraBrand; label: string }[] = [
  { value: 'hikvision', label: '海康威视' },
  { value: 'dahua', label: '大华' },
  { value: 'uniview', label: '宇视' },
  { value: 'kedacom', label: '科达' },
  { value: 'custom', label: '自定义' },
]

// 摄像头码流下拉选项。
export const cameraStreamOptions: { value: CameraStream; label: string }[] = [
  { value: 'main', label: '主码流' },
  { value: 'sub', label: '子码流' },
]

// cameraRtspUrl：根据摄像头品牌、地址、端口和码流生成 RTSP 地址。
export function cameraRtspUrl(address: CameraAddress): string {
  if (address.brand === 'custom') return address.rtspUrl.trim()

  // 所有品牌共用的协议、主机与端口前缀。
  const base = `rtsp://${address.host.trim()}:${address.port}`
  // 子码流标记：各品牌路径中对应的码流编号不同。
  const sub = address.stream === 'sub'
  switch (address.brand) {
    case 'hikvision':
      // 海康通道号按 通道*100 + 码流(1 主 / 2 子) 编码，如 101/102。
      return `${base}/Streaming/Channels/${address.channel * 100 + (sub ? 2 : 1)}`
    case 'dahua':
      return `${base}/cam/realmonitor?channel=${address.channel}&subtype=${sub ? 1 : 0}`
    case 'uniview':
      return `${base}/unicast/c${address.channel}/s${sub ? 1 : 0}/live`
    case 'kedacom':
      return `${base}/id=${sub ? 1 : 0}`
  }
}

// cameraAddressFromUrl：从 RTSP 地址解析摄像头品牌、主机、端口、通道和码流。
export function cameraAddressFromUrl(rtspUrl: string): CameraAddress {
  // 解析失败或非标准地址时回退为 custom，仅保留原始地址。
  const result: CameraAddress = {
    brand: 'custom',
    host: '',
    port: 554,
    channel: 1,
    stream: 'main',
    rtspUrl,
  }
  // 只接受 rtsp://host:port/path 形式，不支持带认证信息或查询参数的地址。
  const match = /^rtsp:\/\/([^:/?#@]+):([0-9]+)\/(.+)$/.exec(rtspUrl)
  if (!match) return result

  const [, host, portText, path] = match
  const port = Number(portText)
  if (port < 1 || port > 65535) return result

  let brand: CameraBrand = 'custom'
  let channel = 1
  let stream: CameraStream = 'main'
  // 按各品牌标准路径匹配，捕获通道号与码流编号。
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
  // 仅当解析结果能按该品牌规则还原出完全一致的地址时才采用，避免误判自定义地址。
  const parsed = { brand, host, port, channel, stream, rtspUrl }
  return cameraRtspUrl(parsed) === rtspUrl ? parsed : result
}
