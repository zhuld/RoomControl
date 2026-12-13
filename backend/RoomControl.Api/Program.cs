// RoomControl API 入口：只保留启动顺序，具体注册、管道与初始化分别见 Startup 目录。
using RoomControl.Api.Startup;

// 状态栏展示的 API 版本取自项目文件的 <Version>，与发布包的命名版本互不影响。
var apiVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

// 安装脚本用 --init-database 只初始化数据库与初始管理员，不启动 HTTP 服务。
var initializeDatabaseOnly = args.Any(argument =>
    string.Equals(argument, "--init-database", StringComparison.OrdinalIgnoreCase));

var builder = WebApplication.CreateBuilder(args);
RoomControlRuntime runtime;
try
{
    runtime = builder.AddRoomControl();
}
catch (InvalidOperationException exception)
{
    // 配置错误与双实例启动属于可预期运维错误，输出中文原因并返回非零退出码，不打印堆栈。
    Console.Error.WriteLine(exception.Message);
    Environment.ExitCode = 1;
    return;
}

var app = builder.Build();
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
