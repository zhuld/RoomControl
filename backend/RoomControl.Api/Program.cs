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
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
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
// 所有接口均为小体积 JSON；限制请求体大小，避免超长正文占用内存和 CPU。
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);

// 配置错误在启动阶段直接失败，避免部署完成后才在首个请求上暴露。
StartupConfigurationValidator.Validate(builder.Configuration, builder.Environment);

// Cookie 与摄像头密码都依赖 Data Protection；密钥环必须持久化到可写目录，否则重启会丢失会话和密文。
var dataProtectionKeys = StartupConfigurationValidator.PrepareKeysDirectory(builder.Configuration);
builder.Services.AddDataProtection()
    .SetApplicationName("RoomControl")
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys));

var connectionString = builder.Configuration.GetConnectionString("RoomControl")!;
var databaseProvider = builder.Configuration["Database:Provider"] ?? "PostgreSQL";

// 数据库 Provider 和连接串由环境配置控制，便于本地 SQLite 与部署数据库复用同一模型。
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddDbContextFactory<ControlDbContext>(options =>
{
    if (string.Equals(databaseProvider, "Sqlite", StringComparison.OrdinalIgnoreCase))
    {
        options.UseSqlite(connectionString);
    }
    else if (string.Equals(databaseProvider, "PostgreSQL", StringComparison.OrdinalIgnoreCase))
    {
        options.UseNpgsql(connectionString);
    }
    else
    {
        throw new InvalidOperationException($"Unsupported database provider '{databaseProvider}'.");
    }
});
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
    // 每日凌晨 3 点按站点保留天数清理过期日志，避免审计表无限增长。
    quartz.AddTrigger(options => options
        .ForJob(auditLogCleanupJobKey)
        .WithIdentity("audit-log-cleanup-trigger")
        .WithCronSchedule("0 0 3 * * ?"));
});
builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddScoped<UserService>();
builder.Services.AddSingleton<AuditLogWriter>();
builder.Services.AddSingleton<AuditLogRetentionService>();
builder.Services.AddScoped<AuditLogTargetResolver>();
builder.Services.AddSingleton<IControllerAdapterFactory, ControllerAdapterFactory>();
builder.Services.AddSingleton<ICameraSecretProtector, CameraSecretProtector>();
builder.Services.AddSingleton<ControllerStateStore>();
builder.Services.AddSingleton<ControllerTrafficMonitor>();
builder.Services.AddSingleton<ControllerConnectionService>();
// 摄像头预览是长连接，客户端复用同一个 HttpClient。
builder.Services.AddSingleton<HikvisionCameraClient>();
builder.Services.AddSingleton<IControlCommandSender>(services =>
    services.GetRequiredService<ControllerConnectionService>());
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

// 先解析可信代理头，后续限流和 Cookie 安全策略才能读取原始客户端信息。
app.UseForwardedHeaders();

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
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        // 前端由同源静态资源构成，SignalR 走同源 WebSocket；禁止内联脚本与外部资源。
        headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' blob:; " +
            // SignalR 使用同源 WebSocket；显式列出 ws/wss 以兼容尚未按 CSP3 处理 'self' 的浏览器。
            "connect-src 'self' ws: wss:; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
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
        DbUpdateException => "数据与现有记录冲突，请刷新后重试。",
        _ => exception?.Message
    };
    await Results.Problem(statusCode: statusCode, title: title, detail: detail)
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
    await db.Database.EnsureCreatedAsync();
    await SchemaUpgrader.UpgradeAsync(db, CancellationToken.None, app.Logger);
    await SeedLocationsAsync(db, CancellationToken.None);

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

// 登录页可匿名读取品牌和健康状态；账号列表也公开，但单独受限流保护。
app.MapGet("/api/branding", async (ControlDbContext db, CancellationToken cancellationToken) =>
{
    var settings = await db.SiteSettings.AsNoTracking()
        .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
    return Results.Ok(new
    {
        DisplayName = settings?.DisplayName ?? SiteSettings.DefaultDisplayName,
        Subtitle = settings?.Subtitle ?? SiteSettings.DefaultSubtitle,
        LogoDataUrl = settings?.LogoDataUrl
    });
}).AllowAnonymous();

// 前端状态栏分别显示 Web 与 API 版本，便于现场核对升级是否已生效。
app.MapGet("/api/version", () => Results.Ok(new { version = apiVersion })).AllowAnonymous();

// 健康检查用于安装脚本与反向代理探活。live 只表示进程存活，ready 额外验证数据库连接。
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));

static async Task<IResult> CheckDatabaseAsync(ControlDbContext db, CancellationToken cancellationToken) =>
    await db.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "ok", database = "ok" })
        : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Database unavailable");

app.MapGet("/health/ready", CheckDatabaseAsync);
// 保留原有 /health 语义，兼容现有安装脚本与反向代理探针。
app.MapGet("/health", CheckDatabaseAsync);

app.MapGet("/api/auth/accounts", (UserService userService) =>
    Results.Ok(userService.GetLoginAccounts())).AllowAnonymous().RequireRateLimiting("accounts");

app.MapPost("/api/auth/login", async (
    LoginRequest request,
    UserService userService,
    LoginThrottle loginThrottle,
    HttpContext context) =>
{
    // 锁定期间返回与凭据错误一致的 401，避免暴露账号是否存在或已触发锁定。
    if (loginThrottle.IsBlocked(request.Username))
    {
        return Results.Unauthorized();
    }

    var authResult = userService.Authenticate(request.Username, request.Password);
    if (authResult is null)
    {
        loginThrottle.RecordFailure(request.Username);
        return Results.Unauthorized();
    }

    loginThrottle.Reset(request.Username);
    var (role, username, securityStamp) = authResult.Value;
    // 登录成功后当前请求尚未带上身份，把账号交给审计日志记录到对象栏。
    context.Items[AuditLogAuthTarget.UsernameItemKey] = username;
    var claims = new List<Claim>
    {
        new(ClaimTypes.Name, username),
        new(ClaimTypes.Role, role.ToName()),
        new(UserService.SecurityStampClaimType, securityStamp),
    };
    var identity = new ClaimsIdentity(
        claims,
        CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity));
    return Results.NoContent();
}).AllowAnonymous().RequireRateLimiting("login");

// 除显式 AllowAnonymous 的端点外，API 默认要求有效会话；全部 API 端点统一限流。
var api = app.MapGroup("/api").RequireAuthorization().RequireRateLimiting("api");

api.MapPost("/auth/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
});

api.MapGet("/auth/me", (ClaimsPrincipal user) => Results.Ok(new
{
    username = user.Identity?.Name,
    role = user.FindFirst(ClaimTypes.Role)?.Value ?? "viewer",
}));

api.MapPost("/auth/change-password", async (
    ChangePasswordRequest request,
    UserService userService,
    ClaimsPrincipal user) =>
{
    var username = user.Identity?.Name ?? string.Empty;
    if (userService.ChangePassword(username, request.OldPassword, request.NewPassword))
    {
        return Results.NoContent();
    }
    return Results.BadRequest(new { detail = "原密码不正确或账号已被禁用。" });
});

