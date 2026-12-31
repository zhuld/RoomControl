using Microsoft.Data.Sqlite;

namespace RoomControl.Api.Services;

/// <summary>
/// 通过数据库文件旁的独占锁文件限制同一数据库只有一个进程。
/// 句柄由操作系统在进程退出时释放，崩溃后无需人工清理。
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    /// <summary>独占锁文件句柄；为空表示未启用加锁或使用了内存数据库。</summary>
    private readonly FileStream? _stream;

    /// <summary>私有构造函数，仅由获取锁的工厂方法调用。</summary>
    /// <param name="stream">独占锁文件句柄，可为空表示无锁模式。</param>
    private SingleInstanceLock(FileStream? stream) => _stream = stream;

    /// <summary>按配置获取数据库单实例锁；SingleInstance:Enabled 为 false 时跳过加锁。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>表示本次进程持有锁的实例，需在进程退出时释放。</returns>
    public static SingleInstanceLock Acquire(IConfiguration configuration)
    {
        // 显式关闭单实例限制（如多实例部署或测试）时不创建锁文件。
        if (!configuration.GetValue("SingleInstance:Enabled", true))
        {
            return new SingleInstanceLock(null);
        }

        // 从主数据库连接串解析 SQLite 文件路径。
        var connectionString = configuration.GetConnectionString("RoomControl");
        return AcquireDatabase(connectionString);
    }

    /// <summary>根据 SQLite 连接串获取数据库文件旁的独占锁；空连接串或内存库跳过加锁。</summary>
    /// <param name="connectionString">SQLite 连接字符串。</param>
    /// <returns>表示本次进程持有锁的实例。</returns>
    /// <exception cref="InvalidOperationException">锁文件已被另一个进程独占时抛出。</exception>
    public static SingleInstanceLock AcquireDatabase(string? connectionString)
    {
        // 未配置连接串时无法确定数据库文件位置，交由其他启动校验处理。
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new SingleInstanceLock(null);
        }

        // 仅持久化文件数据库需要跨进程单实例锁；内存库无法共享。
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return new SingleInstanceLock(null);
        }

        // 锁文件固定放在数据库同目录，命名为 <数据库文件名>.lock。
        var databasePath = Path.GetFullPath(dataSource);
        // 锁文件路径与数据库文件一一对应。
        var lockPath = databasePath + ".lock";
        // 确保数据库所在目录存在后再创建锁文件。
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        try
        {
            // FileShare.None 保证跨进程独占；DeleteOnClose 在句柄释放后清理锁文件，崩溃时由操作系统释放句柄。
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return new SingleInstanceLock(stream);
        }
        // 文件已被另一实例独占时转换为可直接处理的启动错误。
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"另一个 RoomControl 实例正在使用数据库 {databasePath}。请先停止已有实例，或为本次部署配置独立数据库。",
                exception);
        }
    }

    /// <summary>释放独占锁句柄，允许其他实例随后启动。</summary>
    public void Dispose() => _stream?.Dispose();
}
