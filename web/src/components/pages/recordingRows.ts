import type { CameraRecordingListItem, CameraRecordingSegment } from '../../types'

export function recordingRows(items: CameraRecordingListItem[]) {
  return items.flatMap<{ item: CameraRecordingListItem; segment: CameraRecordingSegment | null }>((item) =>
    item.recording.segments.length
      ? item.recording.segments.map((segment) => ({ item, segment }))
      : [{ item, segment: null }],
  )
}
