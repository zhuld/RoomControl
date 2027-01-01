using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using RoomControl.Api.Contracts;

namespace RoomControl.Api.Services;

/// <summary>媒体宿主不可用、请求超时或返回非预期响应时抛出的异常；命令可能已执行，结果需刷新核对。</summary>
public sealed class MediaUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>通过内部 HTTP 命令接口调用独立媒体宿主，实现录像、回收站与备份操作。</summary>
/// <remarks>
/// 控制命令统一 POST <c>internal/media/v1/command</c>，请求体为 <see cref="MediaHostCommand"/>（Web JSON 命名策略）；
/// 文件下载先调用 <c>&lt;operation&gt;-info</c> 获取元信息，再 GET <c>internal/media/v1/file/{operation}/{segmentId}</c> 并用 Range 按需读取；
/// 备份走 GET <c>internal/media/v1/backup</c>。
/// 非成功响应按状态码映射：400 → <see cref="ArgumentException"/>，404 → <see cref="KeyNotFoundException"/>，
/// 409 → <see cref="ConflictException"/>，其他（含 5xx/503）→ <see cref="MediaUnavailableException"/>。
/// 启停、删除、回收站变更等独占操作通过 <see cref="MediaOperationCoordinator"/> 串行化，避免媒体宿主并发修改。
/// </remarks>
public sealed class RemoteMediaService(HttpClient client, MediaOperationCoordinator coordinator) : IMediaService, IMediaBackupSource
{
    // 内部命令协议使用 Web 默认命名策略（camelCase），与媒体宿主序列化保持一致。
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>查询指定建筑、楼层、教室和时间范围内的录像列表。</summary>
    /// <param name="building">建筑名称筛选，可选。</param>
    /// <param name="floor">楼层名称筛选，可选。</param>
    /// <param name="roomId">教室 ID 筛选，可选。</param>
    /// <param name="startUtc">开始时间（UTC）筛选，可选。</param>
    /// <param name="endUtc">结束时间（UTC）筛选，可选。</param>
    /// <param name="access">当前用户的访问范围与管理员标记，由媒体宿主执行权限过滤。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>符合条件的录像列表。</returns>
    public Task<IReadOnlyList<CameraRecordingListItemResponse>> ListAsync(
        string? building, string? floor, Guid? roomId, DateTimeOffset? startUtc, DateTimeOffset? endUtc,
        RecordingAccess access, CancellationToken cancellationToken) =>
        ListCoreAsync(new("list", RoomId: roomId, UserId: access.UserId, Building: building,
            Floor: floor, StartUtc: startUtc, EndUtc: endUtc, IsAdmin: access.IsAdmin), cancellationToken);

    /// <summary>发送列表命令并将 JSON 数组转换为只读列表。</summary>
    private async Task<IReadOnlyList<CameraRecordingListItemResponse>> ListCoreAsync(
        MediaHostCommand command, CancellationToken cancellationToken) =>
        await CallAsync<CameraRecordingListItemResponse[]>(command, cancellationToken);

    /// <summary>查询指定教室当前录制状态。</summary>
    /// <param name="roomId">教室 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>录像状态响应。</returns>
    public Task<CameraRecordingStatusResponse> GetStatusAsync(Guid roomId, CancellationToken cancellationToken) =>
        CallAsync<CameraRecordingStatusResponse>(new("status", RoomId: roomId), cancellationToken);

    /// <summary>启动指定教室录制，并在协调器保护下独占执行。</summary>
    /// <param name="roomId">教室 ID。</param>
    /// <param name="actor">操作人显示名，用于媒体宿主审计。</param>
    /// <param name="ownerUserId">发起录制的用户 ID。</param>
    /// <param name="relayToken">服务端签发的录像中转读取令牌。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="cameraId">指定录制源摄像头；为空时使用传统单摄像头配置。</param>
    /// <returns>更新后的录像状态。</returns>
    public Task<CameraRecordingStatusResponse> StartAsync(
        Guid roomId, string actor, Guid ownerUserId, string relayToken, CancellationToken cancellationToken,
        Guid? cameraId = null) =>
        coordinator.RunExclusiveAsync(
            () => CallAsync<CameraRecordingStatusResponse>(
                new("start", RoomId: roomId, UserId: ownerUserId, Actor: actor, RelayToken: relayToken,
                    CameraId: cameraId),
                cancellationToken),
            cancellationToken);

