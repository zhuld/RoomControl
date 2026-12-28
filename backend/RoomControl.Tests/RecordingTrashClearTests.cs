using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

/// <summary>验证Recording Trash Clear Tests相关行为及约束。</summary>
/// <summary>验证Recording Trash Clear Tests对应的测试场景及约束。</summary>
/// <summary>验证Recording Trash Clear Tests相关行为及约束。</summary>
/// <summary>验证Recording Trash Clear Tests对应的测试场景及约束。</summary>
[Collection(ApiIntegrationCollection.Name)]
public sealed class RecordingTrashClearTests(RoomControlApiFactory factory) : IClassFixture<RoomControlApiFactory>
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DeleteTrash_RemovesRecordWhenFileOrDirectoryIsMissing(bool clearAll, bool missingDirectory)
    {
        using var admin = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword })).StatusCode);

        var directoryName = Guid.NewGuid().ToString("N");
        if (!missingDirectory)
            Directory.CreateDirectory(Path.Combine(factory.RecordingDirectory, directoryName));
        var item = new TrashedRecordingSegment
        {
            DirectoryName = directoryName,
            StorageRoot = factory.RecordingDirectory,
            FileName = "missing.mp4"
        };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            db.TrashedRecordingSegments.Add(item);
            await db.SaveChangesAsync();
        }

        var url = clearAll ? "/api/camera/recordings/trash" : $"/api/camera/recordings/trash/{item.Id}";
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(url)).StatusCode);

        await using var verify = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        Assert.False(await verify.TrashedRecordingSegments.AnyAsync(entry => entry.Id == item.Id));
    }

    /// <summary>执行Clear Trash_Requires Admin And Preserves Files Still Referenced By Recordings的具体处理。</summary>
    [Fact]
    public async Task ClearTrash_RequiresAdminAndPreservesFilesStillReferencedByRecordings()
    {
        // admin：保存admin值。
        using var admin = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword })).StatusCode);
        // operatorName：保存名称。
        var operatorName = $"trash-op-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
            new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        // op：保存op值。
        using var op = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await op.PostAsJsonAsync("/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);

        // directoryName：目录名称或相对目录路径。
        var directoryName = Guid.NewGuid().ToString("N");
        // directory：本次使用的目录。
        var directory = Path.Combine(factory.RecordingDirectory, directoryName);
        Directory.CreateDirectory(directory);
        // deletedPath：deleted Path文件或目录路径。
        var deletedPath = Path.Combine(directory, "deleted.mp4");
        // sharedPath：shared Path文件或目录路径。
        var sharedPath = Path.Combine(directory, "shared.mp4");
        await File.WriteAllBytesAsync(deletedPath, [1]);
        await File.WriteAllBytesAsync(sharedPath, [2]);
        // room：新创建的 当前关联的教室。
        var room = new Room { Name = $"清空回收站-{Guid.NewGuid():N}" };
        // recording：新创建的 当前录像对象。
        var recording = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = directoryName,
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed
        };
        // deleted：保存deleted值。
        var deleted = new TrashedRecordingSegment
        {
            RoomId = room.Id, RecordingId = recording.Id, DirectoryName = directoryName,
            StorageRoot = factory.RecordingDirectory, FileName = "deleted.mp4"
        };
        // shared：保存shared值。
        var shared = new TrashedRecordingSegment
        {
            RoomId = room.Id, RecordingId = recording.Id, DirectoryName = directoryName,
            StorageRoot = factory.RecordingDirectory, FileName = "shared.mp4"
        };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
        }
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            db.CameraRecordings.Add(recording);
            db.CameraRecordingSegments.Add(new CameraRecordingSegment
            {
                RecordingId = recording.Id, FileName = "shared.mp4"
            });
            db.TrashedRecordingSegments.AddRange(deleted, shared);
            await db.SaveChangesAsync();
        }

        // anonymous：保存anonymous值。
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.True(File.Exists(deletedPath));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.False(File.Exists(deletedPath));
        Assert.True(File.Exists(sharedPath));
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            Assert.False(await db.TrashedRecordingSegments.AnyAsync(item => item.Id == deleted.Id || item.Id == shared.Id));
            Assert.True(await db.CameraRecordingSegments.AnyAsync(item => item.RecordingId == recording.Id));
        }
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
    }

    /// <summary>执行Clear Trash_Failure Leaves Remaining Entries For Retry的具体处理。</summary>
    [Fact]
    public async Task ClearTrash_FailureLeavesRemainingEntriesForRetry()
    {
        // admin：保存admin值。
        using var admin = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword })).StatusCode);
        // directoryName：目录名称或相对目录路径。
        var directoryName = Guid.NewGuid().ToString("N");
        // directory：本次使用的目录。
        var directory = Path.Combine(factory.RecordingDirectory, directoryName);
        Directory.CreateDirectory(directory);
        // path：文件或资源的完整路径。
        var path = Path.Combine(directory, "deleted.mp4");
        await File.WriteAllBytesAsync(path, [1]);
        // first：保存first值。
        var first = new TrashedRecordingSegment
        {
            DirectoryName = directoryName, StorageRoot = factory.RecordingDirectory,
            FileName = "deleted.mp4", DeletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2)
        };
        // invalid：保存invalid值。
        var invalid = new TrashedRecordingSegment
        {
            DirectoryName = directoryName, StorageRoot = factory.RecordingDirectory,
            FileName = "../outside.mp4", DeletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
                         .CreateDbContextAsync())
        {
            db.TrashedRecordingSegments.AddRange(first, invalid);
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.InternalServerError, (await admin.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.False(File.Exists(path));
        // verify：保存verify值。
        await using var verify = await factory.Services.GetRequiredService<IDbContextFactory<MediaDbContext>>()
            .CreateDbContextAsync();
        Assert.False(await verify.TrashedRecordingSegments.AnyAsync(item => item.Id == first.Id));
        Assert.True(await verify.TrashedRecordingSegments.AnyAsync(item => item.Id == invalid.Id));
        await verify.TrashedRecordingSegments.Where(item => item.Id == invalid.Id).ExecuteDeleteAsync();
    }
}
