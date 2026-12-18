using System.Data;
using Microsoft.EntityFrameworkCore;

namespace RoomControl.Api.Data;

/// <summary>启动时一次性创建数据库结构并按需开启 WAL 模式。</summary>
public static class DatabaseInitializer
{
    public static async Task InitializeAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken);
        await MigrateCameraRtspUrlAsync(db, cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "Users"
            SET "SecurityStamp" = lower(hex(randomblob(16)))
            WHERE "SecurityStamp" IS NULL OR trim("SecurityStamp") = '';
            """, cancellationToken);
        await EnableWalAsync(db, cancellationToken);
    }

    private static async Task MigrateCameraRtspUrlAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            var hasRtspUrl = false;
            await using (var inspect = connection.CreateCommand())
            {
                inspect.CommandText = "PRAGMA table_info('Rooms');";
                await using var reader = await inspect.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (string.Equals(reader.GetString(1), "CameraRtspUrl", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRtspUrl = true;
                        break;
                    }
                }
            }

            if (!hasRtspUrl)
            {
                await using var alter = connection.CreateCommand();
                alter.CommandText =
                    "ALTER TABLE \"Rooms\" ADD COLUMN \"CameraRtspUrl\" TEXT NOT NULL DEFAULT '';";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }

            // 旧版本只保存主机/通道字段；迁移为海康常见 RTSP 路径，不影响原有账号密文。
            await using var migrate = connection.CreateCommand();
            migrate.CommandText = """
                UPDATE "Rooms"
                SET "CameraRtspUrl" = 'rtsp://' || "CameraHost" || ':554/Streaming/Channels/' ||
                    CAST(("CameraChannel" * 100 + "CameraStream") AS TEXT)
                WHERE "CameraHost" <> '' AND "CameraRtspUrl" = '';
                """;
            await migrate.ExecuteNonQueryAsync(cancellationToken);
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
        // WAL 提升并发读写能力；建库不会自动设置，启动时显式确保一次。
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
