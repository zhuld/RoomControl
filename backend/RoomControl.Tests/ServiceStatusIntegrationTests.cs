using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;
using RoomControl.Gateway;
using RoomControl.Scheduler.Host;

namespace RoomControl.Tests;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ServiceStatusIntegrationTests
{
    [Fact]
    public async Task RemoteScheduler_CommandSenderChecksOnlineAndEnableState()
    {
        using var factory = new RoomControlApiFactory();
        using var api = factory.CreateClient();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        Guid mappingId;
        Guid controllerId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var room = new Room { Name = $"scheduler-{Guid.NewGuid():N}" };
            var controller = new RoomControl.Api.Models.Controller
            {
                Room = room, Name = "scheduler-test", Host = "127.0.0.1",
                Enabled = false, IsOnline = true
            };
            var mapping = new JoinMapping
            {
                Controller = controller, Name = "test", Kind = JoinKind.Digital,
                SendJoinNumber = 1, StateJoinNumber = 2, EnableJoinNumber = 3
            };
            db.JoinMappings.Add(mapping);
            await db.SaveChangesAsync();
            mappingId = mapping.Id;
            controllerId = controller.Id;
        }

        using var handler = new CommandHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1/") };
        var sender = new SchedulerHostCommandSender(http, dbFactory);
        await Assert.ThrowsAsync<ConflictException>(() =>
            sender.SendDigitalPulseAsync(mappingId, true, CancellationToken.None));
        await sender.SendDigitalPulseAsync(mappingId, false, CancellationToken.None);
        Assert.Equal(1, handler.Count);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.JoinSnapshots.Add(new JoinSnapshot
            {
                ControllerId = controllerId, Kind = JoinKind.Digital, JoinNumber = 3,
                DigitalValue = true, LastReportedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        await sender.SendDigitalPulseAsync(mappingId, true, CancellationToken.None);
        Assert.Equal(2, handler.Count);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var controller = await db.Controllers.SingleAsync(item => item.Id == controllerId);
            controller.IsOnline = false;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ControllerUnavailableException>(() =>
            sender.SendDigitalPulseAsync(mappingId, false, CancellationToken.None));
        Assert.Equal(2, handler.Count);
    }

    [Fact]
    public async Task RemoteScheduler_UnavailableDuringChange_PreservesSchedule()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        listener.Stop();

        using var factory = new RoomControlApiFactory();
        factory.UseRemoteScheduler(endpoint, new string('s', 32));
        using var api = factory.CreateClient();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        Guid mappingId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var room = new Room { Name = $"scheduler-{Guid.NewGuid():N}" };
            var controller = new RoomControl.Api.Models.Controller
            {
                Room = room, Name = "scheduler-test", Host = "127.0.0.1", Enabled = false
            };
            var mapping = new JoinMapping
            {
                Controller = controller, Name = "test", Kind = JoinKind.Digital,
                SendJoinNumber = 1, StateJoinNumber = 2
            };
            db.JoinMappings.Add(mapping);
            await db.SaveChangesAsync();
            mappingId = mapping.Id;
        }