api.MapGet("/logs", async (
    string? category,
    DateTimeOffset? from,
    DateTimeOffset? to,
    int? limit,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    if (!string.IsNullOrWhiteSpace(category) && !AuditLogCategories.Contains(category))
    {
        throw new ArgumentException("不支持的日志分类。");
    }
    if (from is not null && to is not null && from > to)
    {
        throw new ArgumentException("开始时间不能晚于结束时间。");
    }

    var query = db.AuditLogs.AsNoTracking();
    if (!string.IsNullOrWhiteSpace(category))
    {
        query = query.Where(log => log.Category == category);
    }
    if (from is { } fromValue)
    {
        query = query.Where(log => log.OccurredAtUtc >= fromValue);
    }
    if (to is { } toValue)
    {
        query = query.Where(log => log.OccurredAtUtc <= toValue);
    }

    IQueryable<AuditLog> page = query.OrderByDescending(log => log.OccurredAtUtc);
    // 未指定 limit 时返回全部保留记录；limit 仅供调用方主动限制条数，不再有 500 条上限。
    if (limit is { } pageSize)
    {
        page = page.Take(Math.Max(pageSize, 1));
    }

    var logs = await page
        .Select(log => new
        {
            log.Id,
            log.Category,
            log.Action,
            log.Target,
            log.Actor,
            log.StatusCode,
            log.OccurredAtUtc
        })
        .ToListAsync(cancellationToken);
    // 旧记录保存接口模板；在服务端统一翻译，前端不再维护一份动作名称副本。
    return Results.Ok(logs.Select(log => new
    {
        log.Id,
        log.Category,
        Action = AuditLogActions.Localize(log.Action),
        log.Target,
        log.Actor,
        log.StatusCode,
        log.OccurredAtUtc
    }));
});

// 操作记录页的日期选择器用：按调用方时区汇总区间内有记录的日期。
api.MapGet("/logs/days", async (
    DateTimeOffset? from,
    DateTimeOffset? to,
    int? utcOffsetMinutes,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    if (from is not { } fromValue || to is not { } toValue)
    {
        throw new ArgumentException("需要同时提供开始时间与结束时间。");
    }
    if (fromValue > toValue)
    {
        throw new ArgumentException("开始时间不能晚于结束时间。");
    }
    var offsetMinutes = utcOffsetMinutes ?? 0;
    if (offsetMinutes is < -Limits.MaxTimezoneOffsetMinutes or > Limits.MaxTimezoneOffsetMinutes)
    {
        throw new ArgumentException(
            $"时区偏移需在 -{Limits.MaxTimezoneOffsetMinutes} 到 {Limits.MaxTimezoneOffsetMinutes} 分钟之间。");
    }

    var timestamps = await db.AuditLogs.AsNoTracking()
        .Where(log => log.OccurredAtUtc >= fromValue && log.OccurredAtUtc <= toValue)
        .Select(log => log.OccurredAtUtc)
        .ToListAsync(cancellationToken);
    return Results.Ok(AuditLogDaySummary.Build(timestamps, TimeSpan.FromMinutes(offsetMinutes)));
});

api.MapGet("/logs/settings", async (
    AuditLogRetentionService retentionService,
    CancellationToken cancellationToken) =>
{
    var retentionDays = await retentionService.GetRetentionDaysAsync(cancellationToken);
    return Results.Ok(new { RetentionDays = retentionDays });
}).RequireAuthorization("AdminOnly");

api.MapPut("/logs/settings", async (
    UpdateLogSettingsRequest request,
    AuditLogRetentionService retentionService,
    CancellationToken cancellationToken) =>
{
    try
    {
        await retentionService.SetRetentionDaysAsync(request.RetentionDays, cancellationToken);
        // 保存后立即按新策略清理，避免过期记录保留到下一次定时清理。
        await retentionService.PurgeExpiredAsync(cancellationToken);
        return Results.Ok(new { RetentionDays = request.RetentionDays });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { detail = ex.Message });
    }
}).RequireAuthorization("AdminOnly");

// 用户维护仅管理员可用；账号角色变更会由 Cookie 校验逻辑即时应用。
api.MapGet("/users", (UserService userService) =>
{
    var users = userService.GetUsers();
    return Results.Ok(users);
}).RequireAuthorization("AdminOnly");

api.MapPost("/users", (
    CreateUserRequest request,
    UserService userService) =>
{
    var created = userService.CreateUser(request);
    return Results.Created($"/api/users/{created.Id}", created);
}).RequireAuthorization("AdminOnly");

api.MapPut("/users/{id:guid}", (
    Guid id,
    UpdateUserRequest request,
    UserService userService,
    ClaimsPrincipal currentUser) =>
{
    var username = currentUser.Identity?.Name ?? string.Empty;
    var updated = userService.UpdateUser(id, request, username);
    if (updated is null)
    {
        return UserNotFound();
    }
    return Results.Ok(updated);
}).RequireAuthorization("AdminOnly");

