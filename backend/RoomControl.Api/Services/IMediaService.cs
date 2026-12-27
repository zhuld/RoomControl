using RoomControl.Api.Contracts;

namespace RoomControl.Api.Services;

public sealed record TrashAuditInfo(string Building, string Floor, string RoomName, string FileName);
public sealed record MediaDownload(Stream Content, string FileName);

public interface IMediaService
{
    Task<IReadOnlyList<CameraRecordingListItemResponse>> ListAsync(
        string? building,
        string? floor,
        Guid? roomId,
        DateTimeOffset? startUtc,
        DateTimeOffset? endUtc,
        RecordingAccess access,
        CancellationToken cancellationToken);
    Task<CameraRecordingStatusResponse> GetStatusAsync(Guid roomId, CancellationToken cancellationToken);
    Task<CameraRecordingStatusResponse> StartAsync(
        Guid roomId, string actor, Guid ownerUserId, CancellationToken cancellationToken);
    Task<CameraRecordingStatusResponse> StopAsync(Guid roomId, CancellationToken cancellationToken);
    Task<int> ReconcileAsync(CancellationToken cancellationToken);
    Task DeleteAsync(
        Guid roomId, Guid recordingId, bool onlyIfEmpty, Guid deletedByUserId, CancellationToken cancellationToken);
    Task<bool> DeleteSegmentAsync(
        Guid roomId, Guid recordingId, Guid segmentId, RecordingAccess access, CancellationToken cancellationToken);
    Task TrashRoomsAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken);
    Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken);
    Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken);
    Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken);
    Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken);
    Task<MediaDownload> OpenTrashDownloadAsync(
        Guid id, CancellationToken cancellationToken);
    Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken);
    Task ClearTrashAsync(CancellationToken cancellationToken);
    Task PurgeExpiredTrashAsync(CancellationToken cancellationToken);
    Task<MediaDownload> OpenDownloadAsync(
        Guid roomId, Guid recordingId, Guid segmentId, bool preview, CancellationToken cancellationToken);
    Task<IReadOnlyList<Guid>> GetRecordingRoomIdsAsync(CancellationToken cancellationToken);
    Task<TrashAuditInfo?> GetTrashAuditInfoAsync(Guid id, CancellationToken cancellationToken);
}
