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
    /// <summary>编译时常量；初始化值为 "roomcontrol-"。</summary>
    private const string FilePrefix = "roomcontrol-";
    private const string MediaFilePrefix = "roomcontrol-media-";
    /// <summary>编译时常量；初始化值为 ".db"。</summary>
    private const string FileSuffix = ".db";

    /// <summary>执行解析或确定Directory处理。</summary>
    public string ResolveDirectory()
    {
        // configured：从配置中读取的值。
        var configured = configuration["Backup:Directory"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ResolveUnderBaseDirectory(configured.Trim(), "备份目录");
        }

        // connectionString：保存connection String值。
        var connectionString = configuration.GetConnectionString("RoomControl");
        // dataSource：保存data Source值。
        var dataSource = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : new SqliteConnectionStringBuilder(connectionString).DataSource;
        // baseDirectory：保存base Directory值。
        var baseDirectory = string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetFullPath(dataSource))!;
        return Path.Combine(baseDirectory, "backups");
    }

    /// <summary>执行解析或确定Under Base Directory处理。</summary>
    private string ResolveUnderBaseDirectory(string configured, string label)
    {
        // fullPath：规范化后的完整路径。
        var fullPath = Path.GetFullPath(configured.Trim());
        // baseDirectory：保存base Directory值。
        var baseDirectory = AppContext.BaseDirectory;
        // comparison：保存comparison值。
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison)
            && !string.Equals(fullPath, baseDirectory, comparison))
        {
            throw new ArgumentException($"{label}必须位于应用程序目录下，禁止指向上级或其他盘符：{configured}");
        }
        // fullPath：规范化后的完整路径。
        return fullPath;
    }

    /// <summary>创建Create。</summary>
    public async Task<BackupInfo> CreateAsync(CancellationToken cancellationToken)
    {
        // directory：本次使用的目录。
        var directory = ResolveDirectory();
        Directory.CreateDirectory(directory);

        // timestamp：保存timestamp值。
        var timestamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        // fileName：保存名称。
        var fileName = $"{FilePrefix}{timestamp}{FileSuffix}";
        // path：文件或资源的完整路径。
        var path = Path.Combine(directory, fileName);
        if (File.Exists(path))
        {
            fileName = $"{FilePrefix}{timestamp}-{Guid.NewGuid():N}{FileSuffix}";
            path = Path.Combine(directory, fileName);
        }

        await CreateSnapshotAsync(contextFactory, path, cancellationToken);

        // file：新创建的 本次读取或写入的文件。
        var file = new FileInfo(path);
        logger.LogInformation(
            "Database backup created: {FileName} ({SizeBytes} bytes).",
            fileName,
            file.Length);

        PruneOldBackups(directory, FilePrefix);
        await CreateMediaSnapshotIfAvailableAsync(directory, timestamp, cancellationToken);
        return new BackupInfo(fileName, file.Length, file.LastWriteTimeUtc);
    }

    /// <summary>按筛选条件列出录像列表。</summary>
    public IReadOnlyList<BackupInfo> List()
    {
        // directory：本次使用的目录。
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

    /// <summary>执行Prune Old Backups的具体处理。</summary>
    private async Task CreateMediaSnapshotIfAvailableAsync(
        string directory,
        string timestamp,
        CancellationToken cancellationToken)
    {
        if (mediaContextFactory is null && mediaBackupSource is null)
            return;

        async Task<bool> CreateAsync()
        {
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

        var created = mediaCoordinator is null
            ? await CreateAsync()
            : await mediaCoordinator.RunExclusiveAsync(CreateAsync, cancellationToken);
        if (created)
            PruneOldBackups(directory, MediaFilePrefix);
        else
            logger.LogInformation("Media database backup skipped because media storage is not initialized.");
    }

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

    private void PruneOldBackups(string directory, string prefix)
    {
        // retention：保存retention值。
        var retention = Math.Clamp(configuration.GetValue("Backup:RetentionCount", 14), 1, 365);
        // backups：保存backups值。
        var backups = Directory.GetFiles(directory, $"{prefix}*{FileSuffix}")
            .Where(path => prefix != FilePrefix ||
                !Path.GetFileName(path).StartsWith(MediaFilePrefix, StringComparison.Ordinal))
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();
        // stale：当前循环迭代出的元素。
        foreach (var stale in backups.Skip(retention))
        {
            try
            {
                File.Delete(stale);
                logger.LogInformation("Removed stale database backup {FileName}.", Path.GetFileName(stale));
            }
            // exception：当前捕获并用于诊断的异常对象。
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Failed to remove stale backup {FileName}.", stale);
            }
        }
    }
}
