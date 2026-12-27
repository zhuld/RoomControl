using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using RoomControl.Api.Contracts;

namespace RoomControl.Api.Services;

public sealed class MediaUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class RemoteMediaService(HttpClient client, MediaOperationCoordinator coordinator) : IMediaService, IMediaBackupSource
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<CameraRecordingListItemResponse>> ListAsync(
        string? building, string? floor, Guid? roomId, DateTimeOffset? startUtc, DateTimeOffset? endUtc,
        RecordingAccess access, CancellationToken cancellationToken) =>
        ListCoreAsync(new("list", RoomId: roomId, UserId: access.UserId, Building: building,
            Floor: floor, StartUtc: startUtc, EndUtc: endUtc, IsAdmin: access.IsAdmin), cancellationToken);

    private async Task<IReadOnlyList<CameraRecordingListItemResponse>> ListCoreAsync(
        MediaHostCommand command, CancellationToken cancellationToken) =>
        await CallAsync<CameraRecordingListItemResponse[]>(command, cancellationToken);

    public Task<CameraRecordingStatusResponse> GetStatusAsync(Guid roomId, CancellationToken cancellationToken) =>
        CallAsync<CameraRecordingStatusResponse>(new("status", RoomId: roomId), cancellationToken);

    public Task<CameraRecordingStatusResponse> StartAsync(
        Guid roomId, string actor, Guid ownerUserId, CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(
            () => CallAsync<CameraRecordingStatusResponse>(
                new("start", RoomId: roomId, UserId: ownerUserId, Actor: actor), cancellationToken),
            cancellationToken);

    public Task<CameraRecordingStatusResponse> StopAsync(Guid roomId, CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(
            () => CallAsync<CameraRecordingStatusResponse>(new("stop", RoomId: roomId), cancellationToken),
            cancellationToken);

    public Task<int> ReconcileAsync(CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(() => CallAsync<int>(new("reconcile"), cancellationToken), cancellationToken);

    public async Task DeleteAsync(
        Guid roomId, Guid recordingId, bool onlyIfEmpty, Guid deletedByUserId, CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("delete-recording", RoomId: roomId,
            RecordingId: recordingId, UserId: deletedByUserId, OnlyIfEmpty: onlyIfEmpty), cancellationToken),
            cancellationToken);

    public Task<bool> DeleteSegmentAsync(
        Guid roomId, Guid recordingId, Guid segmentId, RecordingAccess access, CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("delete-segment", RoomId: roomId,
            RecordingId: recordingId, SegmentId: segmentId, UserId: access.UserId, IsAdmin: access.IsAdmin),
            cancellationToken), cancellationToken);

    public async Task TrashRoomsAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken) =>
        await CallAsync<bool>(new("trash-rooms", RoomIds: roomIds.ToArray()), cancellationToken);

    public Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken) =>
        CallAsync<int>(new("get-retention"), cancellationToken);

    public async Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(
            () => CallAsync<bool>(new("set-retention", Days: days), cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken) =>
        await CallAsync<TrashedRecordingSegmentResponse[]>(
            new("list-trash", UserId: access.UserId, IsAdmin: access.IsAdmin), cancellationToken);

    public Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(() => CallAsync<bool>(
            new("restore-trash", SegmentId: id, UserId: access.UserId, IsAdmin: access.IsAdmin), cancellationToken),
            cancellationToken);

    public Task<MediaDownload> OpenTrashDownloadAsync(Guid id, CancellationToken cancellationToken) =>
        OpenFileAsync(new("trash-file", SegmentId: id), cancellationToken);

    public async Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(
            () => CallAsync<bool>(new("delete-trash", SegmentId: id), cancellationToken), cancellationToken);

    public async Task ClearTrashAsync(CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("clear-trash"), cancellationToken), cancellationToken);

    public async Task PurgeExpiredTrashAsync(CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("purge-trash"), cancellationToken), cancellationToken);

    public Task<MediaDownload> OpenDownloadAsync(
        Guid roomId, Guid recordingId, Guid segmentId, bool preview, CancellationToken cancellationToken) =>
        OpenFileAsync(new(preview ? "preview-file" : "recording-file",
            RoomId: roomId, RecordingId: recordingId, SegmentId: segmentId), cancellationToken);

    public async Task<IReadOnlyList<Guid>> GetRecordingRoomIdsAsync(CancellationToken cancellationToken) =>
        await CallAsync<Guid[]>(new("recording-rooms"), cancellationToken);

    public async Task<TrashAuditInfo?> GetTrashAuditInfoAsync(Guid id, CancellationToken cancellationToken)
    {
        using var response = await SendAsync("internal/media/v1/command",
            new("trash-audit", SegmentId: id), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return null;
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<TrashAuditInfo>(JsonOptions, cancellationToken)
            ?? throw new MediaUnavailableException("媒体服务返回空的审计信息。");
    }

    public async Task SaveSnapshotAsync(string destination, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "internal/media/v1/backup");
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new MediaUnavailableException("媒体服务不可用，无法备份媒体数据库。", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaUnavailableException("媒体数据库备份请求超时。", exception);
        }
        using var ownedResponse = response;
        await EnsureSuccessAsync(response, cancellationToken);
        var created = false;
        try
        {
            await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous);
            created = true;
            await response.Content.CopyToAsync(target, cancellationToken);
        }
        catch
        {
            if (created)
                File.Delete(destination);
            throw;
        }
    }

    private async Task<MediaDownload> OpenFileAsync(MediaHostCommand command, CancellationToken cancellationToken)
    {
        var info = await CallAsync<MediaHostFileInfo>(command with { Operation = command.Operation + "-info" },
            cancellationToken);
        if (info.Length < 0 || string.IsNullOrEmpty(info.FileName))
            throw new MediaUnavailableException("媒体服务返回无效的录像文件信息。");
        return new MediaDownload(new MediaHostRangeStream(client, command, info.Length), info.FileName);
    }

    private async Task<T> CallAsync<T>(MediaHostCommand command, CancellationToken cancellationToken)
    {
        using var response = await SendAsync("internal/media/v1/command", command, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new MediaUnavailableException("媒体服务返回空响应。");
    }

    private async Task<HttpResponseMessage> SendAsync(
        string path, MediaHostCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return await client.PostAsJsonAsync(path, command, JsonOptions, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new MediaUnavailableException("媒体服务不可用，操作结果可能未知，请刷新后核对。", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaUnavailableException("媒体服务请求超时，操作结果可能未知，请刷新后核对。", exception);
        }
    }

    internal static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        var message = $"媒体服务请求失败（HTTP {(int)response.StatusCode}）。";
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var error = await response.Content.ReadFromJsonAsync<MediaHostError>(JsonOptions, cancellationToken);
            if (!string.IsNullOrWhiteSpace(error?.Message))
                message = error.Message;
        }
        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => new KeyNotFoundException(message),
            HttpStatusCode.BadRequest => new ArgumentException(message),
            HttpStatusCode.Conflict => new ConflictException(message),
            _ => new MediaUnavailableException(message)
        };
    }

    private sealed class MediaHostRangeStream(HttpClient client, MediaHostCommand command, long length) : Stream
    {
        private long _position;
        private bool _disposed;
        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.IsEmpty || _position >= length)
                return 0;
            var count = (int)Math.Min(buffer.Length, length - _position);
            var path = $"internal/media/v1/file/{command.Operation}/{command.SegmentId}";
            if (command.RoomId.HasValue && command.RecordingId.HasValue)
                path += $"?roomId={command.RoomId.Value}&recordingId={command.RecordingId.Value}";
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Range = new RangeHeaderValue(_position, _position + count - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != _position ||
                range.To != _position + count - 1 || range.Length != length)
                throw new MediaUnavailableException("媒体文件在传输期间发生变化或范围响应无效。");
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            var read = 0;
            while (read < count)
            {
                var part = await content.ReadAsync(buffer[read..count], cancellationToken);
                if (part == 0)
                    throw new MediaUnavailableException("媒体文件传输提前结束。");
                read += part;
            }
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(Position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return Position;
        }

        protected override void Dispose(bool disposing) { _disposed = true; base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
