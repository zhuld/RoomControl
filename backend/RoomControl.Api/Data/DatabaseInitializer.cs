using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using RoomControl.Api.Models;

namespace RoomControl.Api.Data;

/// <summary>创建当前数据库结构，并在备份后升级已知的旧版结构。</summary>
public static class DatabaseInitializer
{
    /// <summary>创建数据库结构；对已支持的旧结构先备份再增量升级，最后校验结构并启用 WAL。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    /// <param name="backupBeforeUpgrade">执行任何结构升级前调用的备份回调；升级旧库时不可为空。</param>
    /// <returns>初始化完成后的任务。</returns>
    /// <remarks>未知或部分升级的库结构不会自动修改，而是由结构校验抛出异常拒绝启动。</remarks>
    public static async Task InitializeAsync(
        ControlDbContext db,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? backupBeforeUpgrade = null)
    {
        if (!await db.Database.EnsureCreatedAsync(cancellationToken))
        {
            await UpgradeRecordingTrashAsync(db, backupBeforeUpgrade, cancellationToken);
            await UpgradeRecordingOwnershipAsync(db, backupBeforeUpgrade, cancellationToken);
            await UpgradeRoomCamerasAsync(db, backupBeforeUpgrade, cancellationToken);
            await ValidateSchemaAsync(db, cancellationToken);
        }

        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "Users"
            SET "SecurityStamp" = lower(hex(randomblob(16)))
            WHERE "SecurityStamp" IS NULL OR trim("SecurityStamp") = '';
            """, cancellationToken);
        await EnableWalAsync(db, cancellationToken);
    }

    /// <summary>为缺少回收站表与相关列的旧库执行一次增量升级。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="backupBeforeUpgrade">升级前必须执行的备份回调。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    /// <remarks>仅当缺失的表与列恰好匹配该旧版本时执行，其他差异留给后续校验拒绝启动。</remarks>
    private static async Task UpgradeRecordingTrashAsync(
        ControlDbContext db,
        Func<CancellationToken, Task>? backupBeforeUpgrade,
        CancellationToken cancellationToken)
    {
        var tables = await ReadTablesAsync(db, cancellationToken);
        // 当前模型期望的全部表名（忽略大小写）。
        var expectedTables = db.Model.GetEntityTypes().Select(entity => entity.GetTableName())
            .Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingTables = expectedTables.Where(name => !tables.Contains(name)).ToArray();
        // 只处理唯一缺表为 TrashedRecordingSegments 的旧版本。
        if (missingTables.Length != 1 || missingTables[0] != "TrashedRecordingSegments")
            return;

        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
        // 该版本只允许缺回收站表相关的列以及两个指定的新增列。
        if (missingColumns.Any(name => !name.StartsWith("TrashedRecordingSegments.", StringComparison.OrdinalIgnoreCase) &&
                                       name != "SiteSettings.RecordingTrashRetentionDays" &&
                                       name != "CameraRecordings.OwnerUserId") ||
            !missingColumns.Contains("SiteSettings.RecordingTrashRetentionDays") ||
            !missingColumns.Contains("CameraRecordings.OwnerUserId"))
            return;
        if (backupBeforeUpgrade is null)
            throw new InvalidOperationException("数据库升级前必须先创建备份。");

        await backupBeforeUpgrade(cancellationToken);
        // 建表、加列与建索引放在同一事务中，任一步失败都整体回滚。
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

    /// <summary>为旧库补齐录像归属相关的三个可空列。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="backupBeforeUpgrade">升级前必须执行的备份回调。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    private static async Task UpgradeRecordingOwnershipAsync(
        ControlDbContext db,
        Func<CancellationToken, Task>? backupBeforeUpgrade,
        CancellationToken cancellationToken)
    {
        var missingColumns = await FindMissingColumnsAsync(db, cancellationToken);
        // 三列必须同时缺失才视为该旧版本，避免对部分升级的库重复加列。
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
        // 三条 ALTER TABLE 在事务内执行，避免只加了一部分列。
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "CameraRecordings" ADD COLUMN "OwnerUserId" TEXT NULL;
            ALTER TABLE "TrashedRecordingSegments" ADD COLUMN "OwnerUserId" TEXT NULL;
            ALTER TABLE "TrashedRecordingSegments" ADD COLUMN "DeletedByUserId" TEXT NULL;
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>为旧库新增 RoomCameras 表，并把教室传统摄像头字段迁移为多摄像头记录。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="backupBeforeUpgrade">升级前必须执行的备份回调。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    private static async Task UpgradeRoomCamerasAsync(
        ControlDbContext db,
        Func<CancellationToken, Task>? backupBeforeUpgrade,
        CancellationToken cancellationToken)
    {
        var tables = await ReadTablesAsync(db, cancellationToken);
        if (tables.Contains("RoomCameras"))
            return;
        var expectedTables = db.Model.GetEntityTypes().Select(entity => entity.GetTableName())
            .Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingTables = expectedTables.Where(name => !tables.Contains(name)).ToArray();
        // 仅处理唯一缺表为 RoomCameras 的旧版本；其他缺失交给后续结构校验拒绝启动。
        if (missingTables.Length != 1 || missingTables[0] != "RoomCameras")
            return;
        if (backupBeforeUpgrade is null)
            throw new InvalidOperationException("数据库升级前必须先创建备份。");

        await backupBeforeUpgrade(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "RoomCameras" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "RoomId" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "SortOrder" INTEGER NOT NULL,
                "Host" TEXT NOT NULL,
                "Port" INTEGER NOT NULL,
                "Channel" INTEGER NOT NULL,
                "Stream" INTEGER NOT NULL,
                "Username" TEXT NOT NULL,
                "Password" TEXT NOT NULL,
                "RtspUrl" TEXT NOT NULL,
                CONSTRAINT "FK_RoomCameras_Rooms_RoomId" FOREIGN KEY ("RoomId") REFERENCES "Rooms" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX "IX_RoomCameras_RoomId_Name" ON "RoomCameras" ("RoomId", "Name");
            CREATE INDEX "IX_RoomCameras_RoomId_SortOrder" ON "RoomCameras" ("RoomId", "SortOrder");
            """, cancellationToken);