        var schedule = Assert.Single(await factory.Services.GetRequiredService<ScheduleService>()
            .CreateGroupAsync([mappingId], $"scheduler-{Guid.NewGuid():N}", ScheduleKind.Weekly,
                null, 1, TimeSpan.Zero, CancellationToken.None));
        await using var verify = await dbFactory.CreateDbContextAsync();
        Assert.True(await verify.Schedules.AnyAsync(item => item.Id == schedule.Id && item.Enabled));
    }

    [Fact]
    public async Task RemoteScheduler_RunOnceSerializesCommandsAndKeepsSchedule()
    {
        var key = new string('s', 32);
        var commands = new ConcurrentQueue<(Guid ControllerId, int JoinNumber)>();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatewayBuilder = WebApplication.CreateSlimBuilder();
        gatewayBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var gateway = gatewayBuilder.Build();
        gateway.UseInternalRequestAuthentication("/internal", key);
        gateway.MapPost("/internal/v1/controllers/{controllerId:guid}/pulse", async (
            Guid controllerId, HttpContext context) =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            commands.Enqueue((controllerId, body.RootElement.GetProperty("joinNumber").GetInt32()));
            await releaseFirst.Task.WaitAsync(context.RequestAborted);
            return Results.NoContent();
        });
        await gateway.StartAsync();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        listener.Stop();

        using var factory = new RoomControlApiFactory();
        factory.UseRemoteScheduler(endpoint, key);
        using var api = factory.CreateClient();
        using var scheduler = StartHost("Scheduler", endpoint, key, factory, gateway.Urls.Single());
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var health = new HttpClient();
            await WaitForHostAsync(scheduler, endpoint, health, timeout.Token);

            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            Guid mappingId;
            Guid controllerId;
            await using (var db = await dbFactory.CreateDbContextAsync(timeout.Token))
            {
                var room = new Room { Name = $"scheduler-{Guid.NewGuid():N}" };
                var controller = new RoomControl.Api.Models.Controller
                {
                    Room = room,
                    Name = "scheduler-test",
                    Host = "127.0.0.1",
                    Enabled = false,
                    IsOnline = true
                };
                var mapping = new JoinMapping
                {
                    Controller = controller,
                    Name = "test",
                    Kind = JoinKind.Digital,
                    SendJoinNumber = 7,
                    StateJoinNumber = 8
                };
                db.JoinMappings.Add(mapping);
                await db.SaveChangesAsync(timeout.Token);
                mappingId = mapping.Id;
                controllerId = controller.Id;
            }

            var service = factory.Services.GetRequiredService<ScheduleService>();
            var schedule = Assert.Single(await service.CreateGroupAsync(
                [mappingId], $"scheduler-{Guid.NewGuid():N}", ScheduleKind.Weekly,
                null, 1, TimeSpan.Zero, timeout.Token));
            Assert.Equal(1, await service.RunGroupOnceAsync(schedule.GroupId!.Value, timeout.Token));
            while (commands.IsEmpty)
            {
                await Task.Delay(50, timeout.Token);
            }
            Assert.Equal(1, await service.RunGroupOnceAsync(schedule.GroupId.Value, timeout.Token));
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
            Assert.Single(commands);
            releaseFirst.SetResult();

            ScheduleExecution[] executions = [];
            while (!timeout.IsCancellationRequested)
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                executions = await db.ScheduleExecutions.AsNoTracking()
                    .Where(item => item.ScheduleId == schedule.Id && item.CompletedAtUtc != null).ToArrayAsync();
                if (executions.Length == 2) break;
                await Task.Delay(100);
            }

            Assert.Equal(2, executions.Length);
            Assert.All(executions, execution => Assert.True(execution.Status == "Succeeded", execution.Error));
            Assert.Equal(new[] { (controllerId, 7), (controllerId, 7) }, commands.ToArray());
            await using var verify = await dbFactory.CreateDbContextAsync();
            var stored = await verify.Schedules.AsNoTracking().SingleAsync(item => item.Id == schedule.Id);
            Assert.True(stored.Enabled);
            Assert.Equal(schedule.NextRunAtUtc, stored.NextRunAtUtc);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await StopAsync(scheduler);
            await gateway.StopAsync();
        }
    }

    [Fact]
    public async Task RemoteScheduler_ExecutesNewNearTermSchedule()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        listener.Stop();

        var key = new string('s', 32);
        using var factory = new RoomControlApiFactory();
        factory.UseRemoteScheduler(endpoint, key);
        using var api = factory.CreateClient();
        using var scheduler = StartHost("Scheduler", endpoint, key, factory);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var health = new HttpClient();
            await WaitForHostAsync(scheduler, endpoint, health, timeout.Token);
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);

            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ControlDbContext>>();
            Guid mappingId;
            await using (var db = await dbFactory.CreateDbContextAsync(timeout.Token))
            {
                var room = new Room { Name = $"scheduler-{Guid.NewGuid():N}" };
                var controller = new RoomControl.Api.Models.Controller
                {
                    Room = room,
                    Name = "scheduler-test",
                    Host = "127.0.0.1",
                    Enabled = false
                };
                var mapping = new JoinMapping
                {
                    Controller = controller,
                    Name = "test",
                    Kind = JoinKind.Digital,
                    SendJoinNumber = 1,
                    StateJoinNumber = 2
                };
                db.JoinMappings.Add(mapping);
                await db.SaveChangesAsync(timeout.Token);
                mappingId = mapping.Id;
            }

            var schedules = await factory.Services.GetRequiredService<ScheduleService>().CreateGroupAsync(
                [mappingId], $"scheduler-{Guid.NewGuid():N}", ScheduleKind.Once,
                DateTimeOffset.UtcNow.AddSeconds(6), 0, TimeSpan.Zero, timeout.Token);
            var scheduleId = Assert.Single(schedules).Id;
            ScheduleExecution? execution = null;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
            while (!deadline.IsCancellationRequested)
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                execution = await db.ScheduleExecutions.AsNoTracking()
                    .FirstOrDefaultAsync(item => item.ScheduleId == scheduleId && item.CompletedAtUtc != null);
                if (execution is not null) break;
                await Task.Delay(100);
            }

            Assert.NotNull(execution);
            Assert.Equal("Failed", execution.Status);
            Assert.Equal("教室中控离线，无法下发指令。", execution.Error);
        }
        finally
        {
            await StopAsync(scheduler);
        }
    }

    [Fact]
    public async Task RemoteHosts_ReportAvailabilityAndTheirOwnVersions()
    {
        using var realtimePort = new TcpListener(IPAddress.Loopback, 0);
        using var schedulerPort = new TcpListener(IPAddress.Loopback, 0);
        realtimePort.Start();
        schedulerPort.Start();
        var realtimeUrl = $"http://127.0.0.1:{((IPEndPoint)realtimePort.LocalEndpoint).Port}";
        var schedulerUrl = $"http://127.0.0.1:{((IPEndPoint)schedulerPort.LocalEndpoint).Port}";
        realtimePort.Stop();
        schedulerPort.Stop();

        var key = new string('s', 32);
        using var factory = new RoomControlApiFactory();
        factory.UseRemoteRealtime(realtimeUrl, key);
        factory.UseRemoteScheduler(schedulerUrl, key);
        using var admin = factory.CreateClient();
        using var login = await admin.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = RoomControlApiFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);

        using (var unavailable = JsonDocument.Parse(await admin.GetStringAsync("/api/system/status")))
        {
            AssertService(unavailable.RootElement, "realtime", "unavailable");
            AssertService(unavailable.RootElement, "scheduler", "unavailable");
        }

        using var realtime = StartHost("Realtime", realtimeUrl, key, factory);
        Process? scheduler = null;
        try
        {
            scheduler = StartHost("Scheduler", schedulerUrl, key, factory);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var health = new HttpClient();
            await WaitForHostAsync(realtime, realtimeUrl, health, timeout.Token);
            await WaitForHostAsync(scheduler, schedulerUrl, health, timeout.Token);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await health.GetAsync($"{realtimeUrl}/internal/realtime/v1/status", timeout.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await health.GetAsync($"{schedulerUrl}/internal/scheduler/v1/status", timeout.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await health.PostAsync($"{schedulerUrl}/internal/scheduler/v1/reconcile", null, timeout.Token)).StatusCode);

            using (var running = JsonDocument.Parse(await admin.GetStringAsync("/api/system/status")))
            {
                AssertService(running.RootElement, "realtime", "ok");
                AssertService(running.RootElement, "scheduler", "ok");
            }

            await StopAsync(scheduler);
            using var partial = JsonDocument.Parse(await admin.GetStringAsync("/api/system/status"));
            AssertService(partial.RootElement, "realtime", "ok");
            AssertService(partial.RootElement, "scheduler", "unavailable");
        }
        finally
        {
            await StopAsync(realtime);
            if (scheduler is not null)
            {
                await StopAsync(scheduler);
                scheduler.Dispose();
            }
        }
    }

    private static void AssertService(JsonElement root, string name, string expectedStatus)
    {
        var service = root.GetProperty(name);
        Assert.Equal("Remote", service.GetProperty("mode").GetString());
        Assert.Equal(expectedStatus, service.GetProperty("status").GetString());
        if (expectedStatus == "ok")
        {
            Assert.False(string.IsNullOrWhiteSpace(service.GetProperty("version").GetString()));
            Assert.True(service.GetProperty("uptimeSeconds").GetInt64() >= 0);
            Assert.Equal(JsonValueKind.Null, service.GetProperty("detail").ValueKind);
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, service.GetProperty("version").ValueKind);
            Assert.Equal(JsonValueKind.Null, service.GetProperty("uptimeSeconds").ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(service.GetProperty("detail").GetString()));
        }
    }

    private static Process StartHost(
        string name, string endpoint, string key, RoomControlApiFactory factory, string? gatewayEndpoint = null)
    {
        var backend = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        var dll = Path.Combine(backend, $"RoomControl.{name}.Host", "bin", configuration, "net10.0",
            $"RoomControl.{name}.Host.dll");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(dll);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ROOMCONTROL_SKIP_DOTENV"] = "1";
        start.Environment[$"{name}Host__ListenUrl"] = endpoint;
        start.Environment[$"{name}Host__SharedKey"] = key;
        start.Environment["SchedulerHost__Mode"] = "InProcess";
        start.Environment["Gateway__Endpoint"] = gatewayEndpoint ?? "http://127.0.0.1:1";
        start.Environment["Gateway__SharedKey"] = key;
        start.Environment["ConnectionStrings__RoomControl"] = $"Data Source={factory.DatabasePath}";
        start.Environment["DataProtection__KeysPath"] = factory.KeysDirectory;
        var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start {name} host.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task WaitForHostAsync(Process process, string endpoint, HttpClient client, CancellationToken token)
    {
        while (true)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"Host at {endpoint} exited with code {process.ExitCode}.");
            try
            {
                using var response = await client.GetAsync($"{endpoint}/health/live", token);
                if (response.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(100, token);
            }
        }
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    private sealed class CommandHandler : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }
}
