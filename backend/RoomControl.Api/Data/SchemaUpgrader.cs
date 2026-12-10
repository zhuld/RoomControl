using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace RoomControl.Api.Data;

/// <summary>
/// 应用 <c>EnsureCreated</c> 在数据库已存在时不会执行的增量结构变更，
/// 让早期版本创建的数据库升级到当前版本时无需手工迁移。
/// </summary>
public static class SchemaUpgrader
{
    /// <summary>补齐旧库缺失的列并清理已移除的字段；可在每次启动时重复执行。</summary>
    public static async Task UpgradeAsync(
        ControlDbContext db,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        if (db.Database.IsSqlite())
        {
            // EnsureCreated 遇到非空旧库不会补齐字段；先检查 Rooms 是否存在以兼容未初始化数据库。
            var columns = await ReadSqliteColumnsAsync(db, "Rooms", cancellationToken);
            if (columns.Count == 0)
            {
                return;
            }

            await AddSqliteColumnAsync(db, columns, "Rooms", "Building", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await AddSqliteColumnAsync(db, columns, "Rooms", "Floor", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            // 时区配置已移除：教室统一按服务器本地时间执行，删除遗留列。
            if (columns.Contains("TimeZoneId"))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"Rooms\" DROP COLUMN \"TimeZoneId\"",
                    cancellationToken);
            }

            // 网络摄像头（海康 ISAPI）：旧库补齐字段并默认为未接入（主机地址为空）。
            await AddSqliteColumnAsync(db, columns, "Rooms", "CameraHost", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await AddSqliteColumnAsync(db, columns, "Rooms", "CameraPort", "INTEGER NOT NULL DEFAULT 80", cancellationToken);
            await AddSqliteColumnAsync(db, columns, "Rooms", "CameraChannel", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
            await AddSqliteColumnAsync(db, columns, "Rooms", "CameraStream", "INTEGER NOT NULL DEFAULT 2", cancellationToken);
            await AddSqliteColumnAsync(db, columns, "Rooms", "CameraUsername", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            await AddSqliteColumnAsync(db, columns, "Rooms", "CameraPassword", "TEXT NOT NULL DEFAULT ''", cancellationToken);

            // 旧版本把发送 Join 与状态 Join 共用一个字段，升级时复制旧值保持既有行为。
            var joinMappingColumns = await ReadSqliteColumnsAsync(db, "JoinMappings", cancellationToken);
            if (joinMappingColumns.Count > 0 && !joinMappingColumns.Contains("StateJoinNumber"))
            {
                await db.Database.ExecuteSqlRawAsync(
                    """
                    ALTER TABLE "JoinMappings" ADD COLUMN "StateJoinNumber" INTEGER NOT NULL DEFAULT 1;
                    UPDATE "JoinMappings" SET "StateJoinNumber" = "JoinNumber" WHERE "Kind" = 0;
                    """,
                    cancellationToken);
            }
            if (joinMappingColumns.Count > 0)
            {
                if (!joinMappingColumns.Contains("EnableJoinNumber"))
                {
                    await AddSqliteColumnAsync(
                        db, joinMappingColumns, "JoinMappings", "EnableJoinNumber", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
                }
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE \"JoinMappings\" SET \"EnableJoinNumber\" = 0 WHERE \"EnableJoinNumber\" IS NULL",
                    cancellationToken);
            }
            // 旧库没有确认弹窗开关，补齐字段并默认开启以保留删除前的确认行为。
            if (joinMappingColumns.Count > 0)
            {
                await AddSqliteColumnAsync(
                    db, joinMappingColumns, "JoinMappings", "ShowConfirmationPopup", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
            }
            // 旧库没有排序字段，统一为 0 后仍按名称排序；拖拽排序后才会写入具体序号。
            if (joinMappingColumns.Count > 0)
            {
                await AddSqliteColumnAsync(
                    db, joinMappingColumns, "JoinMappings", "SortOrder", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            }

            // 状态快照只有高低两态：旧库把未上报的使能 Join 存为 NULL，升级时统一迁移为低电平。
            var snapshotColumns = await ReadSqliteColumnsAsync(db, "JoinSnapshots", cancellationToken);
            if (snapshotColumns.Count > 0)
            {
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE \"JoinSnapshots\" SET \"DigitalValue\" = 0 WHERE \"DigitalValue\" IS NULL",
                    cancellationToken);
            }

            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "SiteSettings" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_SiteSettings" PRIMARY KEY,
                    "DisplayName" TEXT NOT NULL,
                    "Subtitle" TEXT NOT NULL,
                    "LogoDataUrl" TEXT NULL,
                    "LogRetentionDays" INTEGER NOT NULL DEFAULT 60
                )
                """,
                cancellationToken);

            // 旧版站点设置没有日志保留天数，补齐为默认的 60 天。
            var siteSettingsColumns = await ReadSqliteColumnsAsync(db, "SiteSettings", cancellationToken);
            if (siteSettingsColumns.Count > 0)
            {
                await AddSqliteColumnAsync(
                    db, siteSettingsColumns, "SiteSettings", "LogRetentionDays", "INTEGER NOT NULL DEFAULT 60", cancellationToken);
            }

            // 使用 IF NOT EXISTS 使启动升级可重复执行，不依赖单独维护迁移历史。
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "Buildings" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_Buildings" PRIMARY KEY,
                    "Name" TEXT NOT NULL,
                    "SortOrder" INTEGER NOT NULL DEFAULT 0
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_Buildings_Name" ON "Buildings" ("Name");
                CREATE TABLE IF NOT EXISTS "Floors" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_Floors" PRIMARY KEY,
                    "BuildingId" TEXT NOT NULL,
                    "Name" TEXT NOT NULL,
                    CONSTRAINT "FK_Floors_Buildings_BuildingId" FOREIGN KEY ("BuildingId") REFERENCES "Buildings" ("Id") ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_Floors_BuildingId_Name" ON "Floors" ("BuildingId", "Name");
                CREATE TABLE IF NOT EXISTS "Users" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
                    "Username" TEXT NOT NULL,
                    "PasswordHash" BLOB NOT NULL,
                    "PasswordSalt" BLOB NOT NULL,
                    "SecurityStamp" TEXT NOT NULL DEFAULT '',
                    "Role" INTEGER NOT NULL DEFAULT 2,
                    "IsActive" INTEGER NOT NULL DEFAULT 1,
                    -- DateTimeOffset 在 SQLite 中由 ValueConverter 存为 UTC ticks。
                    "CreatedAt" INTEGER NOT NULL,
                    "UpdatedAt" INTEGER NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Username" ON "Users" ("Username");
                CREATE TABLE IF NOT EXISTS "AuditLogs" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_AuditLogs" PRIMARY KEY,
                    "Category" TEXT NOT NULL,
                    "Action" TEXT NOT NULL,
                    "Target" TEXT NOT NULL,
                    "Actor" TEXT NOT NULL,
                    "StatusCode" INTEGER NOT NULL,
                    "OccurredAtUtc" INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_AuditLogs_Category_OccurredAtUtc"
                    ON "AuditLogs" ("Category", "OccurredAtUtc");
                CREATE INDEX IF NOT EXISTS "IX_AuditLogs_OccurredAtUtc"
                    ON "AuditLogs" ("OccurredAtUtc");
                """,
                cancellationToken);

            // 旧版账号没有安全戳；补空值后现有 Cookie 仍可继续使用，密码变更时会写入新戳并吊销旧会话。
            var userColumns = await ReadSqliteColumnsAsync(db, "Users", cancellationToken);
            if (userColumns.Count > 0)
            {
                await AddSqliteColumnAsync(db, userColumns, "Users", "SecurityStamp", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            }

            var buildingColumns = await ReadSqliteColumnsAsync(db, "Buildings", cancellationToken);
            if (buildingColumns.Count > 0)
            {
                await AddSqliteColumnAsync(db, buildingColumns, "Buildings", "SortOrder", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
            }

            var auditLogColumns = await ReadSqliteColumnsAsync(db, "AuditLogs", cancellationToken);
            // 旧日志没有对象列，补空值；新记录写入时解析具体名称。
            if (auditLogColumns.Count > 0)
            {
                await AddSqliteColumnAsync(
                    db, auditLogColumns, "AuditLogs", "Target", "TEXT NOT NULL DEFAULT ''", cancellationToken);
            }
            // 早期版本把设备状态变化记在「控制」分类，统一归入新的「状态」分类。
            if (auditLogColumns.Count > 0)
            {
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE \"AuditLogs\" SET \"Category\" = 'state' WHERE \"Category\" = 'control' AND \"Action\" LIKE '状态变更%'",
                    cancellationToken);
                // 中控连接记录已从「状态」拆分为「连接」分类，旧记录同步迁移。
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE \"AuditLogs\" SET \"Category\" = 'connection' WHERE \"Category\" = 'state' AND \"Action\" IN ('中控连接成功', '中控连接断开')",
                    cancellationToken);
                // 手动任务的改动已并入「任务」分类（存储值仍为 schedule），旧记录同步迁移。
                // 兼容早期的接口模板形式与之后的可读动作名。
                await db.Database.ExecuteSqlRawAsync(
                    """
                    UPDATE "AuditLogs" SET "Category" = 'schedule'
                    WHERE "Category" = 'configuration'
                      AND ("Action" LIKE '%/api/manual-tasks%'
                           OR "Action" IN ('创建手动任务', '更新手动任务', '删除手动任务'))
                    """,
                    cancellationToken);
            }

            var scheduleColumns = await ReadSqliteColumnsAsync(db, "Schedules", cancellationToken);
            if (scheduleColumns.Count > 0)
            {
                // 多教室计划任务：同一次创建的目标共享 GroupId。
                await AddSqliteColumnAsync(db, scheduleColumns, "Schedules", "GroupId", "TEXT NULL", cancellationToken);
            }
            if (scheduleColumns.Contains("TargetValue"))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"Schedules\" DROP COLUMN \"TargetValue\"",
                    cancellationToken);
            }
            if (scheduleColumns.Contains("IsArchived"))
            {
                // 归档功能已取消：历史的归档任务连同执行记录一并清理，再移除该列。
                await db.Database.ExecuteSqlRawAsync(
                    """
                    DELETE FROM "ScheduleExecutions"
                    WHERE "ScheduleId" IN (SELECT "Id" FROM "Schedules" WHERE "IsArchived" = 1);
                    DELETE FROM "Schedules" WHERE "IsArchived" = 1;
                    """,
                    cancellationToken);
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"Schedules\" DROP COLUMN \"IsArchived\"",
                    cancellationToken);
            }
            if (scheduleColumns.Contains("TimeZoneId"))
            {
                // 任务统一按服务器本地时间执行，删除遗留的时区列。
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"Schedules\" DROP COLUMN \"TimeZoneId\"",
                    cancellationToken);
            }

