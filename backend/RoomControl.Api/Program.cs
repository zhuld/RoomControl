// RoomControl API 入口：只保留启动顺序，具体注册、管道与初始化分别见 Startup 目录。
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Services;
using RoomControl.Api.Startup;

// 状态栏展示的 API 版本取自项目文件的 <Version>，与发布包的命名版本互不影响。
var apiVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

// --reset-admin-password 进入交互式改密模式，不启动 HTTP 服务。
var resetAdminPasswordRequested = AdminPasswordResetCommand.IsRequested(args);
// --rollback-media-storage 将媒体库数据回写到核心库后退出，同样不启动服务。
var rollbackMediaStorageRequested = args.Any(argument =>
    string.Equals(argument, "--rollback-media-storage", StringComparison.OrdinalIgnoreCase));
// 两类维护命令互斥，冲突用法按约定返回退出码 2。
if (resetAdminPasswordRequested && rollbackMediaStorageRequested)
{
    Console.Error.WriteLine("不能同时请求管理员密码重置和媒体存储回滚。");
    Environment.ExitCode = 2;
    return;
}

string? resetAdminUsername = null;
// 解析目标管理员用户名；缺少值或携带未知参数都属于用法错误，退出码 2。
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

// 维护命令的参数只由上面的专用解析器消费，不能再交给 WebApplication 配置系统解释。
var builder = WebApplication.CreateBuilder(
    resetAdminPasswordRequested || rollbackMediaStorageRequested ? [] : args);
RoomControlRuntime runtime;
try
{
    runtime = builder.AddRoomControl(initializeDatabaseOnly);
}
catch (InvalidOperationException exception)
{
    // 配置错误与双实例启动属于可预期运维错误，输出中文原因并返回非零退出码，不打印堆栈。
    Console.Error.WriteLine(exception.Message);
    Environment.ExitCode = 1;
    return;
}

var app = builder.Build();
// 立即解析单例以触发媒体库文件锁，即使不监听请求也能阻止其他进程并发访问媒体库。
_ = app.Services.GetService<MediaStorageLock>();
if (rollbackMediaStorageRequested)
{
    try
    {
        // 远程媒体宿主仍独立持有媒体库写入权，必须先停用并切换到进程内模式。
        if (MediaHostConfiguration.IsRemote(app.Configuration))
            throw new InvalidOperationException("请先停止媒体服务并切换到进程内模式，再执行媒体存储回滚。");
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MediaStorageRollbackService>()
            .RollbackAsync(CancellationToken.None);
        Console.WriteLine("媒体数据库数据已回写核心数据库；现在可以回滚上一版 RoomControl 程序。");
    }
    catch (Exception exception) when (exception is InvalidOperationException or DbUpdateException or SqliteException)
    {
        // 回滚失败时保持原库不变，输出原因并以退出码 1 结束。
        Console.Error.WriteLine($"媒体存储回滚失败：{exception.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (resetAdminPasswordRequested)
{
    // 两次输入均隐藏回显，任一环节按 Esc 取消都会得到 null。
    string? firstPassword;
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

    // 两次输入不一致时保留原密码，避免用户误设未知口令。
    if (!string.Equals(firstPassword, confirmation, StringComparison.Ordinal))
    {
        Console.Error.WriteLine("两次输入的密码不一致，未修改账号。");
        Environment.ExitCode = 1;
        return;
    }

    try
    {
        // 独立作用域内解析用户服务；重置密码会轮换安全戳，使旧会话立即失效。
        await using var scope = app.Services.CreateAsyncScope();
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        if (!userService.ResetAdminPassword(resetAdminUsername!, firstPassword))
        {
            Console.Error.WriteLine($"未找到启用的管理员账号「{resetAdminUsername}」，未修改账号。");
            Environment.ExitCode = 1;
            return;
        }

        Console.WriteLine($"管理员账号「{resetAdminUsername}」的密码已重置；旧会话已失效。");
    }
    catch (ArgumentException exception)
    {
        // 密码不符合强度或长度约束时由服务层抛出，参数错误不修改账号。
        Console.Error.WriteLine(exception.Message);
        Environment.ExitCode = 1;
    }

    return;
}

// 按固定安全顺序装配请求管道，必须在端点映射和启动前完成。
app.UseRoomControlPipeline(runtime);

// 文档生成只读取端点元数据，不初始化数据库或后台任务。
if (!runtime.IsOpenApiGeneration)
{
    await app.InitializeRoomControlAsync();
}

if (initializeDatabaseOnly)
{
    // 安装阶段完成建库与管理员初始化后立即以退出码 0 结束，避免占用端口或启动后台连接。
    return;
}

// 初始化成功后才注册 REST、SignalR 与 SPA 端点，避免启动失败时暴露半成品接口。
app.MapRoomControlEndpoints(apiVersion);

await app.RunAsync();

// 供 WebApplicationFactory 集成测试定位入口点。
public partial class Program;
