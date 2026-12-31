namespace RoomControl.Api.Services;

/// <summary>媒体数据库备份来源抽象；独立媒体服务模式下由远程实现导出媒体库一致性快照。</summary>
public interface IMediaBackupSource
{
    /// <summary>将媒体数据库的一致性快照写入目标文件。</summary>
    /// <param name="destination">备份目标文件路径，通常由备份流程在临时目录中生成。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>快照完整写入后完成的任务。</returns>
    /// <remarks>实现应以新建方式写入目标文件；写入或传输失败时应清理已创建的不完整文件，避免留下损坏备份。</remarks>
    Task SaveSnapshotAsync(string destination, CancellationToken cancellationToken);
}
