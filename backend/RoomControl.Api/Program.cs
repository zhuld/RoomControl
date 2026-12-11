// RoomControl API 入口：配置数据库、认证、限流与后台服务，并注册全部 REST 端点与 SignalR Hub。
// 端点按 品牌 → 位置 → 教室 → 中控 → 控制点 → 自动任务 → 日志 排列；字段约束与响应示例见 docs/api.md。
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Quartz;
using Serilog;
using Serilog.Events;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Endpoints;
using RoomControl.Api.Hubs;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

// 状态栏展示的 API 版本取自项目文件的 <Version>，与发布包的命名版本互不影响。
var apiVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

// 安装脚本用 --init-database 只初始化数据库与初始管理员，不启动 HTTP 服务。
var initializeDatabaseOnly = args.Any(argument =>
    string.Equals(argument, "--init-database", StringComparison.OrdinalIgnoreCase));

var builder = WebApplication.CreateBuilder(args);
// 以 Windows 服务运行时自动切换内容根目录与生命周期；普通进程启动不受影响。
builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl");
// 所有接口均为小体积 JSON；限制请求体大小，避免超长正文占用内存和 CPU。
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);

// 结构化日志：控制台供托盘捕获，滚动文件写入数据目录；目录不可写时降级为仅控制台。
var logDirectory = LogPaths.ResolveDirectory(builder.Configuration);
var logDirectoryReady = LogPaths.TryPrepareDirectory(logDirectory);
builder.Host.UseSerilog((_, services, loggerConfiguration) =>
{
    loggerConfiguration
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Application", "RoomControl.Api")
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
        .WriteTo.Console();
    if (logDirectoryReady)
    {
        loggerConfiguration.WriteTo.File(
            Path.Combine(logDirectory, "api-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            fileSizeLimitBytes: 20 * 1024 * 1024,
            rollOnFileSizeLimit: true,
            shared: true);
    }
});

// 配置错误在启动阶段直接失败，避免部署完成后才在首个请求上暴露。
StartupConfigurationValidator.Validate(builder.Configuration, builder.Environment);
var siteTimeZone = new SiteTimeZone(builder.Configuration);
// 单实例约束：同一 SQLite 文件只允许一个 API 进程，避免定时任务与设备连接重复执行。
SingleInstanceLock singleInstanceLock;
try
{
    singleInstanceLock = SingleInstanceLock.Acquire(builder.Configuration);
}
catch (InvalidOperationException exception)
{
    // 双实例启动属于可预期运维错误，输出中文原因并返回非零退出码，不打印堆栈。
    Console.Error.WriteLine(exception.Message);
    Environment.ExitCode = 1;
    return;
}
builder.Services.AddSingleton(singleInstanceLock);

// Cookie 与摄像头密码都依赖 Data Protection；密钥环必须持久化到可写目录，否则重启会丢失会话和密文。
var dataProtectionKeys = StartupConfigurationValidator.PrepareKeysDirectory(builder.Configuration);
builder.Services.AddDataProtection()
    .SetApplicationName("RoomControl")
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys));

