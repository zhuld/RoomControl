using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>扫描录像会话目录中的 MP4 片段，登记新片段并同步文件大小。</summary>
internal sealed class RecordingSegmentScanner(ILogger logger)
{
    /// <summary>扫描会话目录下的 MP4 片段：登记新片段、同步文件大小变化，并返回会话总字节数。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="recording">所属录像会话。</param>
    /// <param name="sessionDirectory">会话目录完整路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>会话目录下所有 MP4 文件的总大小；目录缺失时为 0。</returns>
    /// <remarks>片段开始时间从文件名中的时间戳解析，解析失败时退回会话开始时间。</remarks>
    public async Task<long> ScanSegmentsAsync(
        MediaDbContext db,
        CameraRecording recording,
        string sessionDirectory,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(sessionDirectory))
        {
            logger.LogWarning(
                "Camera recording directory is missing. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                recording.RoomId, recording.Id);
            return 0;
        }
        var existingSegments = await db.CameraRecordingSegments
            .AsNoTracking()
            .Where(item => item.RecordingId == recording.Id)
            .ToListAsync(cancellationToken);
        // 只有新增片段或文件大小变化时才需要写库。
        var changed = false;
        var totalSize = 0L;
        var scannedSegments = new List<CameraRecordingSegment>();
        foreach (var file in Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories)
                     .Where(file => string.Equals(Path.GetExtension(file), ".mp4", StringComparison.OrdinalIgnoreCase)))
        {
            // 数据库统一保存以 / 分隔的相对路径，保证跨平台一致。
            var relative = Path.GetRelativePath(sessionDirectory, file).Replace('\\', '/');
            var info = new FileInfo(file);
            totalSize += info.Length;
            var existing = existingSegments.FirstOrDefault(item =>
                string.Equals(item.FileName, relative, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (existing.SizeBytes != info.Length)
                {
                    // 片段仍在写入时大小会增长，直接按主键更新大小字段，避免加载整个实体。
                    await db.CameraRecordingSegments
                        .Where(item => item.Id == existing.Id)
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(item => item.SizeBytes, info.Length),
                            cancellationToken);
                    changed = true;
                }
                existing.SizeBytes = info.Length;
                scannedSegments.Add(existing);
            }
            else
            {
                var start = RecordingSegmentTiming.ReadStart(relative, TimeZoneInfo.Local);
                if (!start.HasValue)
                    logger.LogWarning("无法从录像文件名确定片段开始时间，使用录像会话开始时间：{FileName}", relative);
                var segment = new CameraRecordingSegment
                {
                    RecordingId = recording.Id,
                    FileName = relative,
                    SizeBytes = info.Length,
                    StartedAtUtc = start ?? recording.StartedAtUtc,
                    EndedAtUtc = start.HasValue ? RecordingSegmentTiming.ReadEnd(file, start.Value, logger) : null
                };
                db.CameraRecordingSegments.Add(segment);
                scannedSegments.Add(segment);
                changed = true;
            }
        }
        if (changed)
            await db.SaveChangesAsync(cancellationToken);
        LogSegmentDiagnostics(logger, recording, scannedSegments);
        return totalSize;
    }

    /// <summary>输出片段时序诊断日志，并按文件名时间与估算结束时间检测可能的录像空档。</summary>
    /// <param name="logger">日志记录器。</param>
    /// <param name="recording">录像会话。</param>
    /// <param name="segments">待诊断的片段集合。</param>
    public static void LogSegmentDiagnostics(
        ILogger logger,
        CameraRecording recording,
        IEnumerable<CameraRecordingSegment> segments)
    {
        // 按文件名解析出的开始时间排序，文件名无法解析的片段排在最前。
        var ordered = segments
            .Select(segment => (Segment: segment, Start: RecordingSegmentTiming.ReadStart(segment.FileName, TimeZoneInfo.Local)))
            .OrderBy(item => item.Start)
            .ToArray();
        if (ordered.Length == 0)
            logger.LogWarning("Camera recording has no MP4 segments. RoomId: {RoomId}, RecordingId: {RecordingId}.",
                recording.RoomId, recording.Id);

        // coveredThrough 表示已覆盖时间段的最后一段；只有能估算结束时间的片段才参与空档判断。
        CameraRecordingSegment? coveredThrough = null;
        foreach (var (segment, start) in ordered)
        {
            // 仅当片段开始时间确实来自文件名时才信任其结束时间，否则无法估算覆盖范围。
            var end = start.HasValue && segment.StartedAtUtc == start.Value ? segment.EndedAtUtc : null;
            logger.LogInformation(
                "Camera recording segment. RoomId: {RoomId}, RecordingId: {RecordingId}, FileName: {FileName}, StartUtc: {StartUtc}, EstimatedEndUtc: {EstimatedEndUtc}, SizeBytes: {SizeBytes}.",
                recording.RoomId, recording.Id, segment.FileName, start, end, segment.SizeBytes);
            if (start.HasValue && coveredThrough?.EndedAtUtc is { } previousEnd &&
                start.Value - previousEnd > TimeSpan.FromSeconds(1))
            {
                logger.LogWarning(
                    "Possible camera recording gap based on file timestamps and MP4 duration. RoomId: {RoomId}, RecordingId: {RecordingId}, PreviousFileName: {PreviousFileName}, NextFileName: {NextFileName}, EstimatedGapStartUtc: {EstimatedGapStartUtc}, NextStartUtc: {NextStartUtc}, GapSeconds: {GapSeconds}.",
                    recording.RoomId, recording.Id, coveredThrough.FileName, segment.FileName, previousEnd, start.Value,
                    (start.Value - previousEnd).TotalSeconds);
            }
            if (!end.HasValue)
                coveredThrough = null;
            else if (coveredThrough?.EndedAtUtc is not { } coveredEnd || end.Value > coveredEnd)
                coveredThrough = segment;
        }
    }
}
