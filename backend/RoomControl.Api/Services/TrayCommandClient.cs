using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RoomControl.Api.Services;

/// <summary>通过命名管道与托盘管理器通信；连接或等待响应超时抛出 TimeoutException。</summary>
public sealed class TrayCommandClient(
    IConfiguration configuration,
    ILogger<TrayCommandClient> logger) : ITrayCommandClient
{
    /// <summary>托盘管理器默认命名管道名称，可通过 ModuleControl:TrayPipeName 覆盖。</summary>
    public const string DefaultPipeName = "RoomControl.Tray.Activate";

    /// <summary>连接托盘管理器命名管道，发送命令并读取单行响应。</summary>
    /// <param name="command">要发送的单行命令文本。</param>
    /// <param name="timeout">连接、写入与读取共用的总超时时间。</param>
    /// <param name="cancellationToken">调用方取消令牌。</param>
    /// <returns>托盘管理器返回的响应行；连接关闭且无数据时为 null。</returns>
    /// <remarks>内部超时统一转换为 <see cref="TimeoutException"/>，调用方主动取消时抛出 <see cref="OperationCanceledException"/>。</remarks>
    public async Task<string?> SendAsync(string command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // 允许配置覆盖默认管道名，去除多余空白。
        var configured = configuration["ModuleControl:TrayPipeName"]?.Trim();
        var pipeName = string.IsNullOrWhiteSpace(configured) ? DefaultPipeName : configured;
        // 连接、写入与读取共用一个链接取消源，由 timeout 控制整体超时。
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutSource.Token);
            // 校验管道服务端确为本机安装目录中的托盘程序，避免低权限进程抢占同名管道伪造响应。
            if (!IsTrustedTrayServer(client))
            {
                throw new IOException("托盘命名管道服务端身份校验失败。");
            }
            // UTF-8 无 BOM 写入单行命令并自动刷新，确保托盘立即收到。
            await using var writer = new StreamWriter(
                client, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };
            await writer.WriteLineAsync(command.AsMemory(), timeoutSource.Token);
            using var reader = new StreamReader(
                client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
            return await reader.ReadLineAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // 仅将内部超时映射为 TimeoutException；调用方主动取消继续抛出 OperationCanceledException。
            logger.LogDebug(exception, "等待托盘管理器响应超时。");
            throw new TimeoutException("等待托盘管理器响应超时。", exception);
        }
    }

    /// <summary>读取命名管道服务端进程 Id，并校验其为安装目录下的 RoomControl.Tray.exe。</summary>
    private static bool IsTrustedTrayServer(NamedPipeClientStream client)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var serverProcessId) || serverProcessId == 0)
            {
                return false;
            }
            // 集成测试中客户端与服务端位于同一测试宿主进程；真实部署中 API 与托盘是不同进程。
            if (serverProcessId == (uint)Environment.ProcessId)
            {
                return true;
            }
            using var process = Process.GetProcessById((int)serverProcessId);
            var serverPath = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(serverPath))
            {
                return false;
            }
            var expectedPath = Path.Combine(AppContext.BaseDirectory, "RoomControl.Tray.exe");
            // 安装部署中托盘固定与 API 同目录；开发环境无托盘可执行文件时退化为进程名校验。
            return File.Exists(expectedPath)
                ? string.Equals(Path.GetFullPath(serverPath), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetFileName(serverPath), "RoomControl.Tray.exe", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
            or NotSupportedException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>读取命名管道服务端进程 Id（Windows）。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
