import type { CameraRecordingListItem, CameraRecordingSegment } from '../../types'

// 将录像列表展开为按分段展示的表格行，并按分段（无分段时按录像）开始时间倒序排列。
// 正在录制但尚无分段的录像保留一个占位行；已结束且没有分段的录像不产生行。
export function recordingRows(items: CameraRecordingListItem[]) {
  return items.flatMap<{ item: CameraRecordingListItem; segment: CameraRecordingSegment | null }>((item) =>
    item.recording.segments.length
      ? item.recording.segments.map((segment) => ({ item, segment }))
      : item.recording.status === 'Recording' ? [{ item, segment: null }] : [],
  ).sort((a, b) =>
    Date.parse(b.segment?.startedAtUtc ?? b.item.recording.startedAtUtc) -
    Date.parse(a.segment?.startedAtUtc ?? a.item.recording.startedAtUtc),
  )
}
