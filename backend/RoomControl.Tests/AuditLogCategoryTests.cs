using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证请求路径到日志分类的映射：定时任务与手动任务的改动同属「任务」分类。</summary>
public sealed class AuditLogCategoryTests
{
    [Theory]
    [InlineData("/api/manual-tasks", AuditLogCategories.Schedule)]
    [InlineData("/api/manual-tasks/abc", AuditLogCategories.Schedule)]
    [InlineData("/api/manual-tasks/abc/run", AuditLogCategories.Control)]
    [InlineData("/api/schedules", AuditLogCategories.Schedule)]
    [InlineData("/api/schedules/groups/abc/pause", AuditLogCategories.Schedule)]
    [InlineData("/api/joins/abc/pulse", AuditLogCategories.Control)]
    [InlineData("/api/joins/abc/analog", AuditLogCategories.Control)]
    [InlineData("/api/joins/abc/serial", AuditLogCategories.Control)]
    [InlineData("/api/rooms/abc/camera/ptz", AuditLogCategories.Camera)]
    [InlineData("/api/rooms/abc/camera/ptz/presets/1", AuditLogCategories.Camera)]
    [InlineData("/api/rooms/abc/camera/ptz/presets/1/recall", AuditLogCategories.Camera)]
    [InlineData("/api/rooms/abc/camera/whep", AuditLogCategories.Camera)]
    [InlineData("/api/rooms/abc/camera/whep/session", AuditLogCategories.Camera)]
    [InlineData("/api/rooms/abc/cameras/def/whep", AuditLogCategories.Camera)]
    /// <summary>执行解析或确定s Category From Path处理。</summary>
    [InlineData("/api/auth/login", AuditLogCategories.Authentication)]
    /// <summary>执行解析或确定s Category From Path处理。</summary>
    [InlineData("/api/rooms/abc", AuditLogCategories.Configuration)]
    public void ResolvesCategoryFromPath(string path, string expected)
    {
        Assert.Equal(expected, AuditLogMiddleware.GetCategory(path));
    }
}
