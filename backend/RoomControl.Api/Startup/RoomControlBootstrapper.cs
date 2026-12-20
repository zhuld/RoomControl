using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Endpoints;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;

namespace RoomControl.Api.Startup;

/// <summary>启动时初始化数据库并恢复后台任务。</summary>
public static class RoomControlBootstrapper
{
    public static async Task InitializeRoomControlAsync(this WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        // 已知旧结构升级前生成 SQLite 一致性备份；未知结构仍拒绝启动。
        await DatabaseInitializer.InitializeAsync(db, CancellationToken.None, async cancellationToken =>
        {
            await scope.ServiceProvider.GetRequiredService<BackupService>().CreateAsync(cancellationToken);
        });
        await EndpointHelpers.SeedLocationsAsync(db, CancellationToken.None);

        // 旧库中的摄像头密码是明文；启动时统一转为密文，避免明文长期留在磁盘上。
        var cameraSecretProtector = scope.ServiceProvider.GetRequiredService<ICameraSecretProtector>();
        var roomsWithPassword = await db.Rooms
            .Where(room => room.CameraPassword != string.Empty)
            .ToListAsync(CancellationToken.None);
        var migratedPasswords = 0;
        foreach (var room in roomsWithPassword)
        {
            if (cameraSecretProtector.IsProtected(room.CameraPassword))
            {
                continue;
            }

            room.CameraPassword = cameraSecretProtector.Protect(room.CameraPassword);
            migratedPasswords++;
        }
        if (migratedPasswords > 0)
        {
            await db.SaveChangesAsync(CancellationToken.None);
            app.Logger.LogInformation(
                "Encrypted {Count} legacy camera credential(s) at startup.",
                migratedPasswords);
        }

        // 启动时先按保留策略清理一次，避免停机期间积累的过期日志继续留在库中。
        await scope.ServiceProvider.GetRequiredService<AuditLogRetentionService>()
            .PurgeExpiredAsync(CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<CameraRecordingService>()
            .PurgeExpiredTrashAsync(CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<ScheduleService>()
            .RestoreAsync(CancellationToken.None);

        var adminUser = app.Configuration["Authentication:AdminUser"];
        var adminPassword = app.Configuration["Authentication:AdminPassword"];
        if (!string.IsNullOrWhiteSpace(adminUser) && !string.IsNullOrWhiteSpace(adminPassword))
        {
            // 初始管理员完全由部署配置提供，不再内置默认账号名。
            scope.ServiceProvider.GetRequiredService<UserService>()
                .EnsureDefaultAdmin(adminUser, adminPassword);
        }
    }
}