api.MapDelete("/users/{id:guid}", (
    Guid id,
    UserService userService,
    ClaimsPrincipal currentUser) =>
{
    var username = currentUser.Identity?.Name ?? string.Empty;
    var deleted = userService.DeleteUser(id, username);
    if (!deleted)
    {
        return UserNotFound();
    }
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

// 站点级配置和位置层级先于教室配置，供教室表单引用。
api.MapPut("/branding", async (
    UpdateBrandingRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var (displayName, subtitle, logo) = DefinitionValidation.NormalizeBranding(
        request.DisplayName, request.Subtitle, request.LogoDataUrl);

    var settings = await db.SiteSettings
        .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
    if (settings is null)
    {
        settings = new SiteSettings { Id = SiteSettings.SingletonId };
        db.SiteSettings.Add(settings);
    }

    settings.DisplayName = displayName;
    settings.Subtitle = subtitle;
    settings.LogoDataUrl = logo;
    await db.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { settings.DisplayName, settings.Subtitle, settings.LogoDataUrl });
}).RequireAuthorization("AdminOnly");

// 位置、教室、中控和 Join 配置接口；删除上游对象时同步删除相关任务。
api.MapGet("/controller-types", () => Results.Ok(ControllerAdapterTypes.All));

api.MapGet("/buildings", async (ControlDbContext db, CancellationToken cancellationToken) =>
{
    var buildings = await db.Buildings.AsNoTracking()
        .Include(building => building.Floors)
        .OrderBy(building => building.SortOrder)
        .ThenBy(building => building.Name)
        .ToListAsync(cancellationToken);
    return Results.Ok(buildings.Select(building => new
    {
        building.Id,
        building.Name,
        building.SortOrder,
        Floors = building.Floors
            .OrderBy(floor => floor.Name, FloorOrdering.NameComparer)
            .Select(floor => new { floor.Id, floor.Name })
    }));
});

api.MapPost("/buildings", async (
    CreateBuildingRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var name = NormalizeLocationName(request.Name, "楼栋");
    if (request.FloorCount is < 0 or > Limits.MaxAutoFloors)
    {
        throw new ArgumentException($"楼层数需在 0–{Limits.MaxAutoFloors} 之间。");
    }

    if (await db.Buildings.AnyAsync(building => building.Name == name, cancellationToken))
    {
        throw new ConflictException($"楼栋「{name}」已存在。");
    }

    var nextSortOrder = await db.Buildings.AnyAsync(cancellationToken)
        ? await db.Buildings.MaxAsync(building => building.SortOrder, cancellationToken) + 1
        : 0;
    var building = new Building { Name = name, SortOrder = nextSortOrder };
    if (request.FloorCount > 0)
    {
        // 沿用站点已有楼层的命名习惯；新站点默认使用「1楼…N楼」。
        var floorNameSample = await db.Floors
            .Select(floor => floor.Name)
            .FirstOrDefaultAsync(
                floorName => floorName.EndsWith("楼") || floorName.EndsWith("层")
                    || floorName.EndsWith("F") || floorName.EndsWith("f"),
                cancellationToken);
        var floorSuffix = FloorNaming.InferSuffix(floorNameSample);

        for (var floorNumber = 1; floorNumber <= request.FloorCount; floorNumber++)
        {
            building.Floors.Add(new Floor { Name = $"{floorNumber}{floorSuffix}" });
        }
    }

    db.Buildings.Add(building);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/api/buildings/{building.Id}", new { building.Id, building.Name });
}).RequireAuthorization("AdminOnly");

api.MapPut("/buildings/{buildingId:guid}", async (
    Guid buildingId,
    LocationNameRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var name = NormalizeLocationName(request.Name, "楼栋");
    var building = await db.Buildings.SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
        ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
    if (building.Name == name)
    {
        return Results.NoContent();
    }
    if (await db.Buildings.AnyAsync(item => item.Id != buildingId && item.Name == name, cancellationToken))
    {
        throw new ConflictException($"楼栋「{name}」已存在。");
    }

    var rooms = await db.Rooms.Where(room => room.Building == building.Name).ToListAsync(cancellationToken);
    foreach (var room in rooms)
    {
        room.Building = name;
    }

    building.Name = name;
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapDelete("/buildings/{buildingId:guid}", async (
    Guid buildingId,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var building = await db.Buildings.Include(item => item.Floors)
        .SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
        ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
    var roomCount = await db.Rooms.CountAsync(room => room.Building == building.Name, cancellationToken);
    if (roomCount > 0)
    {
        throw new ConflictException($"楼栋「{building.Name}」下仍有 {roomCount} 个教室，请先调整这些教室的所在楼栋。");
    }

    db.Buildings.Remove(building);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapPut("/buildings/order", async (
    ReorderBuildingsRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var buildings = await db.Buildings
        .Where(building => request.BuildingIds.Contains(building.Id))
        .ToListAsync(cancellationToken);
    if (buildings.Count != request.BuildingIds.Count ||
        buildings.Count != await db.Buildings.CountAsync(cancellationToken))
    {
        throw new ArgumentException("楼栋排序列表必须包含全部楼栋且不得重复。");
    }

    var buildingById = buildings.ToDictionary(building => building.Id);
    for (var index = 0; index < request.BuildingIds.Count; index++)
    {
        buildingById[request.BuildingIds[index]].SortOrder = index;
    }

    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapPost("/buildings/{buildingId:guid}/floors", async (
    Guid buildingId,
    LocationNameRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var name = NormalizeLocationName(request.Name, "楼层");
    var building = await db.Buildings.SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
        ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
    if (await db.Floors.AnyAsync(
            floor => floor.BuildingId == buildingId && floor.Name == name,
            cancellationToken))
    {
        throw new ConflictException($"楼栋「{building.Name}」下已存在楼层「{name}」。");
    }

    var floor = new Floor { BuildingId = buildingId, Name = name };
    db.Floors.Add(floor);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/api/floors/{floor.Id}", new { floor.Id, floor.BuildingId, floor.Name });
}).RequireAuthorization("AdminOnly");

api.MapPut("/floors/{floorId:guid}", async (
    Guid floorId,
    LocationNameRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var name = NormalizeLocationName(request.Name, "楼层");
    var floor = await db.Floors.Include(item => item.Building)
        .SingleOrDefaultAsync(item => item.Id == floorId, cancellationToken)
        ?? throw new KeyNotFoundException("楼层不存在，可能已被删除。");
    if (floor.Name == name)
    {
        return Results.NoContent();
    }
    if (await db.Floors.AnyAsync(
            item => item.Id != floorId && item.BuildingId == floor.BuildingId && item.Name == name,
            cancellationToken))
    {
        throw new ConflictException($"楼栋「{floor.Building.Name}」下已存在楼层「{name}」。");
    }

    var rooms = await db.Rooms
        .Where(room => room.Building == floor.Building.Name && room.Floor == floor.Name)
        .ToListAsync(cancellationToken);
    foreach (var room in rooms)
    {
        room.Floor = name;
    }

    floor.Name = name;
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapDelete("/floors/{floorId:guid}", async (
    Guid floorId,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var floor = await db.Floors.Include(item => item.Building)
        .SingleOrDefaultAsync(item => item.Id == floorId, cancellationToken)
        ?? throw new KeyNotFoundException("楼层不存在，可能已被删除。");
    var roomCount = await db.Rooms.CountAsync(
        room => room.Building == floor.Building.Name && room.Floor == floor.Name,
        cancellationToken);
    if (roomCount > 0)
    {
        throw new ConflictException($"楼层「{floor.Name}」下仍有 {roomCount} 个教室，请先调整这些教室的所在楼层。");
    }

    db.Floors.Remove(floor);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

// 控制台读取房间树；写操作管理房间及其一对一的中控连接。
api.MapGet("/rooms", async (ControlDbContext db, CancellationToken cancellationToken) =>
{
    var rooms = await db.Rooms.AsNoTracking()
        .Include(room => room.Controller)
        .ThenInclude(controller => controller!.JoinMappings)
        .OrderBy(room => room.Name)
        .ToListAsync(cancellationToken);
    var buildingSortOrders = await db.Buildings.AsNoTracking()
        .ToDictionaryAsync(building => building.Name, building => building.SortOrder, cancellationToken);
    var controllerIds = rooms.Where(room => room.Controller is not null)
        .Select(room => room.Controller!.Id)
        .ToArray();
    var snapshots = await db.JoinSnapshots.AsNoTracking()
        .Where(snapshot =>
            controllerIds.Contains(snapshot.ControllerId) &&
            snapshot.Kind == JoinKind.Digital)
        .ToDictionaryAsync(
            snapshot => $"{snapshot.ControllerId}:{snapshot.JoinNumber}",
            cancellationToken);

    JoinStateSnapshotResponse ReadSnapshot(Guid controllerId, int joinNumber)
    {
        var snapshot = snapshots.GetValueOrDefault($"{controllerId}:{joinNumber}");
        return new JoinStateSnapshotResponse(snapshot?.DigitalValue ?? false, snapshot?.LastReportedAtUtc);
    }

    return Results.Ok(rooms.Select(room => new
    {
        room.Id,
        room.Name,
        room.Building,
        BuildingSortOrder = buildingSortOrders.GetValueOrDefault(room.Building, int.MaxValue),
        room.Floor,
        // 摄像头只返回连接参数，密码不出网；是否接入由 host 是否为空判断。
        Camera = room.CameraHost.Length == 0
            ? null
            : new
            {
                room.CameraHost,
                room.CameraPort,
                room.CameraChannel,
                room.CameraStream,
                room.CameraUsername
            },
        Controller = room.Controller is null ? null : new
        {
            room.Controller.Id,
            room.Controller.Name,
            room.Controller.AdapterType,
            room.Controller.Host,
            room.Controller.Port,
            room.Controller.Ipid,
            room.Controller.Enabled,
            room.Controller.IsOnline,
            room.Controller.LastError,
            Joins = room.Controller.JoinMappings
                .Where(join => join.Kind == JoinKind.Digital)
                .OrderBy(join => join.SortOrder)
                .ThenBy(join => join.Name)
                .Select(join => new
                {
                    join.Id,
                    join.Name,
                    join.SendJoinNumber,
                    join.StateJoinNumber,
                    join.EnableJoinNumber,
                    join.ShowConfirmationPopup,
                    StateSnapshot = ReadSnapshot(room.Controller.Id, join.StateJoinNumber),
                    EnableSnapshot = join.EnableJoinNumber > 0
                        ? ReadSnapshot(room.Controller.Id, join.EnableJoinNumber)
                        : null
                })
        }
    }));
});

api.MapPost("/rooms", async (
    CreateRoomRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var (name, building, floor) = NormalizeRoom(request);
    await EnsureLocationAsync(db, building, floor, cancellationToken);
    // 同一楼栋同一楼层内教室名称唯一，避免列表中无法区分。
    if (await db.Rooms.AnyAsync(room =>
            room.Building == building &&
            room.Floor == floor &&
            room.Name == name,
            cancellationToken))
    {
        throw new ConflictException($"「{building} · {floor}」已存在教室「{name}」，请使用其他名称。");
    }

    var room = new Room
    {
        Name = name,
        Building = building,
        Floor = floor
    };
    db.Rooms.Add(room);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/api/rooms/{room.Id}", room);
}).RequireAuthorization("AdminOnly");

api.MapPut("/rooms/{roomId:guid}", async (
    Guid roomId,
    CreateRoomRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var (name, building, floor) = NormalizeRoom(request);
    await EnsureLocationAsync(db, building, floor, cancellationToken);
    var room = await db.Rooms.SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
        ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
    if (await db.Rooms.AnyAsync(item =>
            item.Id != roomId &&
            item.Building == building &&
            item.Floor == floor &&
            item.Name == name,
            cancellationToken))
    {
        throw new ConflictException($"「{building} · {floor}」已存在教室「{name}」，请使用其他名称。");
    }

    room.Name = name;
    room.Building = building;
    room.Floor = floor;
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapDelete("/rooms/{roomId:guid}", async (
    Guid roomId,
    ControlDbContext db,
    ScheduleService scheduleService,
    ManualTaskService manualTaskService,
    CancellationToken cancellationToken) =>
{
    var room = await db.Rooms.Include(item => item.Controller)
        .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
        ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
    if (room.Controller is { } controller)
    {
        await DeleteControllerDependentsAsync(
            db, scheduleService, manualTaskService, controller.Id, cancellationToken);
    }

    db.Rooms.Remove(room);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

// 网络摄像头：配置挂在教室上；浏览器无法播放 RTSP，由服务端代理海康 ISAPI 的 MJPEG 预览流。
api.MapPut("/rooms/{roomId:guid}/camera", async (
    Guid roomId,
    SaveRoomCameraRequest request,
    ControlDbContext db,
    ICameraSecretProtector secretProtector,
    CancellationToken cancellationToken) =>
{
    var room = await db.Rooms.SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
        ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
    RoomCameraConfig.Apply(
        room,
        request.Host,
        request.Port,
        request.Channel,
        request.Stream,
        request.Username,
        request.Password,
        secretProtector,
        subject: string.Empty);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapGet("/rooms/{roomId:guid}/camera/stream", async (
    Guid roomId,
    ControlDbContext db,
    HikvisionCameraClient cameraClient,
    ICameraSecretProtector secretProtector,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var room = await db.Rooms.AsNoTracking()
        .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
        ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
    if (room.CameraHost.Length == 0)
    {
        throw new KeyNotFoundException("该教室还没有配置网络摄像头。");
    }

    var settings = new HikvisionCameraSettings(
        room.CameraHost,
        room.CameraPort,
        room.CameraChannel,
        room.CameraStream,
        room.CameraUsername,
        secretProtector.Unprotect(room.CameraPassword));
    using var preview = await cameraClient.OpenPreviewAsync(settings, cancellationToken);
    httpContext.Response.StatusCode = StatusCodes.Status200OK;
    httpContext.Response.ContentType = preview.ContentType;
    httpContext.Response.Headers.CacheControl = "no-store";
    // 关闭响应缓冲，让 MJPEG 帧按摄像头节奏实时下发给浏览器。
    httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

    try
    {
        await preview.Content.CopyToAsync(httpContext.Response.Body, 64 * 1024, cancellationToken);
    }
    catch (OperationCanceledException)
    {
        // 关闭预览窗口或切换教室时前端会中断长连接，属于正常结束。
    }
    catch (IOException)
    {
        // 摄像头断流或客户端提前断开。
    }

    return Results.Empty;
});

api.MapPost("/rooms/{roomId:guid}/controller", async (
    Guid roomId,
    CreateControllerRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var adapterType = DefinitionValidation.ValidateController(
        request.AdapterType, request.Host, request.Port, request.Ipid);
    var room = await db.Rooms.Include(item => item.Controller)
        .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
        ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
    if (room.Controller is not null)
    {
        throw new ConflictException("该教室已接入中控，请先移除原有中控。");
    }

    var controller = new Controller { RoomId = roomId, Framing = CipFraming.Raw };
    ApplyControllerDefinition(controller, adapterType, request.Host, request.Port, request.Ipid);
    db.Controllers.Add(controller);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/api/controllers/{controller.Id}", new
    {
        controller.Id,
        controller.RoomId,
        controller.Name,
        controller.AdapterType,
        controller.Host,
        controller.Port,
        controller.Ipid,
        controller.Enabled
    });
}).RequireAuthorization("AdminOnly");

api.MapPut("/controllers/{controllerId:guid}", async (
    Guid controllerId,
    UpdateControllerRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var adapterType = DefinitionValidation.ValidateController(
        request.AdapterType, request.Host, request.Port, request.Ipid);

    var controller = await db.Controllers.SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken)
        ?? throw new KeyNotFoundException("中控不存在，可能已被删除。");
    ApplyControllerDefinition(controller, adapterType, request.Host, request.Port, request.Ipid);
    controller.Enabled = request.Enabled;
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapDelete("/controllers/{controllerId:guid}", async (
    Guid controllerId,
    ControlDbContext db,
    ControllerTrafficMonitor trafficMonitor,
    ScheduleService scheduleService,
    ManualTaskService manualTaskService,
    CancellationToken cancellationToken) =>
{
    var controller = await db.Controllers.SingleOrDefaultAsync(item => item.Id == controllerId, cancellationToken)
        ?? throw new KeyNotFoundException("中控不存在，可能已被删除。");

    await DeleteControllerDependentsAsync(
        db, scheduleService, manualTaskService, controllerId, cancellationToken);
    db.Controllers.Remove(controller);
    await db.SaveChangesAsync(cancellationToken);
    trafficMonitor.Remove(controllerId);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

// 管理员通讯监视：先返回最近缓存，再通过 SignalR 订阅后续实时报文。
api.MapGet("/controllers/{controllerId:guid}/traffic", (
    Guid controllerId,
    ControllerTrafficMonitor trafficMonitor) =>
    Results.Ok(trafficMonitor.GetRecent(controllerId)))
    .RequireAuthorization("AdminOnly");

// Join 映射支持脉冲发送与状态/使能反馈；自动任务复用同一发送服务。
api.MapPost("/controllers/{controllerId:guid}/joins", async (
    Guid controllerId,
    JoinMappingDefinitionRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var trimmedName = DefinitionValidation.ValidateJoin(
        request.Name, request.SendJoinNumber, request.StateJoinNumber, request.EnableJoinNumber);

    if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
    {
        throw new KeyNotFoundException("中控不存在，可能已被删除。");
    }
    if (await FindJoinConflictAsync(
            db, controllerId, null, trimmedName, request.SendJoinNumber, cancellationToken) is { } conflict)
    {
        return conflict;
    }

    var mapping = new JoinMapping
    {
        ControllerId = controllerId,
        Kind = JoinKind.Digital,
        // 新控制点排在当前列表末尾。
        SortOrder = (await db.JoinMappings
            .Where(item => item.ControllerId == controllerId)
            .MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1
    };
    ApplyJoinDefinition(mapping, trimmedName, request);
    db.JoinMappings.Add(mapping);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/api/joins/{mapping.Id}", new
    {
        mapping.Id,
        mapping.ControllerId,
        mapping.Name,
        mapping.SendJoinNumber,
        mapping.StateJoinNumber,
        mapping.EnableJoinNumber,
        mapping.ShowConfirmationPopup
    });
}).RequireAuthorization("AdminOnly");

api.MapPut("/joins/{mappingId:guid}", async (
    Guid mappingId,
    JoinMappingDefinitionRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var trimmedName = DefinitionValidation.ValidateJoin(
        request.Name, request.SendJoinNumber, request.StateJoinNumber, request.EnableJoinNumber);

    var mapping = await db.JoinMappings.SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
        ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
    if (mapping.Kind != JoinKind.Digital)
    {
        throw new ConflictException("模拟与串口控制点已不再支持。");
    }

    if (await FindJoinConflictAsync(
            db, mapping.ControllerId, mappingId, trimmedName, request.SendJoinNumber, cancellationToken) is { } conflict)
    {
        return conflict;
    }

    ApplyJoinDefinition(mapping, trimmedName, request);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapPost("/joins/{mappingId:guid}/copy", async (
    Guid mappingId,
    CopyJoinMappingsRequest request,
    ControlDbContext db,
    ScheduleService scheduleService,
    ManualTaskService manualTaskService,
    CancellationToken cancellationToken) =>
{
    var source = await db.JoinMappings
        .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
        ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
    if (source.Kind != JoinKind.Digital)
    {
        throw new ConflictException("模拟与串口控制点已不再支持。");
    }

    var targets = await LoadCopyTargetControllersAsync(
        db, request.ControllerIds, source.ControllerId, cancellationToken);

    foreach (var target in targets)
    {
        var conflicts = await db.JoinMappings
            .Where(item =>
                item.ControllerId == target.Id &&
                item.Kind == JoinKind.Digital &&
                item.SendJoinNumber == source.SendJoinNumber)
            .ToListAsync(cancellationToken);
        await RemoveJoinMappingsAsync(db, scheduleService, manualTaskService, conflicts, cancellationToken);

        var sortOrder = (await db.JoinMappings
            .Where(item => item.ControllerId == target.Id)
            .MaxAsync(item => (int?)item.SortOrder, cancellationToken) ?? -1) + 1;
        db.JoinMappings.Add(CloneMapping(source, target.Id, sortOrder));
    }

    await db.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { copiedCount = targets.Count });
}).RequireAuthorization("AdminOnly");

api.MapPost("/controllers/{controllerId:guid}/joins/copy-all", async (
    Guid controllerId,
    CopyJoinMappingsRequest request,
    ControlDbContext db,
    ScheduleService scheduleService,
    ManualTaskService manualTaskService,
    CancellationToken cancellationToken) =>
{
    // 中控不存在与「存在但没有控制点」是两种不同结果，分别返回 404 与 409。
    if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
    {
        throw new KeyNotFoundException("中控不存在，可能已被删除。");
    }

    var sourceMappings = await db.JoinMappings
        .Where(item => item.ControllerId == controllerId && item.Kind == JoinKind.Digital)
        .OrderBy(item => item.SortOrder)
        .ThenBy(item => item.Name)
        .ToListAsync(cancellationToken);
    if (sourceMappings.Count == 0)
    {
        throw new ConflictException("当前教室没有可复制的控制点。");
    }

    var targets = await LoadCopyTargetControllersAsync(
        db, request.ControllerIds, controllerId, cancellationToken);

    foreach (var target in targets)
    {
        var existingMappings = await db.JoinMappings
            .Where(item => item.ControllerId == target.Id)
            .ToListAsync(cancellationToken);
        await RemoveJoinMappingsAsync(db, scheduleService, manualTaskService, existingMappings, cancellationToken);

        for (var index = 0; index < sourceMappings.Count; index++)
        {
            db.JoinMappings.Add(CloneMapping(sourceMappings[index], target.Id, index));
        }
    }

    await db.SaveChangesAsync(cancellationToken);
    return Results.Ok(new { copiedCount = targets.Count, controlPointCount = sourceMappings.Count });
}).RequireAuthorization("AdminOnly");

// 配置页拖拽排序后提交完整顺序，控制台按钮按此顺序渲染。
api.MapPut("/controllers/{controllerId:guid}/joins/order", async (
    Guid controllerId,
    ReorderJoinMappingsRequest request,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    if (!await db.Controllers.AnyAsync(item => item.Id == controllerId, cancellationToken))
    {
        throw new KeyNotFoundException("中控不存在，可能已被删除。");
    }

    var mappings = await db.JoinMappings
        .Where(join => join.ControllerId == controllerId && join.Kind == JoinKind.Digital)
        .ToListAsync(cancellationToken);
    if (mappings.Count == 0)
    {
        throw new KeyNotFoundException("中控还没有控制点。");
    }

    var requestedIds = request.MappingIds ?? [];
    if (requestedIds.Count != mappings.Count ||
        requestedIds.Distinct().Count() != mappings.Count ||
        requestedIds.Any(id => mappings.All(mapping => mapping.Id != id)))
    {
        throw new ArgumentException("排序必须包含全部控制点且不能重复。");
    }

    var byId = mappings.ToDictionary(mapping => mapping.Id);
    for (var index = 0; index < requestedIds.Count; index++)
    {
        byId[requestedIds[index]].SortOrder = index;
    }

    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapDelete("/joins/{mappingId:guid}", async (
    Guid mappingId,
    ControlDbContext db,
    ScheduleService scheduleService,
    ManualTaskService manualTaskService,
    CancellationToken cancellationToken) =>
{
    var mapping = await db.JoinMappings.SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
        ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");

    await scheduleService.DeleteForJoinMappingAsync(mappingId, cancellationToken);
    await manualTaskService.DeleteForJoinMappingAsync(mappingId, cancellationToken);
    db.JoinMappings.Remove(mapping);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("AdminOnly");

api.MapPost("/joins/{mappingId:guid}/pulse", async (
    Guid mappingId,
    ControllerConnectionService connectionService,
    CancellationToken cancellationToken) =>
{
    await connectionService.SendDigitalPulseAsync(mappingId, enforceEnableJoin: true, cancellationToken);
    return Results.Accepted();
}).RequireAuthorization("OperatorOrAdmin");

// 自动任务端点与 SignalR Hub 共用后台状态和角色授权策略。
api.MapGet("/schedules", async (ScheduleService service, CancellationToken cancellationToken) =>
{
    var schedules = await service.GetAllAsync(cancellationToken);
    return Results.Ok(schedules.Select(schedule => new
    {
        schedule.Id,
        schedule.GroupId,
        schedule.JoinMappingId,
        RoomId = schedule.JoinMapping?.Controller?.RoomId,
        schedule.RoomName,
        schedule.JoinName,
        schedule.Name,
        schedule.Enabled,
        schedule.Kind,
        schedule.RunAtUtc,
        schedule.WeekdayMask,
        schedule.LocalTime,
        schedule.NextRunAtUtc,
        JoinMapping = schedule.JoinMapping is null
            ? null
            : new { schedule.JoinMapping.Id, schedule.JoinMapping.Name }
    }));
});

api.MapPost("/schedules", async (
    ScheduleDefinitionRequest request,
    ScheduleService service,
    CancellationToken cancellationToken) =>
{
    var (name, runAtUtc) = ValidateScheduleDefinition(request);
    var schedules = await service.CreateGroupAsync(
        request.JoinMappingIds,
        name,
        request.Kind,
        runAtUtc,
        request.WeekdayMask,
        request.LocalTime,
        cancellationToken);
    var groupId = schedules[0].GroupId!.Value;
    return Results.Created(
        $"/api/schedules/groups/{groupId}",
        ScheduleGroupPayload(groupId, schedules));
}).RequireAuthorization("OperatorOrAdmin");

api.MapPut("/schedules/groups/{groupId:guid}", async (
    Guid groupId,
    ScheduleDefinitionRequest request,
    ScheduleService service,
    CancellationToken cancellationToken) =>
{
    var (name, runAtUtc) = ValidateScheduleDefinition(request);
    var schedules = await service.UpdateGroupAsync(
        groupId,
        request.JoinMappingIds,
        name,
        request.Kind,
        runAtUtc,
        request.WeekdayMask,
        request.LocalTime,
        cancellationToken);
    return Results.Ok(ScheduleGroupPayload(groupId, schedules));
}).RequireAuthorization("OperatorOrAdmin");

api.MapDelete("/schedules/groups/{groupId:guid}", async (
    Guid groupId,
    ScheduleService service,
    CancellationToken cancellationToken) =>
{
    await service.DeleteGroupAsync(groupId, cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("OperatorOrAdmin");

api.MapDelete("/schedules/{scheduleId:guid}", async (
    Guid scheduleId,
    ScheduleService service,
    CancellationToken cancellationToken) =>
{
    await service.DeleteAsync(scheduleId, cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("OperatorOrAdmin");

// 暂停保留任务定义与执行记录；恢复时按当前时间重算下一次执行。
api.MapPost("/schedules/groups/{groupId:guid}/pause", async (
    Guid groupId,
    ScheduleService service,
    CancellationToken cancellationToken) =>
{
    await service.SetGroupEnabledAsync(groupId, false, cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("OperatorOrAdmin");

api.MapPost("/schedules/groups/{groupId:guid}/resume", async (
    Guid groupId,
    ScheduleService service,
    CancellationToken cancellationToken) =>
{
    await service.SetGroupEnabledAsync(groupId, true, cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("OperatorOrAdmin");

// 执行记录只读，保留最近 100 条供自动任务页展开查看；任务删除后记录一同清除。
api.MapGet("/schedules/{scheduleId:guid}/executions", async (
    Guid scheduleId,
    ControlDbContext db,
    CancellationToken cancellationToken) =>
{
    var executions = await db.ScheduleExecutions.AsNoTracking()
        .Where(item => item.ScheduleId == scheduleId)
        .OrderByDescending(item => item.ScheduledAtUtc)
        .Take(Limits.RecentExecutionLimit)
        .ToListAsync(cancellationToken);
    return Results.Ok(executions);
});

// 手动任务：一个任务聚合多间教室的同名控制点，显示为总览上的一个执行按钮。
api.MapGet("/manual-tasks", async (ManualTaskService service, CancellationToken cancellationToken) =>
{
    var tasks = await service.GetAllAsync(cancellationToken);
    return Results.Ok(tasks.Select(ManualTaskPayload));
});

api.MapPost("/manual-tasks", async (
    ManualTaskDefinitionRequest request,
    ManualTaskService service,
    CancellationToken cancellationToken) =>
{
    var task = await service.CreateAsync(
        request.JoinMappingIds,
        request.Name,
        request.ConfirmBeforeRun,
        cancellationToken);
    return Results.Created($"/api/manual-tasks/{task.Id}", ManualTaskPayload(task));
}).RequireAuthorization("OperatorOrAdmin");

api.MapPut("/manual-tasks/{taskId:guid}", async (
    Guid taskId,
    ManualTaskDefinitionRequest request,
    ManualTaskService service,
    CancellationToken cancellationToken) =>
{
    var task = await service.UpdateAsync(
        taskId,
        request.JoinMappingIds,
        request.Name,
        request.ConfirmBeforeRun,
        cancellationToken);
    return Results.Ok(ManualTaskPayload(task));
}).RequireAuthorization("OperatorOrAdmin");

api.MapDelete("/manual-tasks/{taskId:guid}", async (
    Guid taskId,
    ManualTaskService service,
    CancellationToken cancellationToken) =>
{
    await service.DeleteAsync(taskId, cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("OperatorOrAdmin");

// 手动任务页拖拽排序后提交完整顺序，系统总览按钮按此顺序渲染。
api.MapPut("/manual-tasks/order", async (
    ReorderManualTasksRequest request,
    ManualTaskService service,
    CancellationToken cancellationToken) =>
{
    await service.ReorderAsync(request.TaskIds, cancellationToken);
    return Results.NoContent();
}).RequireAuthorization("OperatorOrAdmin");

// 点击总览按钮时立即向全部目标教室下发一次脉冲，并逐间返回结果。
api.MapPost("/manual-tasks/{taskId:guid}/run", async (
    Guid taskId,
    ManualTaskService service,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    var actor = context.User.Identity?.Name ?? "anonymous";
    var result = await service.RunAsync(taskId, actor, cancellationToken);
    return Results.Ok(result);
}).RequireAuthorization("OperatorOrAdmin");

// 执行摘要只读，保留最近 100 次供手动任务页展开查看。
api.MapGet("/manual-tasks/{taskId:guid}/executions", async (
    Guid taskId,
    ManualTaskService service,
    CancellationToken cancellationToken) =>
{
    var executions = await service.GetExecutionsAsync(taskId, cancellationToken);
    return Results.Ok(executions);
});

// 配置导入导出仅管理员可用；文件包含业务配置，不含账号与操作日志。
// 摄像头密码默认脱敏，只有显式传 includeSecrets=true 时才随文件导出。
api.MapGet("/config/export", async (
    bool? includeSecrets,
    ConfigTransferService service,
    CancellationToken cancellationToken) =>
    Results.Ok(await service.ExportAsync(includeSecrets ?? false, cancellationToken))
).RequireAuthorization("AdminOnly");

api.MapPost("/config/import", async (
    ConfigDocument? document,
    ConfigTransferService service,
    CancellationToken cancellationToken) =>
    Results.Ok(await service.ReplaceAsync(document, cancellationToken))
).RequireAuthorization("AdminOnly");

// SignalR 与 REST 共用 Cookie 会话；未知 API 路径返回 404，其余未匹配请求交给单页应用入口。
app.MapHub<ControlHub>("/hubs/control").RequireAuthorization();
app.Map("/api/{**path}", () => Results.NotFound());
app.MapFallbackToFile("index.html");

// 创建与修改共用同一套校验，保证一次性/每周任务的字段一致性。
static (string Name, DateTimeOffset? RunAtUtc) ValidateScheduleDefinition(ScheduleDefinitionRequest request)
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > Limits.MaxNameLength)
    {
        throw new ArgumentException($"任务名称必填且不能超过 {Limits.MaxNameLength} 个字符。");
    }
    if (!Enum.IsDefined(request.Kind))
    {
        throw new ArgumentException("不支持的任务类型。");
    }
    if (request.JoinMappingIds is null || request.JoinMappingIds.Count == 0)
    {
        throw new ArgumentException("至少需要选择一个控制点。");
    }

    DateTimeOffset? runAtUtc = null;
    if (request.Kind == ScheduleKind.Once)
    {
        if (request.RunAtLocal is null)
        {
            throw new ArgumentException("一次性任务需要填写执行时间。");
        }

        // 项目只服务单一本地时区，提交的墙上时间直接按服务器本地时间解释。
        var localRunAt = DateTime.SpecifyKind(request.RunAtLocal.Value, DateTimeKind.Unspecified);
        runAtUtc = new DateTimeOffset(localRunAt);
        if (runAtUtc <= DateTimeOffset.UtcNow)
        {
            throw new ArgumentException("一次性任务的执行时间必须晚于当前时间。");
        }
    }
    if (request.Kind == ScheduleKind.Weekly &&
        (request.WeekdayMask is < 1 or > 127 ||
         request.LocalTime < TimeSpan.Zero ||
         request.LocalTime >= TimeSpan.FromDays(1)))
    {
        throw new ArgumentException("每周任务需要选择重复日与执行时间。");
    }

    return (request.Name.Trim(), runAtUtc);
}

static (string Name, string Building, string Floor) NormalizeRoom(CreateRoomRequest request)
{
    var name = DefinitionValidation.RequiredName(request.Name, Limits.MaxNameLength, "教室");
    var building = request.Building?.Trim() ?? string.Empty;
    var floor = request.Floor?.Trim() ?? string.Empty;
    if (building.Length > Limits.MaxLocationNameLength || floor.Length > Limits.MaxLocationNameLength)
    {
        throw new ArgumentException($"楼栋与楼层名称不能超过 {Limits.MaxLocationNameLength} 个字符。");
    }

    return (name, building, floor);
}

static async Task EnsureLocationAsync(
    ControlDbContext db,
    string building,
    string floor,
    CancellationToken cancellationToken)
{
    if (building.Length == 0 || floor.Length == 0)
    {
        throw new ArgumentException("请先在配置页选择楼栋与楼层。");
    }

    var exists = await db.Floors.AnyAsync(
        item => item.Name == floor && item.Building.Name == building,
        cancellationToken);
    if (!exists)
    {
        throw new ArgumentException("所选楼栋或楼层未在配置页中定义，请重新选择。");
    }
}

static string NormalizeLocationName(string? name, string label) =>
    DefinitionValidation.RequiredName(name, Limits.MaxLocationNameLength, label);

// 创建与更新中控共用同一套字段写入。
static void ApplyControllerDefinition(
    Controller controller,
    ControllerAdapterOption adapterType,
    string host,
    int port,
    int ipid)
{
    controller.AdapterType = adapterType.Key;
    controller.Name = adapterType.DisplayName;
    controller.Host = host.Trim();
    controller.Port = port;
    controller.Ipid = ipid;
}

// 创建与更新控制点共用同一套名称和发送 Join 冲突检查。
static async Task<IResult?> FindJoinConflictAsync(
    ControlDbContext db,
    Guid controllerId,
    Guid? excludeMappingId,
    string name,
    int sendJoinNumber,
    CancellationToken cancellationToken)
{
    IQueryable<JoinMapping> nameQuery = db.JoinMappings.Where(item =>
        item.ControllerId == controllerId &&
        item.Kind == JoinKind.Digital &&
        item.Name == name);
    if (excludeMappingId is { } nameExcludeId)
    {
        nameQuery = nameQuery.Where(item => item.Id != nameExcludeId);
    }
    if (await nameQuery.AnyAsync(cancellationToken))
    {
        return JoinNameConflict(name);
    }

    IQueryable<JoinMapping> sendQuery = db.JoinMappings.AsNoTracking().Where(item =>
        item.ControllerId == controllerId &&
        item.Kind == JoinKind.Digital &&
        item.SendJoinNumber == sendJoinNumber);
    if (excludeMappingId is { } sendExcludeId)
    {
        sendQuery = sendQuery.Where(item => item.Id != sendExcludeId);
    }
    var conflictingName = await sendQuery
        .Select(item => item.Name)
        .FirstOrDefaultAsync(cancellationToken);
    return conflictingName is null ? null : SendJoinConflict(sendJoinNumber, conflictingName);
}

// 创建与更新控制点共用同一套字段写入。
static void ApplyJoinDefinition(
    JoinMapping mapping,
    string name,
    JoinMappingDefinitionRequest request)
{
    mapping.Name = name;
    mapping.SendJoinNumber = request.SendJoinNumber;
    mapping.StateJoinNumber = request.StateJoinNumber;
    mapping.EnableJoinNumber = request.EnableJoinNumber ?? 0;
    mapping.ShowConfirmationPopup = request.ShowConfirmationPopup;
}

// 发送 Join 冲突属于表单输入错误，直接返回 409，避免以异常形式穿过请求管道。
static IResult SendJoinConflict(int sendJoinNumber, string existingName) =>
    Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Operation cannot be completed",
        detail: $"发送 Join {sendJoinNumber} 已被控制点「{existingName}」占用，请改用其他发送 Join。");

// 同一中控内控制点名称唯一，冲突时同样直接返回 409。
static IResult JoinNameConflict(string existingName) =>
    Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Operation cannot be completed",
        detail: $"控制点「{existingName}」已存在，请使用其他名称。");

// 用户不存在时返回带中文 detail 的 404，避免界面只能展示通用状态文案。
static IResult UserNotFound() =>
    Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "Not found",
        detail: "用户不存在，可能已被删除。");

// 删除教室或中控前统一清理关联任务与状态快照。
static async Task DeleteControllerDependentsAsync(
    ControlDbContext db,
    ScheduleService scheduleService,
    ManualTaskService manualTaskService,
    Guid controllerId,
    CancellationToken cancellationToken)
{
    await scheduleService.DeleteForControllerAsync(controllerId, cancellationToken);
    await manualTaskService.DeleteForControllerAsync(controllerId, cancellationToken);
    var snapshots = await db.JoinSnapshots
        .Where(item => item.ControllerId == controllerId)
        .ToListAsync(cancellationToken);
    db.JoinSnapshots.RemoveRange(snapshots);
}

// 复制控制点前先清理目标教室中被覆盖的控制点及其任务，单点与整组复制共用。
static async Task RemoveJoinMappingsAsync(
    ControlDbContext db,
    ScheduleService scheduleService,
    ManualTaskService manualTaskService,
    IReadOnlyCollection<JoinMapping> mappings,
    CancellationToken cancellationToken)
{
    foreach (var mapping in mappings)
    {
        await scheduleService.DeleteForJoinMappingAsync(mapping.Id, cancellationToken);
        await manualTaskService.DeleteForJoinMappingAsync(mapping.Id, cancellationToken);
        db.JoinMappings.Remove(mapping);
    }
}

static JoinMapping CloneMapping(JoinMapping source, Guid targetControllerId, int sortOrder) =>
    new()
    {
        ControllerId = targetControllerId,
        Name = source.Name,
        Kind = JoinKind.Digital,
        SendJoinNumber = source.SendJoinNumber,
        StateJoinNumber = source.StateJoinNumber,
        EnableJoinNumber = source.EnableJoinNumber,
        ShowConfirmationPopup = source.ShowConfirmationPopup,
        SortOrder = sortOrder
    };

// 单点复制与整组复制共用目标校验：排除来源、去重，并要求全部目标存在。
static async Task<IReadOnlyList<Controller>> LoadCopyTargetControllersAsync(
    ControlDbContext db,
    IReadOnlyList<Guid>? controllerIds,
    Guid sourceControllerId,
    CancellationToken cancellationToken)
{
    var targetIds = (controllerIds ?? [])
        .Distinct()
        .Where(id => id != sourceControllerId)
        .ToList();
    if (targetIds.Count == 0)
    {
        throw new ArgumentException("请至少选择一间其他教室。");
    }

    var targets = await db.Controllers
        .Where(controller => targetIds.Contains(controller.Id))
        .ToListAsync(cancellationToken);
    if (targets.Count != targetIds.Count)
    {
        throw new KeyNotFoundException("目标中控不存在，可能已被删除。");
    }

    return targets;
}

static object ScheduleGroupPayload(Guid groupId, IReadOnlyList<ControlSchedule> schedules) => new
{
    GroupId = groupId,
    TargetIds = schedules.Select(schedule => schedule.Id).ToArray(),
    schedules[0].Name,
    schedules[0].Kind,
    schedules[0].NextRunAtUtc
};

static object ManualTaskPayload(ManualTask task) => new
{
    task.Id,
    task.Name,
    task.JoinName,
    task.ConfirmBeforeRun,
    task.SortOrder,
    Targets = task.Targets
        .OrderBy(target => target.RoomName, StringComparer.Ordinal)
        .Select(target => new
        {
            target.Id,
            target.JoinMappingId,
            RoomId = target.JoinMapping?.Controller?.RoomId,
            target.RoomName,
            target.JoinName,
            ControllerId = target.JoinMapping?.ControllerId,
            IsOnline = target.JoinMapping?.Controller?.IsOnline ?? false
        })
};

static async Task SeedLocationsAsync(ControlDbContext db, CancellationToken cancellationToken)
{
    // 升级旧数据库时，从已有教室字段补建楼栋/楼层选项；新库不预置空数据。
    if (await db.Buildings.AnyAsync(cancellationToken))
    {
        return;
    }

    var pairs = await db.Rooms.AsNoTracking()
        .Where(room => room.Building != "" && room.Floor != "")
        .Select(room => new { room.Building, room.Floor })
        .Distinct()
        .ToListAsync(cancellationToken);
    if (pairs.Count == 0)
    {
        return;
    }

    var buildings = new Dictionary<string, Building>();
    var sortIndex = 0;
    foreach (var pair in pairs.OrderBy(item => item.Building).ThenBy(item => item.Floor))
    {
        if (!buildings.TryGetValue(pair.Building, out var building))
        {
            building = new Building { Name = pair.Building, SortOrder = sortIndex++ };
            buildings[pair.Building] = building;
            db.Buildings.Add(building);
        }

        if (building.Floors.All(floor => floor.Name != pair.Floor))
        {
            building.Floors.Add(new Floor { Name = pair.Floor });
        }
    }

    await db.SaveChangesAsync(cancellationToken);
}

await app.RunAsync();

// 供 WebApplicationFactory 集成测试定位入口点。
public partial class Program;
