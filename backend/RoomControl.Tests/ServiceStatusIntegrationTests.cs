using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ServiceStatusIntegrationTests
{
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

    private static Process StartHost(string name, string endpoint, string key, RoomControlApiFactory factory)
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
        start.Environment["Gateway__Endpoint"] = "http://127.0.0.1:1";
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
}