    /// <summary>停止指定教室录制，并在协调器保护下独占执行。</summary>
    /// <param name="roomId">教室 ID。</param>
    /// <param name="access">当前用户访问范围与管理员标记，非管理员只能停止自己发起的录像。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>更新后的录像状态；无权限停止他人录像时返回 null。</returns>
    public Task<CameraRecordingStatusResponse?> StopAsync(
        Guid roomId, RecordingAccess access, CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(
            () => CallAsync<CameraRecordingStatusResponse?>(
                new("stop", RoomId: roomId, UserId: access.UserId, IsAdmin: access.IsAdmin),
                cancellationToken),
            cancellationToken);

    /// <summary>让媒体宿主对账录像状态，返回处理的录像数量。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>媒体宿主对账处理的录像数。</returns>
    public Task<int> ReconcileAsync(CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(() => CallAsync<int>(new("reconcile"), cancellationToken), cancellationToken);

    /// <summary>删除指定录像，可选仅在没有任何分段时删除。</summary>
    /// <param name="roomId">教室 ID。</param>
    /// <param name="recordingId">录像 ID。</param>
    /// <param name="onlyIfEmpty">为 true 时仅在录像下没有分段时删除。</param>
    /// <param name="deletedByUserId">执行删除的用户 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DeleteAsync(
        Guid roomId, Guid recordingId, bool onlyIfEmpty, Guid deletedByUserId, CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("delete-recording", RoomId: roomId,
            RecordingId: recordingId, UserId: deletedByUserId, OnlyIfEmpty: onlyIfEmpty), cancellationToken),
            cancellationToken);

