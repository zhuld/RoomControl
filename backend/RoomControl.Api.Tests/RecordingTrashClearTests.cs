using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

[Collection(ApiIntegrationCollection.Name)]
public sealed class RecordingTrashClearTests(RoomControlApiFactory factory) : IClassFixture<RoomControlApiFactory>
{
    [Fact]
    public async Task ClearTrash_RequiresAdminAndPreservesFilesStillReferencedByRecordings()
    {
        using var admin = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword })).StatusCode);
        var operatorName = $"trash-op-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users",
            new { username = operatorName, password = "operator-pass", role = "operator", isActive = true })).StatusCode);
        using var op = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await op.PostAsJsonAsync("/api/auth/login",
            new { username = operatorName, password = "operator-pass" })).StatusCode);

        var directoryName = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(factory.RecordingDirectory, directoryName);
        Directory.CreateDirectory(directory);
        var deletedPath = Path.Combine(directory, "deleted.mp4");
        var sharedPath = Path.Combine(directory, "shared.mp4");
        await File.WriteAllBytesAsync(deletedPath, [1]);
        await File.WriteAllBytesAsync(sharedPath, [2]);
        var room = new Room { Name = $"清空回收站-{Guid.NewGuid():N}" };
        var recording = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = directoryName,
            StorageRoot = factory.RecordingDirectory, Status = CameraRecordingStatus.Completed
        };
        var deleted = new TrashedRecordingSegment
        {
            RoomId = room.Id, RecordingId = recording.Id, DirectoryName = directoryName,
            StorageRoot = factory.RecordingDirectory, FileName = "deleted.mp4"
        };
        var shared = new TrashedRecordingSegment
        {
            RoomId = room.Id, RecordingId = recording.Id, DirectoryName = directoryName,
            StorageRoot = factory.RecordingDirectory, FileName = "shared.mp4"
        };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            db.Rooms.Add(room);
            db.CameraRecordings.Add(recording);
            db.CameraRecordingSegments.Add(new CameraRecordingSegment
            {
                RecordingId = recording.Id, FileName = "shared.mp4"
            });
            db.TrashedRecordingSegments.AddRange(deleted, shared);
            await db.SaveChangesAsync();
        }

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.True(File.Exists(deletedPath));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.False(File.Exists(deletedPath));
        Assert.True(File.Exists(sharedPath));
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            Assert.False(await db.TrashedRecordingSegments.AnyAsync(item => item.Id == deleted.Id || item.Id == shared.Id));
            Assert.True(await db.CameraRecordingSegments.AnyAsync(item => item.RecordingId == recording.Id));
        }
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
    }

    [Fact]
    public async Task ClearTrash_FailureLeavesRemainingEntriesForRetry()
    {
        using var admin = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword })).StatusCode);
        var directoryName = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(factory.RecordingDirectory, directoryName);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "deleted.mp4");
        await File.WriteAllBytesAsync(path, [1]);
        var first = new TrashedRecordingSegment
        {
            DirectoryName = directoryName, StorageRoot = factory.RecordingDirectory,
            FileName = "deleted.mp4", DeletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2)
        };
        var invalid = new TrashedRecordingSegment
        {
            DirectoryName = directoryName, StorageRoot = factory.RecordingDirectory,
            FileName = "../outside.mp4", DeletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
                         .CreateDbContextAsync())
        {
            db.TrashedRecordingSegments.AddRange(first, invalid);
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.InternalServerError, (await admin.DeleteAsync("/api/camera/recordings/trash")).StatusCode);
        Assert.False(File.Exists(path));
        await using var verify = await factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>()
            .CreateDbContextAsync();
        Assert.False(await verify.TrashedRecordingSegments.AnyAsync(item => item.Id == first.Id));
        Assert.True(await verify.TrashedRecordingSegments.AnyAsync(item => item.Id == invalid.Id));
        await verify.TrashedRecordingSegments.Where(item => item.Id == invalid.Id).ExecuteDeleteAsync();
    }
}
