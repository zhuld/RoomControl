using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证启动修复会把旧版摄像头接口记录重新归类为摄像头。</summary>
public sealed class AuditLogCategoryRepairTests
{
    [Fact]
    public async Task RepairLegacyCategories_ReclassifiesCameraRecordsOnly()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ControlDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.AuditLogs.AddRange(
            new AuditLog
            {
                Category = AuditLogCategories.Configuration,
                Action = "POST /api/rooms/{roomId}/camera/whep",
            },
            new AuditLog
            {
                Category = AuditLogCategories.Configuration,
                Action = "DELETE /api/rooms/{roomId}/camera/whep/{sessionId}",
            },
            new AuditLog
            {
                Category = AuditLogCategories.Configuration,
                Action = "POST /api/rooms/{roomId}/camera/ptz",
            },
            new AuditLog
            {
                Category = AuditLogCategories.Authentication,
                Action = "PUT /api/{**path}",
            },
            new AuditLog
            {
                Category = AuditLogCategories.Configuration,
                Action = "PUT /api/buildings/order",
            },
            new AuditLog
            {
                Category = AuditLogCategories.Camera,
                Action = "打开摄像头预览",
            });
        await db.SaveChangesAsync();

        var repaired = await AuditLogCategoryRepair.RepairLegacyCategoriesAsync(db, CancellationToken.None);
        Assert.Equal(3, repaired);

        await using var verify = new ControlDbContext(options);
        var logs = await verify.AuditLogs.AsNoTracking().ToListAsync();
        Assert.Equal(AuditLogCategories.Camera, logs.Single(log => log.Action == "POST /api/rooms/{roomId}/camera/whep").Category);
        Assert.Equal(AuditLogCategories.Camera, logs.Single(log => log.Action == "DELETE /api/rooms/{roomId}/camera/whep/{sessionId}").Category);
        Assert.Equal(AuditLogCategories.Camera, logs.Single(log => log.Action == "POST /api/rooms/{roomId}/camera/ptz").Category);
        // 通配回退路由丢失了原始路径，保持原分类不动。
        Assert.Equal(AuditLogCategories.Authentication, logs.Single(log => log.Action == "PUT /api/{**path}").Category);
        Assert.Equal(AuditLogCategories.Configuration, logs.Single(log => log.Action == "PUT /api/buildings/order").Category);
        Assert.Equal(AuditLogCategories.Camera, logs.Single(log => log.Action == "打开摄像头预览").Category);

        // 重复启动时没有需要修正的记录。
        Assert.Equal(0, await AuditLogCategoryRepair.RepairLegacyCategoriesAsync(verify, CancellationToken.None));
    }
}
