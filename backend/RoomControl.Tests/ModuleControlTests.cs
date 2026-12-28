using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证模块控制的 Windows 服务状态解析与托盘管道协议。</summary>
public sealed class ModuleControlTests
{
    [Theory]
    [InlineData(1060, "", "NotInstalled")]
    [InlineData(0, "        STATE              : 1  STOPPED", "Stopped")]
    [InlineData(0, "        STATE              : 4  RUNNING", "Running")]
    [InlineData(0, "        STATE              : 2  START_PENDING", "Pending")]
    [InlineData(0, "        状态               : 3  STOP_PENDING", "Pending")]
    public void ServiceStateParser_MapsScQueryOutput(int exitCode, string output, string expected)
    {
        Assert.Equal(expected, WindowsServiceControl.ParseState(exitCode, output).ToString());
    }

    [Fact]
    public void ServiceStateParser_RejectsUnexpectedOutput()
    {
        Assert.Throws<InvalidOperationException>(() => WindowsServiceControl.ParseState(5, "拒绝访问"));
        Assert.Throws<InvalidOperationException>(() => WindowsServiceControl.ParseState(0, "no state"));
    }

    [Fact]
    public async Task TrayCommandClient_SendsCommandAndReadsResponse()
    {
        var pipeName = "RoomControl.Tests." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
            var command = await reader.ReadLineAsync();
            using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true);
            await writer.WriteLineAsync("ok:" + command);
            await writer.FlushAsync();
        });

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ModuleControl:TrayPipeName"] = pipeName
            })
            .Build();
        var client = new TrayCommandClient(configuration, NullLogger<TrayCommandClient>.Instance);

        var response = await client.SendAsync("module media stop", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal("ok:module media stop", response);
        await serverTask;
    }
}