var connectionString = builder.Configuration.GetConnectionString("RoomControl")!;

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
// 平台只使用 SQLite：单站点内网部署无需额外数据库服务，模型与迁移均可按 SQLite 优化。
builder.Services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connectionString));
// Cookie 在每次请求时重新核验账号状态和角色，使管理员变更立即生效。
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "RoomControl.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        // 局域网 HTTP 部署必须保留 SameAsRequest，否则浏览器不会回传 Cookie；
        // 反向代理终止 TLS 时，已启用的 ForwardedHeaders 会让请求显示为 HTTPS，从而自动带上 Secure。
        // 需要强制会话仅经 HTTPS 传输时设置 Authentication__RequireHttps=true。
        options.Cookie.SecurePolicy = builder.Configuration.GetValue("Authentication:RequireHttps", false)
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            var username = context.Principal?.Identity?.Name;
            var session = string.IsNullOrWhiteSpace(username)
                ? null
                : context.HttpContext.RequestServices.GetRequiredService<UserService>().GetActiveSession(username);
            if (session is null)
            {
                // 账号被删除或禁用后立即失效，不再等待 Cookie 自然过期。
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }

            var roleName = session.Value.Role.ToName();
            var cookieStamp = context.Principal?.FindFirst(UserService.SecurityStampClaimType)?.Value;
            // 密码被修改或重置后安全戳会变化，旧 Cookie 立即失效，避免被盗会话继续使用。
            if (!string.IsNullOrEmpty(session.Value.SecurityStamp) &&
                !string.Equals(cookieStamp, session.Value.SecurityStamp, StringComparison.Ordinal))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }

            if (context.Principal?.FindFirst(ClaimTypes.Role)?.Value == roleName && cookieStamp is not null)
            {
                return;
            }

            // 角色被管理员调整后同步到当前 Cookie，避免旧权限继续生效。
            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, username!),
                    new Claim(ClaimTypes.Role, roleName),
                    new Claim(UserService.SecurityStampClaimType, session.Value.SecurityStamp),
                ],
                CookieAuthenticationDefaults.AuthenticationScheme,
                ClaimTypes.Name,
                ClaimTypes.Role);
            context.ReplacePrincipal(new ClaimsPrincipal(identity));
            context.ShouldRenew = true;
        };
    });
builder.Services.AddSignalR();
// 从端点元数据生成机器可读契约，避免接口文档只能靠手写维护。
builder.Services.AddOpenApi();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // 仅信任默认的本机代理（KnownNetworks/KnownProxies 默认包含 loopback），
    // 反向代理终止 TLS 时据此识别原始协议、主机与客户端 IP；远程代理需显式配置 KnownProxies。
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
});
// 登录与登录账号列表分别限流，避免公开入口被高频枚举或尝试。
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    options.AddPolicy("accounts", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    // 其余 API 端点统一限流，防止公开接口被高频枚举或滥用导致拒绝服务。
    options.AddPolicy("api", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});
// 注册后台基础设施及业务服务；控制器连接服务同时作为托管后台任务运行。
builder.Services.AddQuartz(quartz =>
{
    var auditLogCleanupJobKey = new JobKey("audit-log-cleanup");
    quartz.AddJob<AuditLogCleanupJob>(options => options.WithIdentity(auditLogCleanupJobKey));
    // 每日凌晨 3 点（站点时区）按保留天数清理过期日志，避免审计表无限增长。
    quartz.AddTrigger(options => options
        .ForJob(auditLogCleanupJobKey)
        .WithIdentity("audit-log-cleanup-trigger")
        .WithCronSchedule("0 0 3 * * ?", schedule => schedule.InTimeZone(siteTimeZone.TimeZone)));

    // 每日凌晨 2 点（站点时区）生成一致性备份，按保留份数自动清理旧文件。
    var backupJobKey = new JobKey("database-backup");
    quartz.AddJob<BackupJob>(options => options.WithIdentity(backupJobKey));
    quartz.AddTrigger(options => options
        .ForJob(backupJobKey)
        .WithIdentity("database-backup-trigger")
        .WithCronSchedule("0 0 2 * * ?", schedule => schedule.InTimeZone(siteTimeZone.TimeZone)));
});
builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(siteTimeZone);
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddScoped<UserService>();
builder.Services.AddSingleton<AuditLogWriter>();
builder.Services.AddSingleton<AuditLogRetentionService>();
builder.Services.AddScoped<AuditLogTargetResolver>();
builder.Services.AddSingleton<IControllerAdapterFactory, ControllerAdapterFactory>();
builder.Services.AddSingleton<ICameraSecretProtector, CameraSecretProtector>();
builder.Services.AddSingleton<RoomControlDiagnostics>();
builder.Services.AddSingleton<BackupService>();
builder.Services.AddSingleton<ControllerStateStore>();
builder.Services.AddSingleton<JoinStatePipeline>();
builder.Services.AddSingleton<ControllerTrafficMonitor>();
builder.Services.AddSingleton<ControllerConnectionService>();
// 摄像头预览是长连接，客户端复用同一个 HttpClient。
builder.Services.AddSingleton<HikvisionCameraClient>();
builder.Services.AddSingleton<CameraStreamHub>();
builder.Services.AddSingleton<IControlCommandSender>(services =>
    services.GetRequiredService<ControllerConnectionService>());
