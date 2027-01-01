using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Endpoints;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;

namespace RoomControl.Api.Startup;

/// <summary>启动时初始化数据库并恢复后台任务。</summary>
public static class RoomControlBootstrapper
{
    /// <summary>启动时建库或升级旧结构、迁移摄像头凭据、清理过期数据、恢复定时任务并确保初始管理员存在。</summary>
    /// <param name="app">已完成依赖注入注册的 Web 应用实例。</param>
    /// <returns>全部初始化步骤完成后的任务。</returns>
    public static async Task InitializeRoomControlAsync(this WebApplication app)
    {
        // 初始化与旧数据迁移共用同一作用域，复用一组 DbContext 和业务服务。
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        // 已知旧结构升级前生成 SQLite 一致性备份；未知结构仍拒绝启动。
        await DatabaseInitializer.InitializeAsync(db, CancellationToken.None, async cancellationToken =>
        {
            await scope.ServiceProvider.GetRequiredService<BackupService>().CreateAsync(cancellationToken);
        });
        // 旧版审计记录可能保存接口模板且分类与当前规则不一致，启动时按当前规则修正分类。
        var reclassifiedAuditLogs = await AuditLogCategoryRepair.RepairLegacyCategoriesAsync(db, CancellationToken.None);
        if (reclassifiedAuditLogs > 0)
        {
            app.Logger.LogInformation(
                "Reclassified {Count} legacy audit log record(s) at startup.",
                reclassifiedAuditLogs);
        }
        await LocationSeeder.SeedLocationsAsync(db, CancellationToken.None);

        // 旧库中的摄像头密码是明文；启动时统一转为密文，避免明文长期留在磁盘上。
        var cameraSecretProtector = scope.ServiceProvider.GetRequiredService<ICameraSecretProtector>();
        // 仅加载已填写密码的教室，逐条判断是否需要从明文迁移为密文。
        var roomsWithPassword = await db.Rooms
            .Where(room => room.CameraPassword != string.Empty)
            .ToListAsync(CancellationToken.None);
        // 统计本次实际迁移的数量，只有存在明文时才写库。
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
        // 多摄像头表同样兼容旧版明文密码，启动时一并转为密文。
        var camerasWithPassword = await db.RoomCameras
            .Where(camera => camera.Password != string.Empty)
            .ToListAsync(CancellationToken.None);
        foreach (var camera in camerasWithPassword)
        {
            if (cameraSecretProtector.IsProtected(camera.Password))
            {
                continue;
            }

            camera.Password = cameraSecretProtector.Protect(camera.Password);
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
            // 进程内媒体模式由 API 进程负责创建媒体库并迁移旧录像存储目录。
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

        // 初始管理员完全由部署配置提供；任一项为空时跳过，避免产生默认凭据。
        var adminUser = app.Configuration["Authentication:AdminUser"];
        var adminPassword = app.Configuration["Authentication:AdminPassword"];
        if (!string.IsNullOrWhiteSpace(adminUser) && !string.IsNullOrWhiteSpace(adminPassword))
        {
            // 仅在数据库完全没有账号时创建初始管理员，后续启动不会覆盖已修改的密码。
            scope.ServiceProvider.GetRequiredService<UserService>()
                .EnsureDefaultAdmin(adminUser, adminPassword);
        }
    }
}
