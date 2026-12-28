extern alias mediahost;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;
using RoomControl.Gateway;
using MediaHostMarker = mediahost::RoomControl.Media.Host.MediaHostMarker;

namespace RoomControl.Api.Tests;

[Collection(ApiIntegrationCollection.Name)]
public sealed class MediaHostIntegrationTests
{
    [Fact]
    public async Task RemoteHostServesRecordingsTrashAndBackupWithExclusiveDatabaseOwnership()
    {
        var root = Path.Combine(Path.GetTempPath(), "roomcontrol-media-host-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "media.db");
        var connectionString = $"Data Source={databasePath}";
        var options = new DbContextOptionsBuilder<MediaDbContext>().UseSqlite(connectionString).Options;
        var room = new Room { Name = "Room", Building = "A", Floor = "1" };
        var recording = new CameraRecording
        {
            RoomId = room.Id, Actor = "admin", DirectoryName = "session", StorageRoot = root,
            Status = CameraRecordingStatus.Completed
        };
        var segment = new CameraRecordingSegment { RecordingId = recording.Id, FileName = "video.mp4", SizeBytes = 4 };
        Directory.CreateDirectory(Path.Combine(root, "session"));
        await File.WriteAllBytesAsync(Path.Combine(root, "session", "video.mp4"), [1, 2, 3, 4]);
        await using (var db = new MediaDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Migrations.Add(new MediaStorageMigration { Id = "core-recordings-to-media-v1" });
            db.CameraRecordings.Add(recording);
            db.CameraRecordingSegments.Add(segment);
            await db.SaveChangesAsync();
        }

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings__Media"] = connectionString,
            ["MediaHost__ListenUrl"] = "http://127.0.0.1:5092",
            ["MediaHost__CoreEndpoint"] = "http://127.0.0.1:5000",
            ["MediaHost__SharedKey"] = new string('k', 32),
            ["Camera__MediaMtxApiUrl"] = "http://127.0.0.1:9997",
            ["ROOMCONTROL_SKIP_DOTENV"] = "1"
        };
        var previous = settings.ToDictionary(entry => entry.Key, entry => Environment.GetEnvironmentVariable(entry.Key));
        foreach (var (key, value) in settings)
            Environment.SetEnvironmentVariable(key, value);

        try
        {
            await using var host = new MediaHostFactory(room);
            using var unauthorized = host.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await unauthorized.PostAsJsonAsync("/internal/media/v1/command", new MediaHostCommand("get-retention"))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await unauthorized.GetAsync("/internal/media/v1/status")).StatusCode);
            Assert.Throws<InvalidOperationException>(() => SingleInstanceLock.AcquireDatabase(connectionString));

            var sharedKey = settings["MediaHost__SharedKey"]!;
            using var raw = host.CreateClient();
            var statusUri = new Uri(raw.BaseAddress!, "/internal/media/v1/status");
            using (var signedRequest = new HttpRequestMessage(HttpMethod.Get, statusUri))
            {
                await InternalHttpSignature.SignRequestAsync(signedRequest, sharedKey, CancellationToken.None);
                using var signedResponse = await raw.SendAsync(signedRequest);
                Assert.Equal(HttpStatusCode.OK, signedResponse.StatusCode);
            }
            using (var original = new HttpRequestMessage(HttpMethod.Get, statusUri))
            {
                await InternalHttpSignature.SignRequestAsync(original, sharedKey, CancellationToken.None);
                using var replayRequest = new HttpRequestMessage(HttpMethod.Get, statusUri);
                foreach (var header in new[]
                         {
                             InternalHttpSignature.TimestampHeader,
                             InternalHttpSignature.NonceHeader,
                             InternalHttpSignature.SignatureHeader
                         })
                {
                    replayRequest.Headers.TryAddWithoutValidation(header, original.Headers.GetValues(header));
                }

                using var first = await raw.SendAsync(original);
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
                using var replay = await raw.SendAsync(replayRequest);
                Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
            }
            using (var expiredRequest = new HttpRequestMessage(HttpMethod.Get, statusUri))
            {
                var expiredTimestamp = DateTimeOffset.UtcNow.AddMinutes(-2)
                    .ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                var expiredNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                expiredRequest.Headers.TryAddWithoutValidation(
                    InternalHttpSignature.TimestampHeader, expiredTimestamp);
                expiredRequest.Headers.TryAddWithoutValidation(
                    InternalHttpSignature.NonceHeader, expiredNonce);
                expiredRequest.Headers.TryAddWithoutValidation(
                    InternalHttpSignature.SignatureHeader,
                    InternalHttpSignature.ComputeRequestSignature(
                        Encoding.UTF8.GetBytes(sharedKey),
                        "GET",
                        "/internal/media/v1/status",
                        expiredTimestamp,
                        expiredNonce,
                        InternalHttpSignature.ComputeBodyHash(ReadOnlySpan<byte>.Empty)));
                using var expiredResponse = await raw.SendAsync(expiredRequest);
                Assert.Equal(HttpStatusCode.Unauthorized, expiredResponse.StatusCode);
            }

