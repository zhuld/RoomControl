namespace RoomControl.Api.Services;

public interface IMediaBackupSource
{
    Task SaveSnapshotAsync(string destination, CancellationToken cancellationToken);
}
