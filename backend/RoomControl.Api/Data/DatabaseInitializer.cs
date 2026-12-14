using System.Data;
using Microsoft.EntityFrameworkCore;

namespace RoomControl.Api.Data;

/// <summary>启动时一次性创建数据库结构并按需开启 WAL 模式。</summary>
public static class DatabaseInitializer
{
    public static async Task InitializeAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken);
        await EnableWalAsync(db, cancellationToken);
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
