// RoomControl API 入口：只保留启动顺序，具体注册、管道与初始化分别见 Startup 目录。
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Services;
using RoomControl.Api.Startup;

// 状态栏展示的 API 版本取自项目文件的 <Version>，与发布包的命名版本互不影响。
var apiVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

var resetAdminPasswordRequested = AdminPasswordResetCommand.IsRequested(args);
var rollbackMediaStorageRequested = args.Any(argument =>
    string.Equals(argument, "--rollback-media-storage", StringComparison.OrdinalIgnoreCase));
if (resetAdminPasswordRequested && rollbackMediaStorageRequested)
{
    Console.Error.WriteLine("不能同时请求管理员密码重置和媒体存储回滚。");
    Environment.ExitCode = 2;
    return;
}

string? resetAdminUsername = null;
if (resetAdminPasswordRequested &&
    !AdminPasswordResetCommand.TryParseArguments(args, out resetAdminUsername, out var argumentError))
{
    Console.Error.WriteLine(argumentError);
    Environment.ExitCode = 2;
    return;
}

// 安装脚本用 --init-database 只初始化数据库与初始管理员，不启动 HTTP 服务。
var initializeDatabaseOnly = args.Any(argument =>
    string.Equals(argument, "--init-database", StringComparison.OrdinalIgnoreCase));

var builder = WebApplication.CreateBuilder(
    resetAdminPasswordRequested || rollbackMediaStorageRequested ? [] : args);
if (initializeDatabaseOnly)
{
    // 一次性数据库初始化不属于运行期服务，强制进程内创建核心库与媒体库，不依赖独立宿主或共享密钥。
    builder.Configuration["MediaHost:Mode"] = MediaHostConfiguration.InProcess;
    builder.Configuration["ControllerGateway:Mode"] = ControllerGatewayConfiguration.InProcess;
}
RoomControlRuntime runtime;
try
{
    runtime = builder.AddRoomControl();
}
// exception：当前捕获并用于诊断的异常对象。
catch (InvalidOperationException exception)
{
    // 配置错误与双实例启动属于可预期运维错误，输出中文原因并返回非零退出码，不打印堆栈。
    Console.Error.WriteLine(exception.Message);
    Environment.ExitCode = 1;
    return;
}

var app = builder.Build();
_ = app.Services.GetService<MediaStorageLock>();
if (rollbackMediaStorageRequested)
{
    try
    {
        if (MediaHostConfiguration.IsRemote(app.Configuration))
            throw new InvalidOperationException("请先停止媒体服务并切换到进程内模式，再执行媒体存储回滚。");
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MediaStorageRollbackService>()
            .RollbackAsync(CancellationToken.None);
        Console.WriteLine("媒体数据库数据已回写核心数据库；现在可以回滚上一版 RoomControl 程序。");
    }
    catch (Exception exception) when (exception is InvalidOperationException or DbUpdateException or SqliteException)
    {
        Console.Error.WriteLine($"媒体存储回滚失败：{exception.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (resetAdminPasswordRequested)
{
    // firstPassword：保存first Password值。
    string? firstPassword;
    // confirmation：保存confirmation值。
    string? confirmation;
    try
    {
        firstPassword = AdminPasswordResetCommand.ReadHiddenPassword("输入新管理员密码（Esc 取消）：");
        if (firstPassword is not null)
        {
            confirmation = AdminPasswordResetCommand.ReadHiddenPassword("再次输入新密码确认：");
        }
        else
        {
            confirmation = null;
        }
    }
    // exception：当前捕获并用于诊断的异常对象。
    catch (InvalidOperationException exception)
    {
        Console.Error.WriteLine(exception.Message);
        Environment.ExitCode = 1;
        return;
    }

    if (firstPassword is null)
    {
        Console.Error.WriteLine("已取消密码重置。");
        Environment.ExitCode = 1;
        return;
    }

    if (confirmation is null)
    {
        Console.Error.WriteLine("已取消密码重置。");
        Environment.ExitCode = 1;
        return;
    }

    if (!string.Equals(firstPassword, confirmation, StringComparison.Ordinal))
    {
        Console.Error.WriteLine("两次输入的密码不一致，未修改账号。");
        Environment.ExitCode = 1;
        return;
    }

    try
    {
        // scope：保存scope值。
        await using var scope = app.Services.CreateAsyncScope();
        // userService：user Service业务服务。
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        if (!userService.ResetAdminPassword(resetAdminUsername!, firstPassword))
        {
            Console.Error.WriteLine($"未找到启用的管理员账号「{resetAdminUsername}」，未修改账号。");
            Environment.ExitCode = 1;
            return;
        }

        Console.WriteLine($"管理员账号「{resetAdminUsername}」的密码已重置；旧会话已失效。");
    }
    // exception：当前捕获并用于诊断的异常对象。
    catch (ArgumentException exception)
    {
        Console.Error.WriteLine(exception.Message);
        Environment.ExitCode = 1;
    }

    return;
}

app.UseRoomControlPipeline(runtime);

// 文档生成只读取端点元数据，不初始化数据库或后台任务。
if (!runtime.IsOpenApiGeneration)
{
    await app.InitializeRoomControlAsync();
}

if (initializeDatabaseOnly)
{
    // 安装阶段完成建库与管理员初始化后立即退出，避免占用端口或启动后台连接。
    return;
}

app.MapRoomControlEndpoints(apiVersion);

await app.RunAsync();

// 供 WebApplicationFactory 集成测试定位入口点。
public partial class Program;