        // 将旧版教室中的单路摄像头配置迁移为一行 RoomCamera，并保留原密码密文或明文由启动流程继续加密。
        var legacyRooms = await db.Rooms.AsNoTracking()
            .Where(room => room.CameraRtspUrl != string.Empty || room.CameraHost != string.Empty)
            .ToListAsync(cancellationToken);
        foreach (var room in legacyRooms)
        {
            db.RoomCameras.Add(new RoomCamera
            {
                RoomId = room.Id,
                Name = "摄像头 1",
                SortOrder = 0,
                Host = room.CameraHost,
                Port = room.CameraPort,
                Channel = room.CameraChannel,
                Stream = room.CameraStream,
                Username = room.CameraUsername,
                Password = room.CameraPassword,
                RtspUrl = room.CameraRtspUrl,
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>校验实际数据库结构是否包含当前模型定义的全部表与列。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    /// <remarks>发现缺失表或列时抛出 <see cref="InvalidOperationException"/>，提示用户备份后重建。</remarks>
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

    /// <summary>读取数据库中的用户表名集合，忽略 SQLite 内部的 sqlite_ 前缀表。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    /// <returns>忽略大小写的表名集合。</returns>
    private static async Task<HashSet<string>> ReadTablesAsync(
        ControlDbContext db,
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        // 只关闭由本方法打开的连接，避免影响外部共享连接。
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

    /// <summary>按当前 EF 模型逐表比对实际列，返回形如“表名.列名”的缺失列清单。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    /// <returns>缺失的列标识列表。</returns>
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

            // 以实际表名解析属性的列名，兼容自定义列名映射。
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

    /// <summary>通过 PRAGMA table_info 读取指定表的实际列名集合。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="tableName">要读取结构的表名。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    /// <returns>忽略大小写的列名集合。</returns>
    private static async Task<HashSet<string>> ReadColumnsAsync(
        ControlDbContext db,
        string tableName,
        CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        // 只关闭由本方法打开的连接，避免影响外部共享连接。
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

    /// <summary>将 SQLite 日志模式切换为 WAL，以提升读写并发并减少写入阻塞。</summary>
    /// <param name="db">核心库上下文。</param>
    /// <param name="cancellationToken">用于取消数据库操作的令牌。</param>
    private static async Task EnableWalAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        // 只关闭由本方法打开的连接，避免影响外部共享连接。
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
