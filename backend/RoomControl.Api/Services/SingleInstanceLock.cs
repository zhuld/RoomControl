using Microsoft.Data.Sqlite;

namespace RoomControl.Api.Services;

/// <summary>
/// 通过数据库文件旁的独占锁文件限制同一数据库只有一个进程。
/// 句柄由操作系统在进程退出时释放，崩溃后无需人工清理。
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    /// <summary>保存所属实例的stream状态。</summary>
    private readonly FileStream? _stream;

    /// <summary>执行Single Instance Lock的具体处理。</summary>
    private SingleInstanceLock(FileStream? stream) => _stream = stream;

    /// <summary>执行Acquire的具体处理。</summary>
    public static SingleInstanceLock Acquire(IConfiguration configuration)
    {
        if (!configuration.GetValue("SingleInstance:Enabled", true))
        {
            return new SingleInstanceLock(null);
        }

        // connectionString：保存connection String值。
        var connectionString = configuration.GetConnectionString("RoomControl");
        return AcquireDatabase(connectionString);
    }

    public static SingleInstanceLock AcquireDatabase(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new SingleInstanceLock(null);
        }

        // dataSource：保存data Source值。
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return new SingleInstanceLock(null);
        }

        // databasePath：database Path文件或目录路径。
        var databasePath = Path.GetFullPath(dataSource);
        // lockPath：lock Path文件或目录路径。
        var lockPath = databasePath + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        try
        {
            // stream：新创建的 流式读取或写入的资源。
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return new SingleInstanceLock(stream);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"另一个 RoomControl 实例正在使用数据库 {databasePath}。请先停止已有实例，或为本次部署配置独立数据库。",
                exception);
        }
    }

    /// <summary>释放Dispose。</summary>
    public void Dispose() => _stream?.Dispose();
}