builder.Services.AddHostedService(services => services.GetRequiredService<JoinStatePipeline>());
builder.Services.AddHostedService(services => services.GetRequiredService<ControllerConnectionService>());
builder.Services.AddHostedService(services => services.GetRequiredService<ControllerTrafficMonitor>());
builder.Services.AddSingleton<ScheduleService>();
builder.Services.AddSingleton<ManualTaskService>();
builder.Services.AddSingleton<ConfigTransferService>();

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireClaim(ClaimTypes.Role, UserRoleExtensions.AdminName));
    options.AddPolicy("OperatorOrAdmin", policy => policy.RequireAssertion(ctx =>
        ctx.User.IsInRole(UserRoleExtensions.AdminName) || ctx.User.IsInRole(UserRoleExtensions.OperatorName)));
});

var app = builder.Build();

if (!logDirectoryReady)
{
    app.Logger.LogWarning(
        "日志目录 {LogDirectory} 不可写，本次仅输出到控制台。",
        logDirectory);
}

// 先解析可信代理头，后续限流和 Cookie 安全策略才能读取原始客户端信息。
app.UseForwardedHeaders();
// 关联 ID 必须在请求日志之前注入，异常与审计日志会复用同一个标识。
app.UseMiddleware<RequestIdMiddleware>();
app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";
    // 托盘每 5 秒轮询 /health，降到 Debug 避免日志被探针刷满；异常仍按 Error 记录。
    options.GetLevel = (httpContext, _, exception) =>
        exception is not null
            ? LogEventLevel.Error
            : httpContext.Request.Path.StartsWithSegments("/health")
                ? LogEventLevel.Debug
                : LogEventLevel.Information;
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        diagnosticContext.Set("RequestId", httpContext.TraceIdentifier);
        diagnosticContext.Set("User", httpContext.User.Identity?.Name ?? "anonymous");
    };
});

// 配置文件包含 Logo 与全部教室，可能超过全局 1 MB 的请求体上限；
// 必须在端点绑定请求体之前放宽限制，因此放在中间件而不是端点过滤器里。
app.UseWhen(
    context => context.Request.Path.Equals("/api/config/import", StringComparison.OrdinalIgnoreCase),
    branch => branch.Use(async (context, next) =>
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = 16 * 1024 * 1024;
        }
        await next();
    }));

// 统一附加安全响应头；页面不嵌入 iframe，也不依赖外部引荐来源。
// 通过 OnStarting 写入，确保异常处理清空响应后仍会带上这些头。
var allowAnyWebSocket = builder.Configuration.GetValue("Security:AllowAnyWebSocket", false);
var allowedConnectSources = builder.Configuration.GetSection("Security:AllowedConnectSources").Get<string[]>() ?? [];
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        // 跨源隔离：页面、脚本与接口都不应被外部文档嵌入或跨源读取。
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["X-Permitted-Cross-Domain-Policies"] = "none";
        // 前端由同源静态资源构成，SignalR 走同源 WebSocket；默认只允许同源连接，
        // 避免 CSP 形同虚设地放行任意 ws/wss 主机。特殊代理场景可用配置显式放宽。
        headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' blob:; " +
            $"connect-src {BuildConnectSources(context)}; " +
            "object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        // 仅在 TLS 终止后的请求上声明 HSTS，纯 HTTP 局域网部署保持兼容。
        if (context.Request.IsHttps)
        {
            headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        }
        // API 返回账号、状态与日志数据，禁止中间缓存保存。
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            headers["Cache-Control"] = "no-store";
        }
        return Task.CompletedTask;
    });
    await next();
});