            using var http = host.CreateDefaultClient(new InternalHttpSignatureHandler(sharedKey));
            using (var statusResponse = await http.GetAsync("/internal/media/v1/status"))
            {
                Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
                using var statusBody = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
                Assert.False(string.IsNullOrWhiteSpace(statusBody.RootElement.GetProperty("version").GetString()));
                Assert.True(statusBody.RootElement.GetProperty("uptimeSeconds").GetInt64() >= 0);
                var mediaDatabase = statusBody.RootElement.GetProperty("mediaDatabase");
                Assert.Equal("ok", mediaDatabase.GetProperty("status").GetString());
                Assert.True(mediaDatabase.GetProperty("sizeBytes").GetInt64() > 0);
            }
            using var coordinator = new MediaOperationCoordinator();
            var remote = new RemoteMediaService(http, coordinator);
            var items = await remote.ListAsync(null, null, null, null, null,
                new RecordingAccess(Guid.NewGuid(), true), CancellationToken.None);
            Assert.Equal(recording.Id, Assert.Single(items).Recording.Id);

            var download = await remote.OpenDownloadAsync(room.Id, recording.Id, segment.Id, false, CancellationToken.None);
            await using (download.Content)
            {
                download.Content.Position = 1;
                var bytes = new byte[2];
                Assert.Equal(2, await download.Content.ReadAsync(bytes));
                Assert.Equal(new byte[] { 2, 3 }, bytes);
            }

            var backupPath = Path.Combine(root, "snapshot.db");
            await remote.SaveSnapshotAsync(backupPath, CancellationToken.None);
            var backupOptions = new DbContextOptionsBuilder<MediaDbContext>().UseSqlite($"Data Source={backupPath}").Options;
            await using (var snapshot = new MediaDbContext(backupOptions))
                Assert.Equal(1, await snapshot.CameraRecordingSegments.CountAsync());

            await remote.DeleteSegmentAsync(room.Id, recording.Id, segment.Id,
                new RecordingAccess(Guid.NewGuid(), true), CancellationToken.None);
            Assert.Single(await remote.ListTrashAsync(new RecordingAccess(Guid.NewGuid(), true), CancellationToken.None));
            var trashedDownload = await remote.OpenTrashDownloadAsync(segment.Id, CancellationToken.None);
            await using (trashedDownload.Content)
            {
                var bytes = new byte[2];
                Assert.Equal(2, await trashedDownload.Content.ReadAsync(bytes));
                Assert.Equal(new byte[] { 1, 2 }, bytes);
            }
            await remote.DeleteTrashAsync(segment.Id, CancellationToken.None);
            Assert.False(File.Exists(Path.Combine(root, "session", "video.mp4")));
        }
        finally
        {
            foreach (var (key, value) in previous)
                Environment.SetEnvironmentVariable(key, value);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class MediaHostFactory(Room room) : WebApplicationFactory<MediaHostMarker>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IMediaRoomCatalog>();
                services.AddSingleton<IMediaRoomCatalog>(new RoomCatalog(room));
                services.AddSingleton<IStartupFilter>(new LoopbackFilter());
            });
        }
    }

    private sealed class RoomCatalog(Room room) : IMediaRoomCatalog
    {
        public Task<Room?> FindAsync(Guid roomId, CancellationToken cancellationToken) =>
            Task.FromResult(room.Id == roomId ? room : null);

        public Task<IReadOnlyList<Room>> FindManyAsync(IEnumerable<Guid> roomIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Room>>(roomIds.Contains(room.Id) ? [room] : []);
    }

    private sealed class LoopbackFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nextMiddleware();
            });
            next(app);
        };
    }
}
