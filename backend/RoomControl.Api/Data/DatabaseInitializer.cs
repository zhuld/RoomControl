using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RoomControl.Api.Data;

/// <summary>采用兼容的旧版数据库并通过 EF Core migrations 升级结构。</summary>
public static class DatabaseInitializer
{
    private const string HistoryTable = "__EFMigrationsHistory";
    private const string BaselineMigrationSuffix = "_InitialSchema";

    public static async Task InitializeAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        await AdoptLegacyDatabaseAsync(db, cancellationToken);
        await db.Database.MigrateAsync(cancellationToken);
        await EnableWalAsync(db, cancellationToken);
    }

    /// <summary>判断已有数据库是否有待执行迁移，以便迁移前生成一致性备份。</summary>
    public static async Task<bool> NeedsMigrationBackupAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        var connectionString = db.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        var sqlite = new SqliteConnectionStringBuilder(connectionString);
        if (sqlite.Mode == SqliteOpenMode.Memory ||
            string.Equals(sqlite.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tables = await ReadTablesAsync(db, cancellationToken);
        if (!tables.Any(table => !IsSystemTable(table) && table != HistoryTable))
        {
            return false;
        }

        return (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any();
    }

    private static async Task AdoptLegacyDatabaseAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        var tables = await ReadTablesAsync(db, cancellationToken);
        if (!tables.Any(table => !IsSystemTable(table) && table != HistoryTable))
        {
            return;
        }

        var baselineMigrationId = db.Database.GetMigrations()
            .SingleOrDefault(migration => migration.EndsWith(
                BaselineMigrationSuffix, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"找不到数据库基线迁移「{BaselineMigrationSuffix}」，无法采用现有数据库。");
        var appliedMigrations = await db.Database.GetAppliedMigrationsAsync(cancellationToken);
        if (appliedMigrations.Contains(baselineMigrationId, StringComparer.Ordinal))
        {
            return;
        }

        var expectedTables = db.Model.GetEntityTypes()
            .Select(entity => entity.GetTableName())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingTables = expectedTables
            .Where(name => !tables.Contains(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missingTables.Length > 0)
        {
            throw new InvalidOperationException(
                "现有数据库结构不完整，无法安全自动升级。缺少表：" +
                string.Join("、", missingTables) +
                "。请先恢复有效备份或使用受支持版本升级。");
        }

        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
        if (missingColumns.Count > 0)
        {
            throw new InvalidOperationException(
                "现有数据库列与已知旧版结构不兼容，无法安全自动升级。缺少列：" +
                string.Join("、", missingColumns) +
                "。请先恢复有效备份或使用受支持版本升级。");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await HasColumnAsync(db, "Rooms", "CameraRtspUrl", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Rooms\" ADD COLUMN \"CameraRtspUrl\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
        }

        // 对早期版本缺失的 RTSP URL 与安全戳做一次性兼容；新库由基线迁移直接创建。
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "Rooms"
            SET "CameraRtspUrl" = 'rtsp://' || "CameraHost" || ':554/Streaming/Channels/' ||
                CAST(("CameraChannel" * 100 + "CameraStream") AS TEXT)
            WHERE "CameraHost" <> '' AND "CameraRtspUrl" = '';
            """, cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "Users"
            SET "SecurityStamp" = lower(hex(randomblob(16)))
            WHERE "SecurityStamp" IS NULL OR trim("SecurityStamp") = '';
            """, cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                "ProductVersion" TEXT NOT NULL
            );
            """, cancellationToken);

        var productVersion = typeof(DbContext).Assembly.GetName().Version?.ToString(3) ?? "10.0.0";
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({baselineMigrationId}, {productVersion});",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> ReadTablesAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetString(0));
            }

            return tables;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task<bool> HasColumnAsync(
        ControlDbContext db,
        string tableName,
        string columnName,
        CancellationToken cancellationToken)
    {
        return (await ReadColumnsAsync(db, tableName, cancellationToken)).Contains(columnName);
    }

    private static async Task<List<string>> FindMissingColumnsAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var tableName = entity.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
            {
                continue;
            }

            var storeObject = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
            var columns = await ReadColumnsAsync(db, tableName, cancellationToken);
            foreach (var property in entity.GetProperties())
            {
                var columnName = property.GetColumnName(storeObject);
                if (columnName is null ||
                    (string.Equals(tableName, "Rooms", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(columnName, "CameraRtspUrl", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!columns.Contains(columnName))
                {
                    missing.Add($"{tableName}.{columnName}");
                }
            }
        }

        return missing;
    }

    private static async Task<HashSet<string>> ReadColumnsAsync(
        ControlDbContext db,
        string tableName,
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{tableName}\");";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(1));
            }

            return columns;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static bool IsSystemTable(string tableName) =>
        tableName.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase);

    private static async Task EnableWalAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL;";
            await command.ExecuteScalarAsync(cancellationToken);
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }
}
