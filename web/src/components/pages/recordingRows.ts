import type { CameraRecordingListItem, CameraRecordingSegment } from '../../types'

// recordingRows：处理与recording Rows相关的输入并更新或返回调用方所需状态。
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