// connect-src 只放行同源与当前主机的 WebSocket，其余来源需通过配置显式添加。
string BuildConnectSources(HttpContext context)
{
    if (allowAnyWebSocket)
    {
        return "'self' ws: wss:";
    }

    var sources = new List<string> { "'self'" };
    var host = context.Request.Host.Value;
    if (!string.IsNullOrWhiteSpace(host))
    {
        var scheme = context.Request.IsHttps ? "wss" : "ws";
        sources.Add($"{scheme}://{host}");
    }
    sources.AddRange(
        allowedConnectSources
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim()));
    return string.Join(' ', sources.Distinct(StringComparer.OrdinalIgnoreCase));
}

// 浏览器会为跨站 API/Hub 请求带上 Origin。与站点不一致时直接拒绝，
// 作为 SameSite=Strict Cookie 之外的 CSRF 纵深；非浏览器客户端未带 Origin 时保持兼容。
var allowedOrigins = builder.Configuration.GetSection("Security:AllowedOrigins").Get<string[]>() ?? [];
app.Use(async (context, next) =>
{
    var origin = context.Request.Headers["Origin"].ToString().TrimEnd('/');
    var isApiOrHub = context.Request.Path.StartsWithSegments("/api") ||
        context.Request.Path.StartsWithSegments("/hubs");
    if (origin.Length > 0 && isApiOrHub)
    {
        var expected = $"{context.Request.Scheme}://{context.Request.Host}".TrimEnd('/');
        var isAllowed = string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase) ||
            allowedOrigins.Any(item => string.Equals(item.TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase));
        if (!isAllowed)
        {
            await Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Request origin not allowed",
                detail: "请求来源与站点不一致，已拒绝该操作。").ExecuteAsync(context);
            return;
        }
    }

    await next();
});

app.UseRateLimiter();

app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (statusCode, title) = exception switch
    {
        KeyNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
        // 请求体读取失败（格式错误或超过大小上限）由框架以 BadHttpRequestException 抛出。
        BadHttpRequestException badRequest => (badRequest.StatusCode, "Invalid request"),
        ArgumentException => (StatusCodes.Status400BadRequest, "Invalid request"),
        ControllerUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Controller unavailable"),
        CameraUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Camera unavailable"),
        ConflictException => (StatusCodes.Status409Conflict, "Operation cannot be completed"),
        // 乐观并发令牌不匹配说明其他请求已先更新同一资源。
        DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "Operation cannot be completed"),
        // 唯一约束冲突来自并发写入，属于可预期的 409；其余数据库更新失败仍按服务端故障处理。
        DbUpdateException dbUpdate when DatabaseErrorClassifier.IsUniqueConstraintViolation(dbUpdate)
            => (StatusCodes.Status409Conflict, "Operation cannot be completed"),
        _ => (StatusCodes.Status500InternalServerError, "Unexpected server error")
    };

    if (statusCode >= StatusCodes.Status500InternalServerError && exception is not null)
    {
        app.Logger.LogError(exception, "Unhandled request failure.");
    }

    context.Response.StatusCode = statusCode;
    // 除真正的服务端故障外都返回中文 detail；503（如中控离线）属于可预期状态，保留原因供界面提示。
    var detail = exception switch
    {
        _ when statusCode == StatusCodes.Status500InternalServerError => null,
        BadHttpRequestException => statusCode == StatusCodes.Status413PayloadTooLarge
            ? "请求内容过大。"
            : "请求内容格式不正确。",
        DbUpdateConcurrencyException => "数据已被其他用户修改，请刷新后重试。",
        DbUpdateException => "数据与现有记录冲突，请刷新后重试。",
        _ => exception?.Message
    };
    await Results.Problem(
        statusCode: statusCode,
        title: title,
        detail: detail,
        extensions: new Dictionary<string, object?> { ["traceId"] = context.TraceIdentifier })
        .ExecuteAsync(context);
}));