            // 手动任务：任务定义、教室目标与执行摘要；旧库通过启动升级补齐。
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "ManualTasks" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_ManualTasks" PRIMARY KEY,
                    "Name" TEXT NOT NULL,
                    "JoinName" TEXT NOT NULL,
                    "ConfirmBeforeRun" INTEGER NOT NULL,
                    "SortOrder" INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS "ManualTaskTargets" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_ManualTaskTargets" PRIMARY KEY,
                    "ManualTaskId" TEXT NOT NULL,
                    "JoinMappingId" TEXT NULL,
                    "RoomName" TEXT NOT NULL,
                    "JoinName" TEXT NOT NULL,
                    CONSTRAINT "FK_ManualTaskTargets_ManualTasks_ManualTaskId" FOREIGN KEY ("ManualTaskId") REFERENCES "ManualTasks" ("Id") ON DELETE CASCADE,
                    CONSTRAINT "FK_ManualTaskTargets_JoinMappings_JoinMappingId" FOREIGN KEY ("JoinMappingId") REFERENCES "JoinMappings" ("Id") ON DELETE SET NULL
                );
                CREATE INDEX IF NOT EXISTS "IX_ManualTaskTargets_ManualTaskId"
                    ON "ManualTaskTargets" ("ManualTaskId");
                CREATE INDEX IF NOT EXISTS "IX_ManualTaskTargets_JoinMappingId"
                    ON "ManualTaskTargets" ("JoinMappingId");
                CREATE TABLE IF NOT EXISTS "ManualTaskExecutions" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_ManualTaskExecutions" PRIMARY KEY,
                    "ManualTaskId" TEXT NOT NULL,
                    "StartedAtUtc" INTEGER NOT NULL,
                    "CompletedAtUtc" INTEGER NULL,
                    "SucceededCount" INTEGER NOT NULL,
                    "FailedCount" INTEGER NOT NULL,
                    "Status" TEXT NOT NULL,
                    "Error" TEXT NULL,
                    CONSTRAINT "FK_ManualTaskExecutions_ManualTasks_ManualTaskId" FOREIGN KEY ("ManualTaskId") REFERENCES "ManualTasks" ("Id") ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS "IX_ManualTaskExecutions_ManualTaskId_StartedAtUtc"
                    ON "ManualTaskExecutions" ("ManualTaskId", "StartedAtUtc");
                """,
                cancellationToken);

            // 名称唯一性的最终兜底；旧库已有重复数据时跳过并告警，不阻塞启动。
            await EnsureUniqueIndexAsync(
                db, logger, "Rooms", ["Building", "Floor", "Name"], "IX_Rooms_Building_Floor_Name", cancellationToken);
            await EnsureUniqueIndexAsync(
                db, logger, "ManualTasks", ["Name"], "IX_ManualTasks_Name", cancellationToken);
            return;
        }

        // PostgreSQL 使用与 SQLite 等价的幂等 DDL；此分支仅在 PostgreSQL Provider 下调用。
        await db.Database.ExecuteSqlRawAsync(
            """
            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_name = 'JoinMappings' AND column_name = 'StateJoinNumber'
                ) THEN
                    ALTER TABLE "JoinMappings" ADD COLUMN "StateJoinNumber" integer NOT NULL DEFAULT 1;
                    UPDATE "JoinMappings" SET "StateJoinNumber" = "JoinNumber" WHERE "Kind" = 0;
                END IF;
                IF NOT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_name = 'JoinMappings' AND column_name = 'EnableJoinNumber'
                ) THEN
                    ALTER TABLE "JoinMappings" ADD COLUMN "EnableJoinNumber" integer NOT NULL DEFAULT 0;
                END IF;
                IF NOT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_name = 'JoinMappings' AND column_name = 'ShowConfirmationPopup'
                ) THEN
                    ALTER TABLE "JoinMappings" ADD COLUMN "ShowConfirmationPopup" boolean NOT NULL DEFAULT true;
                END IF;
                IF NOT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_name = 'JoinMappings' AND column_name = 'SortOrder'
                ) THEN
                    ALTER TABLE "JoinMappings" ADD COLUMN "SortOrder" integer NOT NULL DEFAULT 0;
                END IF;
                UPDATE "JoinMappings" SET "EnableJoinNumber" = 0 WHERE "EnableJoinNumber" IS NULL;
            END $$;
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "Building" character varying(60) NOT NULL DEFAULT '';
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "Floor" character varying(60) NOT NULL DEFAULT '';
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "CameraHost" character varying(255) NOT NULL DEFAULT '';
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "CameraPort" integer NOT NULL DEFAULT 80;
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "CameraChannel" integer NOT NULL DEFAULT 1;
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "CameraStream" integer NOT NULL DEFAULT 2;
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "CameraUsername" character varying(120) NOT NULL DEFAULT '';
            ALTER TABLE "Rooms" ADD COLUMN IF NOT EXISTS "CameraPassword" character varying(2048) NOT NULL DEFAULT '';
            DO $$
            DECLARE camera_password_length integer;
            BEGIN
                SELECT character_maximum_length INTO camera_password_length
                FROM information_schema.columns
                WHERE table_schema = current_schema()
                    AND table_name = 'Rooms' AND column_name = 'CameraPassword';
                IF camera_password_length IS NOT NULL AND camera_password_length < 2048 THEN
                    ALTER TABLE "Rooms" ALTER COLUMN "CameraPassword" TYPE character varying(2048);
                END IF;
            END $$;
            ALTER TABLE IF EXISTS "Rooms" DROP COLUMN IF EXISTS "TimeZoneId";
            ALTER TABLE IF EXISTS "Schedules" DROP COLUMN IF EXISTS "TimeZoneId";
            CREATE TABLE IF NOT EXISTS "SiteSettings" (
                "Id" uuid NOT NULL CONSTRAINT "PK_SiteSettings" PRIMARY KEY,
                "DisplayName" character varying(60) NOT NULL,
                "Subtitle" character varying(80) NOT NULL,
                "LogoDataUrl" text NULL,
                "LogRetentionDays" integer NOT NULL DEFAULT 60
            );
            ALTER TABLE IF EXISTS "SiteSettings"
                ADD COLUMN IF NOT EXISTS "LogRetentionDays" integer NOT NULL DEFAULT 60;
            CREATE TABLE IF NOT EXISTS "Buildings" (
                "Id" uuid NOT NULL CONSTRAINT "PK_Buildings" PRIMARY KEY,
                "Name" character varying(60) NOT NULL,
                "SortOrder" integer NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Buildings_Name" ON "Buildings" ("Name");
            ALTER TABLE IF EXISTS "Buildings"
                ADD COLUMN IF NOT EXISTS "SortOrder" integer NOT NULL DEFAULT 0;
            CREATE TABLE IF NOT EXISTS "Floors" (
                "Id" uuid NOT NULL CONSTRAINT "PK_Floors" PRIMARY KEY,
                "BuildingId" uuid NOT NULL,
                "Name" character varying(60) NOT NULL,
                CONSTRAINT "FK_Floors_Buildings_BuildingId" FOREIGN KEY ("BuildingId") REFERENCES "Buildings" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Floors_BuildingId_Name" ON "Floors" ("BuildingId", "Name");
            CREATE TABLE IF NOT EXISTS "Users" (
                "Id" uuid NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
                "Username" character varying(60) NOT NULL,
                "PasswordHash" bytea NOT NULL,
                "PasswordSalt" bytea NOT NULL,
                "SecurityStamp" character varying(64) NOT NULL DEFAULT '',
                "Role" integer NOT NULL DEFAULT 2,
                "IsActive" boolean NOT NULL DEFAULT 1,
                "CreatedAt" timestamp with time zone NOT NULL,
                "UpdatedAt" timestamp with time zone NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Username" ON "Users" ("Username");
            ALTER TABLE IF EXISTS "Users" ADD COLUMN IF NOT EXISTS "SecurityStamp" character varying(64) NOT NULL DEFAULT '';
            CREATE TABLE IF NOT EXISTS "AuditLogs" (
                "Id" uuid NOT NULL CONSTRAINT "PK_AuditLogs" PRIMARY KEY,
                "Category" character varying(32) NOT NULL,
                "Action" character varying(300) NOT NULL,
                "Target" character varying(512) NOT NULL DEFAULT '',
                "Actor" character varying(60) NOT NULL,
                "StatusCode" integer NOT NULL,
                "OccurredAtUtc" timestamp with time zone NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_AuditLogs_Category_OccurredAtUtc"
                ON "AuditLogs" ("Category", "OccurredAtUtc");
            CREATE INDEX IF NOT EXISTS "IX_AuditLogs_OccurredAtUtc"
                ON "AuditLogs" ("OccurredAtUtc");
            ALTER TABLE IF EXISTS "AuditLogs" ADD COLUMN IF NOT EXISTS "Target" character varying(512) NOT NULL DEFAULT '';
            DO $$
            DECLARE current_length integer;
            BEGIN
                SELECT character_maximum_length INTO current_length
                FROM information_schema.columns
                WHERE table_schema = current_schema()
                    AND table_name = 'AuditLogs' AND column_name = 'Target';
                IF current_length IS NOT NULL AND current_length < 512 THEN
                    ALTER TABLE "AuditLogs" ALTER COLUMN "Target" TYPE character varying(512);
                END IF;
            END $$;
            UPDATE "AuditLogs" SET "Category" = 'state' WHERE "Category" = 'control' AND "Action" LIKE '状态变更%';
            UPDATE "AuditLogs" SET "Category" = 'connection' WHERE "Category" = 'state' AND "Action" IN ('中控连接成功', '中控连接断开');
            UPDATE "AuditLogs" SET "Category" = 'schedule'
            WHERE "Category" = 'configuration'
              AND ("Action" LIKE '%/api/manual-tasks%'
                   OR "Action" IN ('创建手动任务', '更新手动任务', '删除手动任务'));
            UPDATE "JoinSnapshots" SET "DigitalValue" = false WHERE "DigitalValue" IS NULL;
            ALTER TABLE IF EXISTS "Schedules" DROP COLUMN IF EXISTS "TargetValue";
            ALTER TABLE IF EXISTS "Schedules" ADD COLUMN IF NOT EXISTS "GroupId" uuid NULL;
            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_name = 'Schedules' AND column_name = 'IsArchived'
                ) THEN
                    DELETE FROM "ScheduleExecutions"
                    WHERE "ScheduleId" IN (SELECT "Id" FROM "Schedules" WHERE "IsArchived" = true);
                    DELETE FROM "Schedules" WHERE "IsArchived" = true;
                    ALTER TABLE "Schedules" DROP COLUMN "IsArchived";
                END IF;
            END $$;
            CREATE TABLE IF NOT EXISTS "ManualTasks" (
                "Id" uuid NOT NULL CONSTRAINT "PK_ManualTasks" PRIMARY KEY,
                "Name" character varying(120) NOT NULL,
                "JoinName" character varying(120) NOT NULL,
                "ConfirmBeforeRun" boolean NOT NULL,
                "SortOrder" integer NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "ManualTaskTargets" (
                "Id" uuid NOT NULL CONSTRAINT "PK_ManualTaskTargets" PRIMARY KEY,
                "ManualTaskId" uuid NOT NULL,
                "JoinMappingId" uuid NULL,
                "RoomName" character varying(120) NOT NULL,
                "JoinName" character varying(120) NOT NULL,
                CONSTRAINT "FK_ManualTaskTargets_ManualTasks_ManualTaskId" FOREIGN KEY ("ManualTaskId") REFERENCES "ManualTasks" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_ManualTaskTargets_JoinMappings_JoinMappingId" FOREIGN KEY ("JoinMappingId") REFERENCES "JoinMappings" ("Id") ON DELETE SET NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ManualTaskTargets_ManualTaskId"
                ON "ManualTaskTargets" ("ManualTaskId");
            CREATE INDEX IF NOT EXISTS "IX_ManualTaskTargets_JoinMappingId"
                ON "ManualTaskTargets" ("JoinMappingId");
            CREATE TABLE IF NOT EXISTS "ManualTaskExecutions" (
                "Id" uuid NOT NULL CONSTRAINT "PK_ManualTaskExecutions" PRIMARY KEY,
                "ManualTaskId" uuid NOT NULL,
                "StartedAtUtc" timestamp with time zone NOT NULL,
                "CompletedAtUtc" timestamp with time zone NULL,
                "SucceededCount" integer NOT NULL,
                "FailedCount" integer NOT NULL,
                "Status" character varying(16) NOT NULL,
                "Error" character varying(2000) NULL,
                CONSTRAINT "FK_ManualTaskExecutions_ManualTasks_ManualTaskId" FOREIGN KEY ("ManualTaskId") REFERENCES "ManualTasks" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_ManualTaskExecutions_ManualTaskId_StartedAtUtc"
                ON "ManualTaskExecutions" ("ManualTaskId", "StartedAtUtc");
            """,
            cancellationToken);

        // 名称唯一性的最终兜底；旧库已有重复数据时跳过并告警，不阻塞启动。
        await EnsureUniqueIndexAsync(
            db, logger, "Rooms", ["Building", "Floor", "Name"], "IX_Rooms_Building_Floor_Name", cancellationToken);
        await EnsureUniqueIndexAsync(
            db, logger, "ManualTasks", ["Name"], "IX_ManualTasks_Name", cancellationToken);
    }

    private static Task AddSqliteColumnAsync(
        ControlDbContext db,
        HashSet<string> columns,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        if (columns.Contains(column))
        {
            return Task.CompletedTask;
        }

        // 表名、列名与类型均来自代码常量；拼接后以非插值字符串传入，避免 EF 的 SQL 注入分析告警。
        var sql = "ALTER TABLE \"" + table + "\" ADD COLUMN \"" + column + "\" " + definition;
        return db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
    }

    /// <summary>
    /// 为已有表补唯一索引；表或列缺失（旧库结构差异）时直接跳过，
    /// 存在重复数据时跳过并告警，避免升级因历史脏数据失败。
    /// </summary>
    private static async Task EnsureUniqueIndexAsync(
        ControlDbContext db,
        ILogger? logger,
        string table,
        IReadOnlyList<string> columns,
        string indexName,
        CancellationToken cancellationToken)
    {
        var existingColumns = db.Database.IsSqlite()
            ? await ReadSqliteColumnsAsync(db, table, cancellationToken)
            : await ReadPostgresColumnsAsync(db, table, cancellationToken);
        if (!columns.All(column => existingColumns.Contains(column)))
        {
            return;
        }

        var duplicateGroups = await CountDuplicateKeysAsync(db, table, columns, cancellationToken);
        if (duplicateGroups > 0)
        {
            logger?.LogWarning(
                "跳过创建唯一索引 {IndexName}：{Table} 存在 {DuplicateGroups} 组重复数据，清理后重启即可生效。",
                indexName,
                table,
                duplicateGroups);
            return;
        }

        var columnList = string.Join(", ", columns.Select(column => $"\"{column}\""));
        // 索引名与列名来自代码常量；拼接后以非插值字符串传入，避免 EF 的 SQL 注入分析告警。
        var sql = "CREATE UNIQUE INDEX IF NOT EXISTS \""
            + indexName + "\" ON \"" + table + "\" (" + columnList + ")";
        try
        {
            await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        }
        catch (Exception exception) when (exception is SqliteException or PostgresException)
        {
            // 检查与建索引之间可能有并发写入产生重复数据，或当前账号缺少建索引权限；保留启动能力并告警。
            logger?.LogWarning(exception, "创建唯一索引 {IndexName} 失败，本次跳过。", indexName);
        }
    }

    /// <summary>统计指定列组合的重复组数，供唯一索引升级前判断是否可安全创建。</summary>
    private static async Task<int> CountDuplicateKeysAsync(
        ControlDbContext db,
        string table,
        IReadOnlyList<string> columns,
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
            var columnList = string.Join(", ", columns.Select(column => $"\"{column}\""));
            command.CommandText =
                $"SELECT COUNT(*) FROM (SELECT 1 FROM \"{table}\" GROUP BY {columnList} HAVING COUNT(*) > 1) AS \"duplicates\"";
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return Convert.ToInt32(result);
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    /// <summary>读取 PostgreSQL 现有表的列名；表不存在时返回空集合。</summary>
    private static async Task<HashSet<string>> ReadPostgresColumnsAsync(
        ControlDbContext db,
        string table,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @table";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@table";
            parameter.Value = table;
            command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(0));
            }
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }

        return columns;
    }

    private static async Task<HashSet<string>> ReadSqliteColumnsAsync(
        ControlDbContext db,
        string table,
        CancellationToken cancellationToken)
    {
        // 仅在本方法打开连接时负责关闭，避免影响调用方已经打开的事务连接。
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{table}\")";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(1));
            }
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }

        return columns;
    }
}