    /// <summary>删除录像中的单个分段，返回是否实际删除。</summary>
    /// <param name="roomId">教室 ID。</param>
    /// <param name="recordingId">录像 ID。</param>
    /// <param name="segmentId">分段 ID。</param>
    /// <param name="access">当前用户访问范围与管理员标记。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>分段被删除时返回 true。</returns>
    public Task<bool> DeleteSegmentAsync(
        Guid roomId, Guid recordingId, Guid segmentId, RecordingAccess access, CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("delete-segment", RoomId: roomId,
            RecordingId: recordingId, SegmentId: segmentId, UserId: access.UserId, IsAdmin: access.IsAdmin),
            cancellationToken), cancellationToken);

    /// <summary>将指定教室的全部录像移入回收站。</summary>
    /// <param name="roomIds">教室 ID 集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task TrashRoomsAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken) =>
        await CallAsync<bool>(new("trash-rooms", RoomIds: roomIds.ToArray()), cancellationToken);

    /// <summary>读取回收站录像保留天数。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>当前保留天数。</returns>
    public Task<int> GetTrashRetentionDaysAsync(CancellationToken cancellationToken) =>
        CallAsync<int>(new("get-retention"), cancellationToken);

    /// <summary>设置回收站录像保留天数。</summary>
    /// <param name="days">保留天数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SetTrashRetentionDaysAsync(int days, CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(
            () => CallAsync<bool>(new("set-retention", Days: days), cancellationToken), cancellationToken);

    /// <summary>列出当前用户可见的回收站分段。</summary>
    /// <param name="access">当前用户访问范围与管理员标记。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>回收站分段列表。</returns>
    public async Task<IReadOnlyList<TrashedRecordingSegmentResponse>> ListTrashAsync(
        RecordingAccess access, CancellationToken cancellationToken) =>
        await CallAsync<TrashedRecordingSegmentResponse[]>(
            new("list-trash", UserId: access.UserId, IsAdmin: access.IsAdmin), cancellationToken);

    /// <summary>从回收站还原指定分段，返回是否成功。</summary>
    /// <param name="id">回收站分段 ID。</param>
    /// <param name="access">当前用户访问范围与管理员标记。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>还原成功时返回 true。</returns>
    public Task<bool> RestoreTrashAsync(Guid id, RecordingAccess access, CancellationToken cancellationToken) =>
        coordinator.RunExclusiveAsync(() => CallAsync<bool>(
            new("restore-trash", SegmentId: id, UserId: access.UserId, IsAdmin: access.IsAdmin), cancellationToken),
            cancellationToken);

    /// <summary>打开回收站分段的下载流。</summary>
    /// <param name="id">回收站分段 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>支持按需 Range 读取的下载流与文件名。</returns>
    public Task<MediaDownload> OpenTrashDownloadAsync(Guid id, CancellationToken cancellationToken) =>
        OpenFileAsync(new("trash-file", SegmentId: id), cancellationToken);

    /// <summary>永久删除回收站中的指定分段。</summary>
    /// <param name="id">回收站分段 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task DeleteTrashAsync(Guid id, CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(
            () => CallAsync<bool>(new("delete-trash", SegmentId: id), cancellationToken), cancellationToken);

    /// <summary>清空回收站。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ClearTrashAsync(CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("clear-trash"), cancellationToken), cancellationToken);

    /// <summary>清理回收站中已超过保留期的分段。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task PurgeExpiredTrashAsync(CancellationToken cancellationToken) =>
        await coordinator.RunExclusiveAsync(() => CallAsync<bool>(new("purge-trash"), cancellationToken), cancellationToken);

    /// <summary>打开录像或预览文件的下载流。</summary>
    /// <param name="roomId">教室 ID。</param>
    /// <param name="recordingId">录像 ID。</param>
    /// <param name="segmentId">分段 ID。</param>
    /// <param name="preview">为 true 时请求带虚拟索引的预览流，否则请求原始录像流。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>支持按需 Range 读取的下载流与文件名。</returns>
    public Task<MediaDownload> OpenDownloadAsync(
        Guid roomId, Guid recordingId, Guid segmentId, bool preview, CancellationToken cancellationToken) =>
        OpenFileAsync(new(preview ? "preview-file" : "recording-file",
            RoomId: roomId, RecordingId: recordingId, SegmentId: segmentId), cancellationToken);

    /// <summary>获取存在录像记录的教室 ID 列表。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>教室 ID 列表。</returns>
    public async Task<IReadOnlyList<Guid>> GetRecordingRoomIdsAsync(CancellationToken cancellationToken) =>
        await CallAsync<Guid[]>(new("recording-rooms"), cancellationToken);

    /// <summary>查询回收站分段对应的审计信息；分段不存在时返回 null。</summary>
    /// <param name="id">回收站分段 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>审计信息；不存在时为 null。</returns>
    public async Task<TrashAuditInfo?> GetTrashAuditInfoAsync(Guid id, CancellationToken cancellationToken)
    {
        using var response = await SendAsync("internal/media/v1/command",
            new("trash-audit", SegmentId: id), cancellationToken);
        // 204 表示该回收站记录不存在，返回 null；其他状态走统一错误映射。
        if (response.StatusCode == HttpStatusCode.NoContent)
            return null;
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<TrashAuditInfo>(JsonOptions, cancellationToken)
            ?? throw new MediaUnavailableException("媒体服务返回空的审计信息。");
    }

    /// <summary>下载媒体宿主数据库快照并写入目标文件；写入失败时清理半成品。</summary>
    /// <param name="destination">目标文件路径，必须尚不存在（使用 CreateNew）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SaveSnapshotAsync(string destination, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "internal/media/v1/backup");
        HttpResponseMessage response;
        try
        {
            // 备份接口返回流式 SQLite 快照（octet-stream），以 ResponseHeadersRead 避免整包缓冲到内存。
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
            // CreateNew 避免覆盖已有文件；仅当目标已创建时才在失败路径删除半成品。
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

    /// <summary>先查询文件元信息（*-info），再返回按需 Range 读取的远程文件流。</summary>
    private async Task<MediaDownload> OpenFileAsync(MediaHostCommand command, CancellationToken cancellationToken)
    {
        // 文件操作统一先发送 <operation>-info 获取文件名与长度，实际内容在读取时按需拉取。
        var info = await CallAsync<MediaHostFileInfo>(command with { Operation = command.Operation + "-info" },
            cancellationToken);
        // 长度或文件名为空说明宿主响应不可信，避免构造出无效流。
        if (info.Length < 0 || string.IsNullOrEmpty(info.FileName))
            throw new MediaUnavailableException("媒体服务返回无效的录像文件信息。");
        // 返回惰性流，客户端拖动或分段读取时才向媒体宿主发起 Range 请求。
        return new MediaDownload(new MediaHostRangeStream(client, command, info.Length), info.FileName);
    }

    /// <summary>发送命令、校验状态并将 JSON 响应反序列化为指定类型。</summary>
    private async Task<T> CallAsync<T>(MediaHostCommand command, CancellationToken cancellationToken)
    {
        using var response = await SendAsync("internal/media/v1/command", command, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new MediaUnavailableException("媒体服务返回空响应。");
    }

    /// <summary>向内部媒体接口 POST 命令；将网络失败与客户端超时转换为可识别的媒体异常。</summary>
    private async Task<HttpResponseMessage> SendAsync(
        string path, MediaHostCommand command, CancellationToken cancellationToken)
    {
        try
        {
            // 内部请求由 HttpClient 管道附加 HMAC 签名；超时或断网时命令结果可能未知。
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

    /// <summary>校验媒体宿主响应；失败时解析 JSON 错误消息并按状态码映射为领域异常。</summary>
    /// <param name="response">媒体宿主响应。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>响应成功时完成的任务。</returns>
    /// <exception cref="KeyNotFoundException">404：目标录像、分段或文件不存在。</exception>
    /// <exception cref="ArgumentException">400：请求参数或操作不合法。</exception>
    /// <exception cref="ConflictException">409：与当前录制/回收站状态冲突。</exception>
    /// <exception cref="MediaUnavailableException">其他错误状态（含 5xx/503）。</exception>
    internal static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        var message = $"媒体服务请求失败（HTTP {(int)response.StatusCode}）。";
        // 仅当响应声称为 JSON 时尝试读取 MediaHostError，否则保留含状态码的通用消息。
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var error = await response.Content.ReadFromJsonAsync<MediaHostError>(JsonOptions, cancellationToken);
            if (!string.IsNullOrWhiteSpace(error?.Message))
                message = error.Message;
        }
        // 状态码映射为调用方可区分的异常类型，其余（含 5xx/503）统一视为媒体服务不可用。
        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => new KeyNotFoundException(message),
            HttpStatusCode.BadRequest => new ArgumentException(message),
            HttpStatusCode.Conflict => new ConflictException(message),
            _ => new MediaUnavailableException(message)
        };
    }

    /// <summary>将远程媒体文件包装为只读流，按读取位置逐段发送 HTTP Range 请求。</summary>
    /// <remarks>每次读取都校验 206 状态、Content-Range 与总长度，检测文件在传输期间被替换或截断。</remarks>
    private sealed class MediaHostRangeStream(HttpClient client, MediaHostCommand command, long length) : Stream
    {
        private long _position;
        private bool _disposed;
        /// <summary>流未释放时可读。</summary>
        public override bool CanRead => !_disposed;
        /// <summary>流未释放时支持定位。</summary>
        public override bool CanSeek => !_disposed;
        /// <summary>只读流。</summary>
        public override bool CanWrite => false;
        /// <summary>由文件元信息确定的文件总长度。</summary>
        public override long Length => length;
        /// <summary>当前读取位置，必须为非负值。</summary>
        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        /// <summary>同步读取，内部阻塞等待异步 Range 请求完成。</summary>
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        /// <summary>按当前 Position 发起 Range 请求并读满请求区间，校验响应范围与完整性。</summary>
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // 释放后拒绝读取。
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 空缓冲区或到达文件末尾直接返回 0，不发起 HTTP 请求。
            if (buffer.IsEmpty || _position >= length)
                return 0;
            var count = (int)Math.Min(buffer.Length, length - _position);
            // 文件路径携带操作类型与分段 ID；录像/预览还需附加教室与录像 ID 做归属校验。
            var path = $"internal/media/v1/file/{command.Operation}/{command.SegmentId}";
            if (command.RoomId.HasValue && command.RecordingId.HasValue)
                path += $"?roomId={command.RoomId.Value}&recordingId={command.RecordingId.Value}";
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            // 使用闭区间 Range: bytes=start-end。
            request.Headers.Range = new RangeHeaderValue(_position, _position + count - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            // 强校验 206 与 Content-Range，检测媒体文件在传输期间被截断或替换。
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != _position ||
                range.To != _position + count - 1 || range.Length != length)
                throw new MediaUnavailableException("媒体文件在传输期间发生变化或范围响应无效。");
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            // 确保一次 Read 填满请求区间（或抛错），避免上层拿到短读后误判 EOF。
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

        /// <summary>按指定起点更新读取位置；不触发网络请求。</summary>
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

        /// <summary>标记流已释放；每次 Range 响应均独立释放，不持有长连接。</summary>
        protected override void Dispose(bool disposing) { _disposed = true; base.Dispose(disposing); }
        /// <summary>只读流不支持刷新。</summary>
        public override void Flush() => throw new NotSupportedException();
        /// <summary>只读流不支持修改长度。</summary>
        public override void SetLength(long value) => throw new NotSupportedException();
        /// <summary>只读流不支持写入。</summary>
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
