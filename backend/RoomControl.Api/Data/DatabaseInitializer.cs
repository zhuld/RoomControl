using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace RoomControl.Api.Data;

/// <summary>创建当前数据库结构，并在备份后升级已知的旧版结构。</summary>
public static class DatabaseInitializer
{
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

    private static async Task UpgradeRecordingTrashAsync(
        ControlDbContext db,
        Func<CancellationToken, Task>? backupBeforeUpgrade,
        CancellationToken cancellationToken)
    {
        var tables = await ReadTablesAsync(db, cancellationToken);
        var expectedTables = db.Model.GetEntityTypes().Select(entity => entity.GetTableName())
            .Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingTables = expectedTables.Where(name => !tables.Contains(name)).ToArray();
        if (missingTables.Length != 1 || missingTables[0] != "TrashedRecordingSegments")
            return;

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

    private static async Task UpgradeRecordingOwnershipAsync(
        ControlDbContext db,
        Func<CancellationToken, Task>? backupBeforeUpgrade,
        CancellationToken cancellationToken)
    {
        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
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
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CameraRecordings" ADD COLUMN "OwnerUserId" TEXT NULL;
            ALTER TABLE "TrashedRecordingSegments" ADD COLUMN "OwnerUserId" TEXT NULL;
            ALTER TABLE "TrashedRecordingSegments" ADD COLUMN "DeletedByUserId" TEXT NULL;
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ValidateSchemaAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        var tables = await ReadTablesAsync(db, cancellationToken);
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
                "数据库结构与当前版本不一致，当前版本不会自动升级。缺少表：" +
                string.Join("、", missingTables) + "。请备份数据并按受支持的方式重新初始化数据库。");
        }

        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
        if (missingColumns.Count > 0)
        {
            throw new InvalidOperationException(
                "数据库结构与当前版本不一致，当前版本不会自动升级。缺少列：" +
                string.Join("、", missingColumns) + "。请备份数据并按受支持的方式重新初始化数据库。");
        }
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
                var name = reader.GetString(0);
                if (!name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
                {
                    tables.Add(name);
                }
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
                if (columnName is not null && !columns.Contains(columnName))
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