// 部署包将 Vue 构建产物放在 wwwroot；静态页面仍使用同源 API 和 SignalR 地址。
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<AuditLogMiddleware>();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
    // 创建新库并向前兼容升级旧表，然后恢复调度任务和初始管理员。
    await DatabaseInitializer.InitializeAsync(db, app.Logger, CancellationToken.None);
    await EndpointHelpers.SeedLocationsAsync(db, CancellationToken.None);

    // 旧库中的摄像头密码是明文；启动时统一转为密文，避免明文长期留在磁盘上。
    var cameraSecretProtector = scope.ServiceProvider.GetRequiredService<ICameraSecretProtector>();
    var roomsWithPassword = await db.Rooms
        .Where(room => room.CameraPassword != string.Empty)
        .ToListAsync(CancellationToken.None);
    var migratedPasswords = 0;
    foreach (var room in roomsWithPassword)
    {
        if (cameraSecretProtector.IsProtected(room.CameraPassword))
        {
            continue;
        }

        room.CameraPassword = cameraSecretProtector.Protect(room.CameraPassword);
        migratedPasswords++;
    }
    if (migratedPasswords > 0)
    {
        await db.SaveChangesAsync(CancellationToken.None);
        app.Logger.LogInformation(
            "Encrypted {Count} legacy camera credential(s) at startup.",
            migratedPasswords);
    }
    // 启动时先按保留策略清理一次，避免停机期间积累的过期日志继续留在库中。
    await scope.ServiceProvider.GetRequiredService<AuditLogRetentionService>()
        .PurgeExpiredAsync(CancellationToken.None);
    await scope.ServiceProvider.GetRequiredService<ScheduleService>().RestoreAsync(CancellationToken.None);

    var adminUser = builder.Configuration["Authentication:AdminUser"];
    var adminPassword = builder.Configuration["Authentication:AdminPassword"];
    if (!string.IsNullOrWhiteSpace(adminUser) && !string.IsNullOrWhiteSpace(adminPassword))
    {
        // 初始管理员完全由部署配置提供，不再内置默认账号名。
        scope.ServiceProvider.GetRequiredService<UserService>().EnsureDefaultAdmin(adminUser, adminPassword);
    }
}

if (initializeDatabaseOnly)
{
    // 安装阶段完成建库与管理员初始化后立即退出，避免占用端口或启动后台连接。
    return;
}

// 端点按领域拆分到 Endpoints 目录；这里只负责匿名入口与受保护分组的注册。
app.MapPublicEndpoints(apiVersion);
app.MapPublicAuthEndpoints();

// 除显式 AllowAnonymous 的端点外，API 默认要求有效会话；全部 API 端点统一限流。
var api = app.MapGroup("/api").RequireAuthorization().RequireRateLimiting("api");
api.MapAuthEndpoints();
api.MapLogEndpoints();
api.MapUserEndpoints();
api.MapSiteEndpoints();
api.MapLocationEndpoints();
api.MapControllerEndpoints();
api.MapRoomEndpoints();
api.MapScheduleEndpoints();
api.MapManualTaskEndpoints();
api.MapConfigEndpoints();
api.MapDiagnosticsEndpoints();
api.MapBackupEndpoints();

// 机器可读的接口契约；与管理接口一致，仅管理员可读取。
app.MapOpenApi("/api/openapi/{documentName}.json").RequireAuthorization("AdminOnly");

// SignalR 与 REST 共用 Cookie 会话；未知 API 路径返回 404，其余未匹配请求交给单页应用入口。
app.MapHub<ControlHub>("/hubs/control").RequireAuthorization();
app.Map("/api/{**path}", () => Results.NotFound());
app.MapFallbackToFile("index.html");

await app.RunAsync();

// 供 WebApplicationFactory 集成测试定位入口点。
public partial class Program;