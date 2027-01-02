using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Quartz;
using Serilog;
using Serilog.Events;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Realtime;
using RoomControl.Api.Services;
using RoomControl.Gateway;

namespace RoomControl.Api.Startup;

/// <summary>启动期需要传给管道与初始化步骤的运行时信息。</summary>
/// <param name="LogDirectory">API 日志文件的写入目录。</param>
/// <param name="LogDirectoryReady">日志目录是否已创建且可写；为 false 时仅输出控制台日志。</param>
/// <param name="IsOpenApiGeneration">当前进程是否处于 OpenAPI 文档生成模式。</param>
public sealed record RoomControlRuntime(
    string LogDirectory,
    bool LogDirectoryReady,
    bool IsOpenApiGeneration);

/// <summary>集中注册数据库、认证、限流、后台任务与业务服务。</summary>
public static class RoomControlServiceRegistration
{
    /// <summary>--init-database 必须最后覆盖 .env，确保一次性建库同时创建核心库与媒体库。</summary>
    /// <param name="configuration">待追加内存配置的配置构建器。</param>
    internal static void ApplyDatabaseInitializationMode(IConfigurationBuilder configuration)
    {
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MediaHost:Mode"] = MediaHostConfiguration.InProcess,
            ["ControllerGateway:Mode"] = ControllerGatewayConfiguration.InProcess
        });
    }

    /// <summary>注册 RoomControl 所需的配置校验、数据库、认证、限流、后台任务与业务服务。</summary>
    /// <param name="builder">Web 应用构建器。</param>
    /// <param name="initializeDatabaseOnly">是否为只建库、不启动服务的安装模式。</param>
    /// <returns>管道与启动初始化阶段共用的运行时信息。</returns>
    public static RoomControlRuntime AddRoomControl(
        this WebApplicationBuilder builder,
        bool initializeDatabaseOnly = false)
    {
        // 开发环境自动读取仓库根目录 .env，避免依赖特定调试器的 envFile 能力。
        DotEnvConfiguration.LoadIfPresent(builder);
        if (initializeDatabaseOnly)
        {
            ApplyDatabaseInitializationMode(builder.Configuration);
        }

        // 以 Windows 服务运行时自动切换内容根目录与生命周期；普通进程启动不受影响。
        builder.Host.UseWindowsService(options => options.ServiceName = "RoomControl");
        // 所有接口均为小体积 JSON；限制请求体大小，避免超长正文占用内存和 CPU。
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);

        // 结构化日志：控制台供托盘捕获，滚动文件写入数据目录；目录不可写时降级为仅控制台。
        var logDirectory = LogPaths.ResolveDirectory(builder.Configuration);
        // 目录创建失败不阻止启动，后续写文件日志会关闭并仅保留控制台输出。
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

        // 构建期 OpenAPI 生成会加载本程序集并执行到这里；为它提供内存数据库，
        // 避免依赖部署配置，同时不改变正常启动的严格校验。
        var isOpenApiGeneration = IsOpenApiDocumentGeneration();
        if (isOpenApiGeneration)
        {
            // 文档生成使用系统临时目录，避免在部署目录产生日志或数据库文件。
            var workspace = Path.Combine(Path.GetTempPath(), "roomcontrol-openapi");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:RoomControl"] = "Data Source=:memory:",
                ["ConnectionStrings:Media"] = "Data Source=:memory:",
                ["MediaHost:Mode"] = MediaHostConfiguration.InProcess,
                ["ControllerGateway:Mode"] = ControllerGatewayConfiguration.InProcess,
                ["SingleInstance:Enabled"] = "false",
                ["Diagnostics:LogDirectory"] = Path.Combine(workspace, "logs"),
                ["Authentication:AdminUser"] = "openapi-generation",
                ["Authentication:AdminPassword"] = "openapi-generation",
                ["Authentication:AllowInsecureHttp"] = "true",
                ["Camera:MediaMtx:Enabled"] = "false",
            });
        }

        // 配置错误在启动阶段直接失败，避免部署完成后才在首个请求上暴露。
        StartupConfigurationValidator.Validate(builder.Configuration, builder.Environment);
        StartupConfigurationValidator.ValidateControllerGateway(builder.Configuration);
        // 媒体读写默认由独立 RoomControl.Media.Host 进程承担；仅显式配置 InProcess 时回退到 API 进程内。
        MediaHostConfiguration.Validate(builder.Configuration);
        if (SchedulerHostConfiguration.IsRemote(builder.Configuration))
        {
            SchedulerHostConfiguration.ResolveEndpoint(builder.Configuration);
            SchedulerHostConfiguration.ResolveKey(builder.Configuration);
        }
        if (RealtimeHostConfiguration.IsRemote(builder.Configuration))
        {
            RealtimeHostConfiguration.ResolveEndpoint(builder.Configuration);
            RealtimeHostConfiguration.ResolveKey(builder.Configuration);
        }
        var remoteMedia = MediaHostConfiguration.IsRemote(builder.Configuration);
        Uri? mediaEndpoint = remoteMedia ? MediaHostConfiguration.ResolveEndpoint(builder.Configuration) : null;
        string? mediaKey = remoteMedia ? MediaHostConfiguration.ResolveKey(builder.Configuration) : null;
        // 站点时区决定每日清理与备份等 Quartz 触发器的本地执行时刻。
        var siteTimeZone = new SiteTimeZone(builder.Configuration);

        // 单实例约束：同一 SQLite 文件只允许一个 API 进程，避免定时任务与设备连接重复执行。
        builder.Services.AddSingleton(SingleInstanceLock.Acquire(builder.Configuration));

        // 文档生成不处理实际会话或密文；正常运行时密钥环必须持久化。
        var dataProtection = builder.Services.AddDataProtection().SetApplicationName("RoomControl");
        if (isOpenApiGeneration)
        {
            dataProtection.UseEphemeralDataProtectionProvider();
        }
        else
        {
            // 密钥环持久化到磁盘，重启后既有登录 Cookie 与加密数据仍可解密。
            var dataProtectionKeys = StartupConfigurationValidator.PrepareKeysDirectory(builder.Configuration);
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys));
        }

        // 核心库连接串已由启动校验保证存在；进程内媒体模式再解析媒体库连接串。
        var connectionString = builder.Configuration.GetConnectionString("RoomControl")!;
        var mediaConnectionString = remoteMedia ? null : MediaStorageConnectionString.Resolve(
            builder.Configuration, connectionString);
        // 仅信任显式配置的反向代理，其余来源的转发头会被忽略。
        var knownForwardedProxies = StartupConfigurationValidator.ResolveKnownProxies(builder.Configuration);

        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        // 平台只使用 SQLite：单站点内网部署无需额外数据库服务，模型与迁移均可按 SQLite 优化。
        builder.Services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connectionString));
        if (!remoteMedia)
        {
            builder.Services.AddDbContextFactory<MediaDbContext>(options => options.UseSqlite(mediaConnectionString));
            if (builder.Configuration.GetValue("SingleInstance:Enabled", true))
                builder.Services.AddSingleton(_ => new MediaStorageLock(SingleInstanceLock.AcquireDatabase(mediaConnectionString)));
        }
        else
        {
            builder.Services.AddHttpClient("media-host", client =>
            {
                client.BaseAddress = mediaEndpoint;
                client.Timeout = TimeSpan.FromSeconds(30);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                // 内部通信只直连配置的本机/内网端点，不经过系统代理，避免响应被代理篡改。
                UseProxy = false
            }).AddHttpMessageHandler(() => new InternalHttpSignatureHandler(mediaKey!));
        }

        AddCookieAuthentication(builder);
        builder.Services.AddSingleton<RealtimeConnectionRegistry>();
        builder.Services.AddSingleton<RealtimeSessionValidator>();
        builder.Services.AddHostedService<RealtimeConnectionMonitor>();
        // 实时状态通道默认进程内；Remote 模式由独立实时宿主接管 WebSocket。
        if (RealtimeHostConfiguration.IsRemote(builder.Configuration))
        {
            var realtimeEndpoint = RealtimeHostConfiguration.ResolveEndpoint(builder.Configuration).ToString().TrimEnd('/') + "/";
            var realtimeKey = RealtimeHostConfiguration.ResolveKey(builder.Configuration);
            builder.Services.AddHttpClient("RealtimeHost", client =>
            {
                client.BaseAddress = new Uri(realtimeEndpoint);
                client.Timeout = TimeSpan.FromSeconds(10);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false
            }).AddHttpMessageHandler(() => new InternalHttpSignatureHandler(realtimeKey));
            builder.Services.AddSingleton<IRealtimeNotifier>(services =>
                new RemoteRealtimeNotifier(
                    services.GetRequiredService<IHttpClientFactory>().CreateClient("RealtimeHost")));
            builder.Services.AddSingleton<RemoteRealtimeWebSocketProxy>();
        }
        else
        {
            builder.Services.AddSingleton<RealtimeHub>();
            builder.Services.AddSingleton<IRealtimeNotifier, RealtimeNotifier>();
            builder.Services.AddSingleton<ControlWebSocketHandler>();
        }
        // 从端点元数据生成机器可读契约，避免接口文档只能靠手写维护。
        builder.Services.AddOpenApi();
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            // 默认仅信任本机代理；远程代理必须通过 ForwardedHeaders:KnownProxies 显式加入信任列表。
            options.ForwardedHeaders =
                ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            // 将受信任代理加入白名单，供后续限流与 Cookie 安全策略读取真实客户端信息。
            foreach (var proxy in knownForwardedProxies)
            {
                options.KnownProxies.Add(proxy);
            }
        });

        AddRateLimiting(builder);
        builder.Services.AddSingleton<MediaMtxProcessService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<MediaMtxProcessService>());
        builder.Services.AddSingleton<ITrayCommandClient, TrayCommandClient>();
        builder.Services.AddSingleton<IModuleHostController, ModuleHostController>();
        builder.Services.AddSingleton<ModuleControlService>();
        AddBackgroundServices(builder, siteTimeZone, remoteMedia);

        // 角色策略供 REST 端点与实时通道使用；角色声明来自每次请求重新校验后的会话。
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("AdminOnly", policy =>
                policy.RequireClaim(ClaimTypes.Role, UserRoleExtensions.AdminName));
            options.AddPolicy("OperatorOrAdmin", policy => policy.RequireAssertion(ctx =>
                ctx.User.IsInRole(UserRoleExtensions.AdminName) ||
                ctx.User.IsInRole(UserRoleExtensions.OperatorName)));
        });

        return new RoomControlRuntime(logDirectory, logDirectoryReady, isOpenApiGeneration);
    }

    /// <summary>
    /// 判断当前进程是否由 Microsoft.Extensions.ApiDescription.Server 的文档生成工具启动。
    /// 工具通过 dotnet-getdocument.dll 加载应用程序集，命令行首项即为该工具。
    /// </summary>
    private static bool IsOpenApiDocumentGeneration()
    {
        // 文档生成工具以 dotnet-getdocument 作为入口程序集加载本程序集。
        var entryAssembly = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        return entryAssembly is not null &&
            entryAssembly.Contains("getdocument", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>注册 Cookie 认证：接口未登录/无权限时返回 401/403，并在每次请求重新校验会话。</summary>
    /// <param name="builder">Web 应用构建器。</param>
    private static void AddCookieAuthentication(WebApplicationBuilder builder)
    {
        // 滑动过期之外再设置绝对会话寿命，避免活跃会话无限续期；默认 24 小时，可配置为 1–168 小时。
        var absoluteSessionLifetime = SessionLifetime.GetAbsoluteLifetime(builder.Configuration);
        // Cookie 在每次请求时重新核验账号状态和角色，使管理员变更立即生效。
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "RoomControl.Auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                // 显式要求 HTTPS 时强制安全 Cookie，否则跟随请求协议以兼容内网纯 HTTP 部署。
                var requireHttps = builder.Configuration.GetValue("Authentication:RequireHttps", false);
                options.Cookie.SecurePolicy = requireHttps
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = SessionLifetime.SlidingLifetime;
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
                    // 会话记录包含当前角色、安全戳与用户 ID；账号被删除或禁用时返回 null。
                    var username = context.Principal?.Identity?.Name;
                    var session = string.IsNullOrWhiteSpace(username)
                        ? null
                        : context.HttpContext.RequestServices.GetRequiredService<UserService>()
                            .GetActiveSession(username);
                    if (session is null)
                    {
                        // 账号被删除或禁用后立即失效，不再等待 Cookie 自然过期。
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(
                            CookieAuthenticationDefaults.AuthenticationScheme);
                        return;
                    }

                    // 角色以数据库当前值为准，不信任 Cookie 中可能过期的旧角色声明。
                    var roleName = session.Value.Role.ToName();
                    var cookieStamp = context.Principal?.FindFirst(UserService.SecurityStampClaimType)?.Value;
                    // 密码被修改或重置后安全戳会变化，旧 Cookie 立即失效，避免被盗会话继续使用。
                    if (!string.IsNullOrEmpty(session.Value.SecurityStamp) &&
                        !string.Equals(cookieStamp, session.Value.SecurityStamp, StringComparison.Ordinal))
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(
                            CookieAuthenticationDefaults.AuthenticationScheme);
                        return;
                    }

                    // 核对用户 ID，防止用户名被回收给新账号后旧 Cookie 仍可复用。
                    var userId = session.Value.UserId.ToString();
                    var cookieUserId = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    if (cookieUserId is not null && cookieUserId != userId)
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                        return;
                    }

                    // 绝对会话寿命不随滑动续期延长；旧版 Cookie 缺少签发时间时在本次校验中补写当前时间。
                    var now = DateTimeOffset.UtcNow;
                    var issuedClaim = context.Principal?.FindFirst(UserService.SessionIssuedClaimType)?.Value;
                    var hasIssuedAt = long.TryParse(
                        issuedClaim, NumberStyles.Integer, CultureInfo.InvariantCulture, out var issuedUnix) &&
                        issuedUnix <= now.ToUnixTimeSeconds() + 60;
                    if (issuedClaim is not null &&
                        (!hasIssuedAt || now - DateTimeOffset.FromUnixTimeSeconds(issuedUnix) > absoluteSessionLifetime))
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                        return;
                    }

                    var issuedValue = hasIssuedAt
                        ? issuedClaim!
                        : now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

                    if (context.Principal?.FindFirst(ClaimTypes.Role)?.Value == roleName &&
                        cookieStamp is not null && cookieUserId == userId && hasIssuedAt)
                    {
                        return;
                    }

                    // 角色被管理员调整后同步到当前 Cookie，避免旧权限继续生效。
                    var identity = new ClaimsIdentity(
                        [
                            new Claim(ClaimTypes.Name, username!),
                            new Claim(ClaimTypes.NameIdentifier, userId),
                            new Claim(ClaimTypes.Role, roleName),
                            new Claim(UserService.SecurityStampClaimType, session.Value.SecurityStamp),
                            new Claim(UserService.SessionIssuedClaimType, issuedValue),
                        ],
                        CookieAuthenticationDefaults.AuthenticationScheme,
                        ClaimTypes.Name,
                        ClaimTypes.Role);
                    context.ReplacePrincipal(new ClaimsPrincipal(identity));
                    context.ShouldRenew = true;
                };
            });
    }

    /// <summary>注册按客户端 IP 划分的登录、通用 API 与录像分段读取限流策略。</summary>
    /// <param name="builder">Web 应用构建器。</param>
    private static void AddRateLimiting(WebApplicationBuilder builder)
    {
        // 默认值与生产一致；测试宿主可通过配置放宽，避免并行用例被同一 IP 的限流误伤。
        var loginPermitLimit = Math.Max(1, builder.Configuration.GetValue("RateLimiting:LoginPermitLimit", 20));
        // 通用 API 每分钟每 IP 的请求上限，配置下限为 1 防止误配置为 0 导致全部请求被拒。
        var apiPermitLimit = Math.Max(1, builder.Configuration.GetValue("RateLimiting:ApiPermitLimit", 300));
        // 匿名品牌、版本与健康探针单独限流，避免绕过受保护的 API 配额耗尽数据库或探活资源。
        var publicPermitLimit = Math.Max(1, builder.Configuration.GetValue("RateLimiting:PublicPermitLimit", 120));
        // MediaMTX 鉴权回调独立限流，避免占满通用 API 配额或与普通接口互相影响。
        var mediaMtxAuthPermitLimit = Math.Max(1,
            builder.Configuration.GetValue("RateLimiting:MediaMtxAuthPermitLimit", 120));

        // 对公开登录入口限流，避免凭据被高频尝试。
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("login", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = loginPermitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
            // 匿名公共端点独立限流，防止未认证流量消耗数据库、磁盘探活与媒体探活资源。
            options.AddPolicy("public", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = publicPermitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
            // MediaMTX 鉴权回调独立限流；合法播放回调通常来自回环地址，不与外部接口共享额度。
            options.AddPolicy("mediamtx-auth", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = mediaMtxAuthPermitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
            // 其余 API 端点统一限流，防止公开接口被高频枚举或滥用导致拒绝服务。
            options.AddPolicy("api", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = apiPermitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
            // 分片 MP4 预览可能连续读取数百个 Range；单独限流，避免耗尽登录和控制接口的额度。
            options.AddPolicy("recording", context =>
                RateLimitPartition.GetTokenBucketLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = 300,
                        TokensPerPeriod = 150,
                        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                        AutoReplenishment = true,
                        QueueLimit = 16,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                    }));
        });
    }

    /// <summary>注册 Quartz 定时任务、领域服务以及进程内或远程的媒体与中控网关实现。</summary>
    /// <param name="builder">Web 应用构建器。</param>
    /// <param name="siteTimeZone">用于解释定时任务 Cron 表达式的站点时区。</param>
    /// <param name="remoteMedia">媒体读写是否由独立的媒体宿主进程承担。</param>
    private static void AddBackgroundServices(WebApplicationBuilder builder, SiteTimeZone siteTimeZone, bool remoteMedia)
    {
        // 注册后台基础设施及业务服务；控制器连接服务同时作为托管后台任务运行。
        builder.Services.AddQuartz(quartz =>
        {
            // 任务使用固定 JobKey，重启后按同名识别并替换旧调度。
            var auditLogCleanupJobKey = new JobKey("audit-log-cleanup");
            quartz.AddJob<AuditLogCleanupJob>(options => options.WithIdentity(auditLogCleanupJobKey));
            // 每日凌晨 3 点（站点时区）按保留天数清理过期日志，避免审计表无限增长。
            quartz.AddTrigger(options => options
                .ForJob(auditLogCleanupJobKey)
                .WithIdentity("audit-log-cleanup-trigger")
                .WithCronSchedule("0 0 3 * * ?", schedule => schedule.InTimeZone(siteTimeZone.TimeZone)));

            var recordingTrashJobKey = new JobKey("recording-trash-cleanup");
            quartz.AddJob<RecordingTrashCleanupJob>(options => options.WithIdentity(recordingTrashJobKey));
            // 每日凌晨 3:10（站点时区）清理超过保留期的回收站录像，与审计清理错峰执行。
            quartz.AddTrigger(options => options.ForJob(recordingTrashJobKey)
                .WithIdentity("recording-trash-cleanup-trigger")
                .WithCronSchedule("0 10 3 * * ?", schedule => schedule.InTimeZone(siteTimeZone.TimeZone)));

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
        builder.Services.AddSingleton<MediaMtxPlaybackTokenStore>();
        builder.Services.AddSingleton<MediaMtxRelayTokenStore>();
        builder.Services.AddSingleton<CameraWhepSessionStore>();
        builder.Services.AddScoped<UserService>();
        builder.Services.AddSingleton<AuditLogWriter>();
        builder.Services.AddSingleton<AuditLogRetentionService>();
        builder.Services.AddScoped<AuditLogTargetResolver>();
        builder.Services.AddSingleton<ControllerAdapterFactory>();
        builder.Services.AddSingleton<IControllerAdapterFactory>(services =>
            services.GetRequiredService<ControllerAdapterFactory>());
        // CIP 网关默认由独立 RoomControl.Gateway.Host 进程承载；仅显式配置 InProcess 时回退到 API 进程内。
        if (ControllerGatewayConfiguration.IsRemote(builder.Configuration))
        {
            var gatewayEndpoint = ControllerGatewayConfiguration.ResolveEndpoint(builder.Configuration)
                .ToString().TrimEnd('/') + "/";
            var gatewaySharedKey = ControllerGatewayConfiguration.ResolveKey(builder.Configuration);
            builder.Services.AddHttpClient("ControllerGateway", client =>
            {
                client.BaseAddress = new Uri(gatewayEndpoint);
                client.Timeout = TimeSpan.FromSeconds(10);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false
            }).AddHttpMessageHandler(() => new InternalHttpSignatureHandler(gatewaySharedKey));
            builder.Services.AddSingleton<RemoteControllerGateway>(services =>
                new RemoteControllerGateway(
                    services.GetRequiredService<IHttpClientFactory>().CreateClient("ControllerGateway"),
                    services.GetRequiredService<ILogger<RemoteControllerGateway>>()));
            builder.Services.AddSingleton<IControllerGateway>(services =>
                services.GetRequiredService<RemoteControllerGateway>());
            builder.Services.AddHostedService(services =>
                services.GetRequiredService<RemoteControllerGateway>());
        }
        else
        {
            builder.Services.AddSingleton<InProcessControllerGateway>();
            builder.Services.AddSingleton<IControllerGateway>(services =>
                services.GetRequiredService<InProcessControllerGateway>());
        }
        builder.Services.AddSingleton<ControllerConfigNotifier>();
        builder.Services.AddSingleton<ICameraSecretProtector, CameraSecretProtector>();
        builder.Services.AddSingleton<OnvifPtzClient>();
        builder.Services.AddSingleton<IsapiPtzClient>();
        builder.Services.AddSingleton<CameraPtzClient>();
        builder.Services.AddSingleton<RoomControlDiagnostics>();
        builder.Services.AddSingleton<BackupService>();
        builder.Services.AddSingleton<MediaRoomCatalog>();
        builder.Services.AddSingleton<IMediaRoomCatalog>(services =>
            services.GetRequiredService<MediaRoomCatalog>());
        builder.Services.AddSingleton<MediaOperationCoordinator>();
        if (remoteMedia)
        {
            builder.Services.AddSingleton<RemoteMediaService>(services => new RemoteMediaService(
                services.GetRequiredService<IHttpClientFactory>().CreateClient("media-host"),
                services.GetRequiredService<MediaOperationCoordinator>()));
            builder.Services.AddSingleton<IMediaService>(services => services.GetRequiredService<RemoteMediaService>());
            builder.Services.AddSingleton<IMediaBackupSource>(services => services.GetRequiredService<RemoteMediaService>());
        }
        else
        {
            builder.Services.AddSingleton<MediaStorageMigrator>();
            builder.Services.AddSingleton<MediaStorageRollbackService>();
            builder.Services.AddSingleton<CameraRecordingService>();
            builder.Services.AddSingleton<IMediaService>(services => services.GetRequiredService<CameraRecordingService>());
        }
        builder.Services.AddSingleton<RecordingPreviewService>();
        builder.Services.AddHostedService<CameraRecordingReconciliationService>();
        builder.Services.AddSingleton<ControllerStateStore>();
        builder.Services.AddSingleton<JoinStatePipeline>();
        builder.Services.AddSingleton<ControllerTrafficMonitor>();
        builder.Services.AddSingleton<ControllerConnectionService>();
        builder.Services.AddHttpClient("MediaMtxHealth")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false
            })
            .RemoveAllLoggers();
        builder.Services.AddHttpClient<MediaMtxClient>(client =>
                client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false
            });
        builder.Services.AddSingleton<IControlCommandSender>(services =>
            services.GetRequiredService<ControllerConnectionService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<JoinStatePipeline>());
        builder.Services.AddHostedService(services => services.GetRequiredService<ControllerConnectionService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<ControllerTrafficMonitor>());
        if (SchedulerHostConfiguration.IsRemote(builder.Configuration))
        {
            var schedulerEndpoint = SchedulerHostConfiguration.ResolveEndpoint(builder.Configuration).ToString().TrimEnd('/') + "/";
            var schedulerKey = SchedulerHostConfiguration.ResolveKey(builder.Configuration);
            builder.Services.AddHttpClient("SchedulerHost", client =>
            {
                client.BaseAddress = new Uri(schedulerEndpoint);
                client.Timeout = TimeSpan.FromSeconds(10);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false
            }).AddHttpMessageHandler(() => new InternalHttpSignatureHandler(schedulerKey));
        }
        builder.Services.AddSingleton<ScheduleService>();
        if (!SchedulerHostConfiguration.IsRemote(builder.Configuration))
        {
            builder.Services.AddHostedService<ScheduleReconciliationService>();
        }
        builder.Services.AddSingleton<ManualTaskService>();
        builder.Services.AddSingleton<ConfigTransferService>();
    }
}
