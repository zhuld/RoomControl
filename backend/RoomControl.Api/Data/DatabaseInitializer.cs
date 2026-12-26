using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RoomControl.Api.Data;

/// <summary>创建当前数据库结构，并在备份后升级已知的旧版结构。</summary>
public static class DatabaseInitializer
{
    /// <summary>执行初始化Initialize处理。</summary>
    public static async Task InitializeAsync(
        ControlDbContext db,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? backupBeforeUpgrade = null)
    {
        if (!await db.Database.EnsureCreatedAsync(cancellationToken))
        {
            await UpgradeRecordingTrashAsync(db, backupBeforeUpgrade, cancellationToken);
            await UpgradeRecordingOwnershipAsync(db, backupBeforeUpgrade, cancellationToken);
            await ValidateSchemaAsync(db, cancellationToken);
        }

        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "Users"
            SET "SecurityStamp" = lower(hex(randomblob(16)))
            WHERE "SecurityStamp" IS NULL OR trim("SecurityStamp") = '';
            """, cancellationToken);
        await EnableWalAsync(db, cancellationToken);
    }

    /// <summary>将Recording Trash升级到当前所需版本。</summary>
    private static async Task UpgradeRecordingTrashAsync(
        ControlDbContext db,
        Func<CancellationToken, Task>? backupBeforeUpgrade,
        CancellationToken cancellationToken)
    {
        // tables：保存tables值。
        var tables = await ReadTablesAsync(db, cancellationToken);
        // expectedTables：保存expected Tables值。
        var expectedTables = db.Model.GetEntityTypes().Select(entity => entity.GetTableName())
            .Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // missingTables：保存missing Tables值。
        var missingTables = expectedTables.Where(name => !tables.Contains(name)).ToArray();
        if (missingTables.Length != 1 || missingTables[0] != "TrashedRecordingSegments")
            return;

        // missingColumns：保存missing Columns值。
        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
        if (missingColumns.Any(name => !name.StartsWith("TrashedRecordingSegments.", StringComparison.OrdinalIgnoreCase) &&
                                       name != "SiteSettings.RecordingTrashRetentionDays" &&
                                       name != "CameraRecordings.OwnerUserId") ||
            !missingColumns.Contains("SiteSettings.RecordingTrashRetentionDays") ||
            !missingColumns.Contains("CameraRecordings.OwnerUserId"))
            return;
        if (backupBeforeUpgrade is null)
            throw new InvalidOperationException("数据库升级前必须先创建备份。");

        await backupBeforeUpgrade(cancellationToken);
        // transaction：保存transaction值。
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "SiteSettings" ADD COLUMN "RecordingTrashRetentionDays" INTEGER NOT NULL DEFAULT 7;
            ALTER TABLE "CameraRecordings" ADD COLUMN "OwnerUserId" TEXT NULL;
            CREATE TABLE "TrashedRecordingSegments" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "RoomId" TEXT NOT NULL,
                "RoomName" TEXT NOT NULL,
                "Building" TEXT NOT NULL,
                "Floor" TEXT NOT NULL,
                "RecordingId" TEXT NOT NULL,
                "Actor" TEXT NOT NULL,
                "OwnerUserId" TEXT NULL,
                "DeletedByUserId" TEXT NULL,
                "DirectoryName" TEXT NOT NULL,
                "StorageRoot" TEXT NOT NULL,
                "RecordingStatus" INTEGER NOT NULL,
                "RecordingStartedAtUtc" INTEGER NOT NULL,
                "RecordingEndedAtUtc" INTEGER NULL,
                "FileName" TEXT NOT NULL,
                "SizeBytes" INTEGER NOT NULL,
                "StartedAtUtc" INTEGER NOT NULL,
                "EndedAtUtc" INTEGER NULL,
                "DeletedAtUtc" INTEGER NOT NULL
            );
            CREATE INDEX "IX_TrashedRecordingSegments_DeletedAtUtc"
                ON "TrashedRecordingSegments" ("DeletedAtUtc");
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>将Recording Ownership升级到当前所需版本。</summary>
    private static async Task UpgradeRecordingOwnershipAsync(
        ControlDbContext db,
        Func<CancellationToken, Task>? backupBeforeUpgrade,
        CancellationToken cancellationToken)
    {
        // missingColumns：保存missing Columns值。
        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
        // expected：保存expected值。
        string[] expected =
        [
            "CameraRecordings.OwnerUserId",
            "TrashedRecordingSegments.OwnerUserId",
            "TrashedRecordingSegments.DeletedByUserId"
        ];
        if (missingColumns.Count != expected.Length || expected.Any(name => !missingColumns.Contains(name)))
            return;
        if (backupBeforeUpgrade is null)
            throw new InvalidOperationException("数据库升级前必须先创建备份。");

        await backupBeforeUpgrade(cancellationToken);
        // transaction：保存transaction值。
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CameraRecordings" ADD COLUMN "OwnerUserId" TEXT NULL;
            ALTER TABLE "TrashedRecordingSegments" ADD COLUMN "OwnerUserId" TEXT NULL;
            ALTER TABLE "TrashedRecordingSegments" ADD COLUMN "DeletedByUserId" TEXT NULL;
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>验证Schema是否满足约束。</summary>
    private static async Task ValidateSchemaAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        // tables：保存tables值。
        var tables = await ReadTablesAsync(db, cancellationToken);
        // expectedTables：保存expected Tables值。
        var expectedTables = db.Model.GetEntityTypes()
            .Select(entity => entity.GetTableName())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // missingTables：保存missing Tables值。
        var missingTables = expectedTables
            .Where(name => !tables.Contains(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missingTables.Length > 0)
        {
            throw new InvalidOperationException(
                "数据库结构与当前版本不一致，当前版本不会自动升级。缺少表：" +
                string.Join("、", missingTables) + "。请备份数据并按受支持的方式重新初始化数据库。");
        }

        // missingColumns：保存missing Columns值。
        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
        if (missingColumns.Count > 0)
        {
            throw new InvalidOperationException(
                "数据库结构与当前版本不一致，当前版本不会自动升级。缺少列：" +
                string.Join("、", missingColumns) + "。请备份数据并按受支持的方式重新初始化数据库。");
        }
    }

    /// <summary>读取Tables并返回结果。</summary>
    private static async Task<HashSet<string>> ReadTablesAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        // connection：已建立或待关闭的连接。
        var connection = db.Database.GetDbConnection();
        // shouldClose：保存should Close值。
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            // command：待执行的命令或数据库命令。
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            // reader：保存reader值。
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            // tables：保存tables值。
            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(cancellationToken))
            {
                // name：用于匹配或展示的名称。
                var name = reader.GetString(0);
                if (!name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
                {
                    tables.Add(name);
                }
            }

            // tables：保存tables值。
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

    /// <summary>查找Missing Columns。</summary>
    private static async Task<List<string>> FindMissingColumnsAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        // missing：保存missing值。
        var missing = new List<string>();
        // entity：当前循环迭代出的元素。
        foreach (var entity in db.Model.GetEntityTypes())
        {
            // tableName：保存名称。
            var tableName = entity.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
            {
                continue;
            }

            // storeObject：保存store Object值。
            var storeObject = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
            // columns：保存columns值。
            var columns = await ReadColumnsAsync(db, tableName, cancellationToken);
            // property：当前循环迭代出的元素。
            foreach (var property in entity.GetProperties())
            {
                // columnName：保存名称。
                var columnName = property.GetColumnName(storeObject);
                if (columnName is not null && !columns.Contains(columnName))
                {
                    missing.Add($"{tableName}.{columnName}");
                }
            }
        }

        // missing：保存missing值。
        return missing;
    }

    /// <summary>读取Columns并返回结果。</summary>
    private static async Task<HashSet<string>> ReadColumnsAsync(
        ControlDbContext db,
        string tableName,
        CancellationToken cancellationToken)
    {
        // connection：已建立或待关闭的连接。
        var connection = db.Database.GetDbConnection();
        // shouldClose：保存should Close值。
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            // command：待执行的命令或数据库命令。
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{tableName}\");";
            // reader：保存reader值。
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            // columns：保存columns值。
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(1));
            }

            // columns：保存columns值。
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

    /// <summary>启用Wal。</summary>
    private static async Task EnableWalAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        // connection：已建立或待关闭的连接。
        var connection = db.Database.GetDbConnection();
        // shouldClose：保存should Close值。
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            // command：待执行的命令或数据库命令。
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
