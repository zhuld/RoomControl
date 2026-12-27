using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Endpoints;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;

namespace RoomControl.Api.Startup;

/// <summary>启动时初始化数据库并恢复后台任务。</summary>
public static class RoomControlBootstrapper
{
    /// <summary>执行初始化Room Control处理。</summary>
    public static async Task InitializeRoomControlAsync(this WebApplication app)
    {
        // scope：保存scope值。
        await using var scope = app.Services.CreateAsyncScope();
        // db：数据库上下文或当前数据库操作句柄。
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        // 已知旧结构升级前生成 SQLite 一致性备份；未知结构仍拒绝启动。
        await DatabaseInitializer.InitializeAsync(db, CancellationToken.None, async cancellationToken =>
        {
            await scope.ServiceProvider.GetRequiredService<BackupService>().CreateAsync(cancellationToken);
        });
        await EndpointHelpers.SeedLocationsAsync(db, CancellationToken.None);

        // 旧库中的摄像头密码是明文；启动时统一转为密文，避免明文长期留在磁盘上。
        var cameraSecretProtector = scope.ServiceProvider.GetRequiredService<ICameraSecretProtector>();
        // roomsWithPassword：保存rooms With Password值。
        var roomsWithPassword = await db.Rooms
            .Where(room => room.CameraPassword != string.Empty)
            .ToListAsync(CancellationToken.None);
        // migratedPasswords：保存migrated Passwords值。
        var migratedPasswords = 0;
        // room：当前循环迭代出的元素。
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

        var remoteMedia = MediaHostConfiguration.IsRemote(app.Configuration);
        if (!remoteMedia)
        {
            var mediaDb = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            await mediaDb.Database.EnsureCreatedAsync(CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<MediaStorageMigrator>()
                .MigrateIfRequiredAsync(CancellationToken.None);
        }

        // 启动时先按保留策略清理一次，避免停机期间积累的过期日志继续留在库中。
        await scope.ServiceProvider.GetRequiredService<AuditLogRetentionService>()
            .PurgeExpiredAsync(CancellationToken.None);
        try
        {
            await scope.ServiceProvider.GetRequiredService<IMediaService>()
                .PurgeExpiredTrashAsync(CancellationToken.None);
        }
        // 独立媒体服务随系统服务并发启动，尚未就绪时跳过本次清理，由定时任务继续处理。
        catch (MediaUnavailableException exception) when (remoteMedia)
        {
            app.Logger.LogWarning(
                exception,
                "Skipped startup recording trash cleanup because the media service is not ready.");
        }
        await scope.ServiceProvider.GetRequiredService<ScheduleService>()
            .RestoreAsync(CancellationToken.None);

        // adminUser：保存admin User值。
        var adminUser = app.Configuration["Authentication:AdminUser"];
        // adminPassword：保存admin Password值。
        var adminPassword = app.Configuration["Authentication:AdminPassword"];
        if (!string.IsNullOrWhiteSpace(adminUser) && !string.IsNullOrWhiteSpace(adminPassword))
        {
            // 初始管理员完全由部署配置提供，不再内置默认账号名。
            scope.ServiceProvider.GetRequiredService<UserService>()
                .EnsureDefaultAdmin(adminUser, adminPassword);
        }
    }
}
