using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using RoomControl.Api.Data.Migrations;

namespace RoomControl.Api.Data;

/// <summary>
/// 启动时初始化数据库：新库直接应用 EF Core 迁移；旧库先用幂等 DDL 补齐到基线结构，
/// 再把首条迁移登记为已应用，后续版本只执行新增迁移。
/// </summary>
public static class DatabaseInitializer
{
    private const string AnalogSerialJoinValuesMigration = "20261214120000_AddAnalogSerialJoinValues";

    public static async Task InitializeAsync(ControlDbContext db, ILogger logger, CancellationToken cancellationToken)
    {
        var hasMigrationHistory = await HasAppliedMigrationsAsync(db, cancellationToken);
        if (!hasMigrationHistory && await HasLegacySchemaAsync(db, cancellationToken))
        {
            // 旧库由 EnsureCreated 创建且没有迁移历史；先补齐到基线结构，再登记首条迁移。
            await SchemaUpgrader.UpgradeAsync(db, cancellationToken, logger);
            await BaselineLegacyDatabaseAsync(db, logger, cancellationToken);
        }

        await RecoverAnalogSerialJoinValuesMigrationAsync(db, logger, cancellationToken);
        await db.Database.MigrateAsync(cancellationToken);
        await EnableWalAsync(db, cancellationToken);
    }

    private static async Task RecoverAnalogSerialJoinValuesMigrationAsync(
        ControlDbContext db,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!db.Database.GetPendingMigrations().Contains(AnalogSerialJoinValuesMigration))
        {
            return;
        }

        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var readColumns = connection.CreateCommand())
            {
                readColumns.CommandText = "PRAGMA table_info(\"JoinSnapshots\")";
                await using var reader = await readColumns.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    columns.Add(reader.GetString(1));
                }
            }

            // A prior startup may have added one or both columns before migration history was committed.
            if (!columns.Contains("AnalogValue") && !columns.Contains("SerialValue"))
            {
                return;
            }

            if (!columns.Contains("AnalogValue"))
            {
                await using var addAnalog = connection.CreateCommand();
                addAnalog.CommandText = "ALTER TABLE \"JoinSnapshots\" ADD COLUMN \"AnalogValue\" INTEGER NULL";
                await addAnalog.ExecuteNonQueryAsync(cancellationToken);
            }
            if (!columns.Contains("SerialValue"))
            {
                await using var addSerial = connection.CreateCommand();
                addSerial.CommandText = "ALTER TABLE \"JoinSnapshots\" ADD COLUMN \"SerialValue\" TEXT NULL";
                await addSerial.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var recordMigration = connection.CreateCommand();
            recordMigration.CommandText =
                """
                INSERT OR IGNORE INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                VALUES ($migrationId, $productVersion)
                """;
            var migrationId = recordMigration.CreateParameter();
            migrationId.ParameterName = "$migrationId";
            migrationId.Value = AnalogSerialJoinValuesMigration;
            recordMigration.Parameters.Add(migrationId);
            var productVersion = recordMigration.CreateParameter();
            productVersion.ParameterName = "$productVersion";
            productVersion.Value = ProductInfo.GetVersion();
            recordMigration.Parameters.Add(productVersion);
            await recordMigration.ExecuteNonQueryAsync(cancellationToken);
            logger.LogInformation(
                "Recovered migration {Migration} because its schema changes were already present.",
                AnalogSerialJoinValuesMigration);
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task<bool> HasAppliedMigrationsAsync(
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
            await using (var tableCommand = connection.CreateCommand())
            {
                tableCommand.CommandText =
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory'";
                if (Convert.ToInt32(await tableCommand.ExecuteScalarAsync(cancellationToken)) == 0)
                {
                    return false;
                }
            }

            // SQLite 会在准备阶段校验子查询引用的表，必须先确认历史表存在再统计。
            await using var countCommand = connection.CreateCommand();
            countCommand.CommandText = "SELECT COUNT(*) FROM \"__EFMigrationsHistory\"";
            return Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken)) > 0;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task<bool> HasLegacySchemaAsync(ControlDbContext db, CancellationToken cancellationToken)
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
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Rooms'";
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return Convert.ToInt32(result) > 0;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task BaselineLegacyDatabaseAsync(
        ControlDbContext db,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var migrations = db.Database.GetMigrations().ToList();
        if (migrations.Count == 0)
        {
            return;
        }

        var baseline = migrations[0];
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using (var create = connection.CreateCommand())
            {
                create.CommandText =
                    """
                    CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                        "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                        "ProductVersion" TEXT NOT NULL
                    );
                    """;
                await create.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var check = connection.CreateCommand())
            {
                check.CommandText =
                    "SELECT COUNT(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id";
                var parameter = check.CreateParameter();
                parameter.ParameterName = "@id";
                parameter.Value = baseline;
                check.Parameters.Add(parameter);
                if (Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken)) > 0)
                {
                    return;
                }
            }

            await using var insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES (@id, @version)";
            var idParameter = insert.CreateParameter();
            idParameter.ParameterName = "@id";
            idParameter.Value = baseline;
            insert.Parameters.Add(idParameter);
            var versionParameter = insert.CreateParameter();
            versionParameter.ParameterName = "@version";
            versionParameter.Value = ProductInfo.GetVersion();
            insert.Parameters.Add(versionParameter);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }

        logger.LogInformation("Existing database baselined at migration {Migration}.", baseline);
    }

    private static async Task EnableWalAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        // WAL 提升并发读写能力；迁移建库不会自动设置，启动时显式确保一次。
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
