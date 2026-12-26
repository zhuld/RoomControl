import type { CameraRecording } from '../types'

// CameraBrand 类型：限定Camera Brand可用的数据形状或取值。
export type CameraBrand = 'custom' | 'hikvision' | 'dahua' | 'uniview' | 'kedacom'
// CameraStream 类型：限定Camera Stream可用的数据形状或取值。
export type CameraStream = 'main' | 'sub'

// isRecordingInterrupted：判断输入是否满足相应条件并返回布尔结果。
export function isRecordingInterrupted(
  // recordingId 字段：存放关联对象的唯一标识。
  recordingId: string | null | undefined,
  // recordings 字段：存放recordings对应的状态、配置或业务数据。
  recordings: ReadonlyArray<Pick<CameraRecording, 'id' | 'status'>>,
): boolean {
  return !!recordingId && recordings.some((recording) => recording.id === recordingId && recording.status === 'Failed')
}

// CameraAddress 接口：约束Camera Address所需的数据结构及字段类型。
export interface CameraAddress {
  // brand 字段：存放brand对应的状态、配置或业务数据。
  brand: CameraBrand
  // host 字段：存放host对应的状态、配置或业务数据。
  host: string
  // port 字段：存放port对应的状态、配置或业务数据。
  port: number
  // channel 字段：存放channel对应的状态、配置或业务数据。
  channel: number
  // stream 字段：存放stream对应的状态、配置或业务数据。
  stream: CameraStream
  // rtspUrl 字段：存放rtsp Url对应的状态、配置或业务数据。
  rtspUrl: string
}

// cameraBrandOptions 常量：保存界面选项及展示元数据。
export const cameraBrandOptions: { value: CameraBrand; label: string }[] = [
  { value: 'hikvision', label: '海康威视' },
  { value: 'dahua', label: '大华' },
  { value: 'uniview', label: '宇视' },
  { value: 'kedacom', label: '科达' },
  { value: 'custom', label: '自定义' },
]

// cameraStreamOptions 常量：保存界面选项及展示元数据。
export const cameraStreamOptions: { value: CameraStream; label: string }[] = [
  { value: 'main', label: '主码流' },
  { value: 'sub', label: '子码流' },
]

// cameraRtspUrl：根据摄像头品牌、地址、端口和码流生成 RTSP 地址。
export function cameraRtspUrl(address: CameraAddress): string {
  if (address.brand === 'custom') return address.rtspUrl.trim()

  // base 常量：保存base的当前状态或计算值。
  const base = `rtsp://${address.host.trim()}:${address.port}`
  // sub 常量：保存sub的当前状态或计算值。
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

// cameraAddressFromUrl：从 RTSP 地址解析摄像头品牌、主机、端口、通道和码流。
export function cameraAddressFromUrl(rtspUrl: string): CameraAddress {
  // result 常量：保存result的当前状态或计算值。
  const result: CameraAddress = {
    // brand 字段：存放brand对应的状态、配置或业务数据。
    brand: 'custom',
    // host 字段：存放host对应的状态、配置或业务数据。
    host: '',
    // port 字段：存放port对应的状态、配置或业务数据。
    port: 554,
    // channel 字段：存放channel对应的状态、配置或业务数据。
    channel: 1,
    // stream 字段：存放stream对应的状态、配置或业务数据。
    stream: 'main',
    rtspUrl,
  }
  // match 常量：保存match的当前状态或计算值。
  const match = /^rtsp:\/\/([^:/?#@]+):([0-9]+)\/(.+)$/.exec(rtspUrl)
  if (!match) return result

  // host、portText、path 常量：分别保存解构或声明所得的字段或状态。
  const [, host, portText, path] = match
  // port 常量：保存port的当前状态或计算值。
  const port = Number(portText)
  if (port < 1 || port > 65535) return result

  // brand 变量：保存brand的当前状态或计算值。
  let brand: CameraBrand = 'custom'
  // channel 变量：保存channel的当前状态或计算值。
  let channel = 1
  // stream 变量：保存stream的当前状态或计算值。
  let stream: CameraStream = 'main'
  // hikvision 常量：保存hikvision的当前状态或计算值。
  const hikvision = /^Streaming\/Channels\/([1-9][0-9]?)(01|02)$/.exec(path)
  // dahua 常量：保存dahua的当前状态或计算值。
  const dahua = /^cam\/realmonitor\?channel=([1-9][0-9]?)&subtype=([01])$/.exec(path)
  // uniview 常量：保存uniview的当前状态或计算值。
  const uniview = /^unicast\/c([1-9][0-9]?)\/s([01])\/live$/.exec(path)
  // kedacom 常量：保存kedacom的当前状态或计算值。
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
  // parsed 常量：保存parsed的当前状态或计算值。
  const parsed = { brand, host, port, channel, stream, rtspUrl }
  return cameraRtspUrl(parsed) === rtspUrl ? parsed : result
}
