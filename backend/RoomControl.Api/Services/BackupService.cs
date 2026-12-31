using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;

namespace RoomControl.Api.Services;

/// <summary>一份 SQLite 备份文件的基本信息。</summary>
public sealed record BackupInfo(string FileName, long SizeBytes, DateTimeOffset CreatedAtUtc);

/// <summary>
/// 使用 SQLite 的 <c>VACUUM INTO</c> 生成一致性快照，避免直接复制 WAL 模式下的数据库文件。
/// 默认写入数据库同级的 <c>backups</c> 目录，并按保留份数清理最旧文件。
/// </summary>
public sealed class BackupService(
    IDbContextFactory<ControlDbContext> contextFactory,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<BackupService> logger,
    IDbContextFactory<MediaDbContext>? mediaContextFactory = null,
    MediaOperationCoordinator? mediaCoordinator = null,
    IMediaBackupSource? mediaBackupSource = null)
{
    /// <summary>主数据库备份文件名前缀。</summary>
    private const string FilePrefix = "roomcontrol-";
    /// <summary>媒体数据库备份文件名前缀；列出与清理主库备份时需排除此外的前缀。</summary>
    private const string MediaFilePrefix = "roomcontrol-media-";
    /// <summary>备份文件扩展名。</summary>
    private const string FileSuffix = ".db";

    /// <summary>解析备份目录：优先使用 Backup:Directory，否则放在数据库同级目录下的 backups 子目录。</summary>
    /// <returns>备份目录的完整路径。</returns>
    /// <exception cref="ArgumentException">配置的目录不在应用目录或数据目录范围内。</exception>
    public string ResolveDirectory()
    {
        // 显式配置的目录必须通过路径安全策略校验，禁止指向上级目录或其他盘符。
        var configured = configuration["Backup:Directory"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ResolveUnderAllowedDirectory(configured.Trim(), "备份目录");
        }

        // 未配置备份目录时跟随数据库文件位置；内存库或未配置连接串时落在应用目录。
        var connectionString = configuration.GetConnectionString("RoomControl");
        var dataSource = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : new SqliteConnectionStringBuilder(connectionString).DataSource;
        var baseDirectory = string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetFullPath(dataSource))!;
        return Path.Combine(baseDirectory, "backups");
    }

    /// <summary>解析路径并限制其位于应用程序目录或数据目录内。</summary>
    /// <param name="configured">配置的路径文本。</param>
    /// <param name="label">错误信息中显示的目录用途。</param>
    /// <returns>规范化后的完整路径。</returns>
    private string ResolveUnderAllowedDirectory(string configured, string label)
    {
        var fullPath = Path.GetFullPath(configured.Trim());
        if (!LocalPathPolicy.IsAllowed(configuration, fullPath))
        {
            throw new ArgumentException(
                $"{label}必须位于应用程序目录或数据目录下，禁止指向上级或其他盘符：{configured}");
        }
        return fullPath;
    }

    /// <summary>创建主数据库一致性快照，按需备份媒体数据库，并清理超出保留份数的旧备份。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>新生成的主数据库备份文件信息。</returns>
    public async Task<BackupInfo> CreateAsync(CancellationToken cancellationToken)
    {
        var directory = ResolveDirectory();
        Directory.CreateDirectory(directory);

        // 文件名包含 UTC 时间戳便于按名称倒序识别最新备份；同秒重复时追加随机后缀避免覆盖。
        var timestamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        var fileName = $"{FilePrefix}{timestamp}{FileSuffix}";
        var path = Path.Combine(directory, fileName);
        if (File.Exists(path))
        {
            fileName = $"{FilePrefix}{timestamp}-{Guid.NewGuid():N}{FileSuffix}";
            path = Path.Combine(directory, fileName);
        }

        await CreateSnapshotAsync(contextFactory, path, cancellationToken);

        var file = new FileInfo(path);
        logger.LogInformation(
            "Database backup created: {FileName} ({SizeBytes} bytes).",
            fileName,
            file.Length);

        PruneOldBackups(directory, FilePrefix);
        await CreateMediaSnapshotIfAvailableAsync(directory, timestamp, cancellationToken);
        return new BackupInfo(fileName, file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>按文件名倒序列出备份目录中的主数据库备份文件。</summary>
    /// <returns>备份文件信息列表；目录不存在时为空。</returns>
    public IReadOnlyList<BackupInfo> List()
    {
        var directory = ResolveDirectory();
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.GetFiles(directory, $"{FilePrefix}*{FileSuffix}")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.Name, StringComparer.Ordinal)
            .Select(file => new BackupInfo(file.Name, file.Length, file.LastWriteTimeUtc))
            .ToList();
    }

    /// <summary>媒体存储已初始化时顺带生成媒体数据库快照；与录像操作通过协调器互斥，避免备份到写入中的状态。</summary>
    /// <param name="directory">备份目录。</param>
    /// <param name="timestamp">与主库备份共用的时间戳。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task CreateMediaSnapshotIfAvailableAsync(
        string directory,
        string timestamp,
        CancellationToken cancellationToken)
    {
        if (mediaContextFactory is null && mediaBackupSource is null)
            return;

        async Task<bool> CreateAsync()
        {
            // 没有专用备份源时直接检查媒体库是否可连接且已应用迁移，从未初始化的空库不生成备份。
            if (mediaBackupSource is null)
            {
                await using var media = await mediaContextFactory!.CreateDbContextAsync(cancellationToken);
                if (!await media.Database.CanConnectAsync(cancellationToken) ||
                    !await HasMigrationTableAsync(media, cancellationToken) ||
                    !await media.Migrations.AnyAsync(cancellationToken))
                    return false;
            }

            var fileName = $"{MediaFilePrefix}{timestamp}{FileSuffix}";
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path))
                path = Path.Combine(directory, $"{MediaFilePrefix}{timestamp}-{Guid.NewGuid():N}{FileSuffix}");

            if (mediaBackupSource is not null)
                await mediaBackupSource.SaveSnapshotAsync(path, cancellationToken);
            else
                await CreateSnapshotAsync(mediaContextFactory!, path, cancellationToken);
            var file = new FileInfo(path);
            logger.LogInformation(
                "Media database backup created: {FileName} ({SizeBytes} bytes).",
                file.Name,
                file.Length);
            return true;
        }

        // 媒体库快照必须在录像操作互斥锁内执行，避免与录像写入、回收站清理并发。
        var created = mediaCoordinator is null
            ? await CreateAsync()
            : await mediaCoordinator.RunExclusiveAsync(CreateAsync, cancellationToken);
        if (created)
            PruneOldBackups(directory, MediaFilePrefix);
        else
            logger.LogInformation("Media database backup skipped because media storage is not initialized.");
    }

    /// <summary>通过 <c>VACUUM INTO</c> 生成 SQLite 一致性快照，不依赖直接复制 WAL 模式数据库文件。</summary>
    /// <typeparam name="TContext">目标数据库上下文类型。</typeparam>
    /// <param name="factory">数据库上下文工厂。</param>
    /// <param name="path">快照输出文件路径；文件必须尚不存在。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private static async Task CreateSnapshotAsync<TContext>(
        IDbContextFactory<TContext> factory,
        string path,
        CancellationToken cancellationToken)
        where TContext : DbContext
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
            await connection.OpenAsync(cancellationToken);

        try
        {
            // 使用参数化路径，避免文件路径中的引号破坏命令文本。
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM INTO $path";
            var pathParameter = command.CreateParameter();
            pathParameter.ParameterName = "$path";
            pathParameter.Value = path;
            command.Parameters.Add(pathParameter);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            if (shouldClose)
                await connection.CloseAsync();
        }
    }

    /// <summary>检查媒体数据库是否已创建 EF 迁移历史表。</summary>
    /// <param name="db">媒体数据库上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>存在迁移历史表时返回 <c>true</c>。</returns>
    private static async Task<bool> HasMigrationTableAsync(
        MediaDbContext db,
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
            await connection.OpenAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Migrations'";
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
        }
        finally
        {
            if (shouldClose)
                await connection.CloseAsync();
        }
    }

    /// <summary>按保留份数删除同一前缀下最旧的备份文件；删除失败只记录警告，不中断备份流程。</summary>
    /// <param name="directory">备份目录。</param>
    /// <param name="prefix">备份文件名前缀（主库或媒体库）。</param>
    private void PruneOldBackups(string directory, string prefix)
    {
        // 保留份数默认 14，并限制在 1–365 防止配置异常导致备份被清空或无限堆积。
        var retention = Math.Clamp(configuration.GetValue("Backup:RetentionCount", 14), 1, 365);
        var backups = Directory.GetFiles(directory, $"{prefix}*{FileSuffix}")
            // 主库前缀是媒体库前缀的字符串前缀，清理主库备份时必须排除媒体库备份。
            .Where(path => prefix != FilePrefix ||
                !Path.GetFileName(path).StartsWith(MediaFilePrefix, StringComparison.Ordinal))
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();
        // 文件名中含时间戳，按名称倒序后跳过前 retention 份即为需要删除的旧文件。
        foreach (var stale in backups.Skip(retention))
        {
            try
            {
                File.Delete(stale);
                logger.LogInformation("Removed stale database backup {FileName}.", Path.GetFileName(stale));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Failed to remove stale backup {FileName}.", stale);
            }
        }
    }
}
