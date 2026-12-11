using Microsoft.Data.Sqlite;

namespace RoomControl.Api.Services;

/// <summary>
/// 通过数据库文件旁的独占锁文件限制同一数据库只有一个进程。
/// 句柄由操作系统在进程退出时释放，崩溃后无需人工清理。
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly FileStream? _stream;

    private SingleInstanceLock(FileStream? stream) => _stream = stream;

    public static SingleInstanceLock Acquire(IConfiguration configuration)
    {
        if (!configuration.GetValue("SingleInstance:Enabled", true))
        {
            return new SingleInstanceLock(null);
        }

        var connectionString = configuration.GetConnectionString("RoomControl");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new SingleInstanceLock(null);
        }

        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return new SingleInstanceLock(null);
        }

        var databasePath = Path.GetFullPath(dataSource);
        var lockPath = databasePath + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        try
        {
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return new SingleInstanceLock(stream);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"另一个 RoomControl 实例正在使用数据库 {databasePath}。请先停止已有实例，或为本次部署配置独立数据库。",
                exception);
        }
    }

    public void Dispose() => _stream?.Dispose();
}
