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
    ILogger<BackupService> logger)
{
    private const string FilePrefix = "roomcontrol-";
    private const string FileSuffix = ".db";

    public string ResolveDirectory()
    {
        var configured = configuration["Backup:Directory"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ResolveUnderBaseDirectory(configured.Trim(), "备份目录");
        }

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

    private string ResolveUnderBaseDirectory(string configured, string label)
    {
        var fullPath = Path.GetFullPath(configured.Trim());
        var baseDirectory = AppContext.BaseDirectory;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(baseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison)
            && !string.Equals(fullPath, baseDirectory, comparison))
        {
            throw new ArgumentException($"{label}必须位于应用程序目录下，禁止指向上级或其他盘符：{configured}");
        }
        return fullPath;
    }

    public async Task<BackupInfo> CreateAsync(CancellationToken cancellationToken)
    {
        var directory = ResolveDirectory();
        Directory.CreateDirectory(directory);

        var timestamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        var fileName = $"{FilePrefix}{timestamp}{FileSuffix}";
        var path = Path.Combine(directory, fileName);
        if (File.Exists(path))
        {
            fileName = $"{FilePrefix}{timestamp}-{Guid.NewGuid():N}{FileSuffix}";
            path = Path.Combine(directory, fileName);
        }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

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
            {
                await connection.CloseAsync();
            }
        }

        var file = new FileInfo(path);
        logger.LogInformation(
            "Database backup created: {FileName} ({SizeBytes} bytes).",
            fileName,
            file.Length);

        PruneOldBackups(directory);
        return new BackupInfo(fileName, file.Length, file.LastWriteTimeUtc);
    }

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

    private void PruneOldBackups(string directory)
    {
        var retention = Math.Clamp(configuration.GetValue("Backup:RetentionCount", 14), 1, 365);
        var backups = Directory.GetFiles(directory, $"{FilePrefix}*{FileSuffix}")
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();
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
