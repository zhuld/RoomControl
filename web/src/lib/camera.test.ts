import { describe, expect, it } from 'vitest'
import { cameraAddressFromUrl, cameraRtspUrl, isRecordingInterrupted, type CameraBrand, type CameraStream } from './camera'

describe('recording interruption', () => {
  it('only reports failure for the previously active recording', () => {
    const items = [{ id: 'old', status: 'Failed' }, { id: 'active', status: 'Completed' }]
    expect(isRecordingInterrupted('old', items)).toBe(true)
    expect(isRecordingInterrupted('active', items)).toBe(false)
    expect(isRecordingInterrupted(null, items)).toBe(false)
    expect(isRecordingInterrupted('missing', items)).toBe(false)
  })
})

describe('camera RTSP presets', () => {
  it.each([
    ['hikvision', 'main', 'rtsp://192.168.1.64:8554/Streaming/Channels/201'],
    ['hikvision', 'sub', 'rtsp://192.168.1.64:8554/Streaming/Channels/202'],
    ['dahua', 'main', 'rtsp://192.168.1.64:8554/cam/realmonitor?channel=2&subtype=0'],
    ['dahua', 'sub', 'rtsp://192.168.1.64:8554/cam/realmonitor?channel=2&subtype=1'],
    ['uniview', 'main', 'rtsp://192.168.1.64:8554/unicast/c2/s0/live'],
    ['uniview', 'sub', 'rtsp://192.168.1.64:8554/unicast/c2/s1/live'],
    ['kedacom', 'main', 'rtsp://192.168.1.64:8554/id=0'],
    ['kedacom', 'sub', 'rtsp://192.168.1.64:8554/id=1'],
  ] as [CameraBrand, CameraStream, string][])('builds and restores %s %s', (brand, stream, expected) => {
    const address = { brand, host: '192.168.1.64', port: 8554, channel: 2, stream, rtspUrl: '' }
    expect(cameraRtspUrl(address)).toBe(expected)
    const parsed = cameraAddressFromUrl(expected)
    expect(parsed.brand).toBe(brand)
    expect(parsed.stream).toBe(stream)
    expect(cameraRtspUrl(parsed)).toBe(expected)
  })

  it.each([
    'rtsp://camera.example.com:554/custom/path',
    'rtsp://192.168.1.64:554/Streaming/Channels/103',
    'rtsp://192.168.1.64:554/cam/realmonitor?subtype=0&channel=1',
  ])('preserves non-preset addresses as custom without rewriting: %s', (url) => {
    const parsed = cameraAddressFromUrl(url)
    expect(parsed.brand).toBe('custom')
    expect(cameraRtspUrl(parsed)).toBe(url)
  })
})
