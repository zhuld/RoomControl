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
using RoomControl.Api.Services;
using RoomControl.Gateway;

namespace RoomControl.Api.Startup;

/// <summary>启动期需要传给管道与初始化步骤的路径信息。</summary>
public sealed record RoomControlRuntime(
    string LogDirectory,
    bool LogDirectoryReady,
    bool IsOpenApiGeneration);

/// <summary>集中注册数据库、认证、限流、后台任务与业务服务。</summary>
public static class RoomControlServiceRegistration
{
    /// <summary>--init-database 必须最后覆盖 .env，确保一次性建库同时创建核心库与媒体库。</summary>
    internal static void ApplyDatabaseInitializationMode(IConfigurationBuilder configuration)
    {
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MediaHost:Mode"] = MediaHostConfiguration.InProcess,
            ["ControllerGateway:Mode"] = ControllerGatewayConfiguration.InProcess
        });
    }

    /// <summary>执行添加Room Control处理。</summary>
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
        // logDirectoryReady：保存log Directory Ready值。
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
            // workspace：保存workspace值。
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
        var remoteMedia = MediaHostConfiguration.IsRemote(builder.Configuration);
        Uri? mediaEndpoint = remoteMedia ? MediaHostConfiguration.ResolveEndpoint(builder.Configuration) : null;
        string? mediaKey = remoteMedia ? MediaHostConfiguration.ResolveKey(builder.Configuration) : null;
        // siteTimeZone：保存site Time Zone值。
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
            // dataProtectionKeys：保存data Protection Keys值。
            var dataProtectionKeys = StartupConfigurationValidator.PrepareKeysDirectory(builder.Configuration);
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys));
        }

        // connectionString：保存connection String值。
        var connectionString = builder.Configuration.GetConnectionString("RoomControl")!;
        var mediaConnectionString = remoteMedia ? null : MediaStorageConnectionString.Resolve(
            builder.Configuration, connectionString);
        // knownForwardedProxies：保存known Forwarded Proxies值。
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
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
                .AddHttpMessageHandler(() => new InternalHttpSignatureHandler(mediaKey!));
        }

        AddCookieAuthentication(builder);
        builder.Services.AddSignalR();
        // 账号被禁用、删除、降权或改密后立即断开其 SignalR 长连接，并定期复核兜底。
        builder.Services.AddSingleton<RealtimeConnectionRegistry>();
        builder.Services.AddHostedService<RealtimeConnectionMonitor>();
        // 从端点元数据生成机器可读契约，避免接口文档只能靠手写维护。
        builder.Services.AddOpenApi();
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            // 默认仅信任本机代理；远程代理必须通过 ForwardedHeaders:KnownProxies 显式加入信任列表。
            options.ForwardedHeaders =
                ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            // proxy：当前循环迭代出的元素。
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
        // entryAssembly：保存entry Assembly值。
        var entryAssembly = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        return entryAssembly is not null &&
            entryAssembly.Contains("getdocument", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>执行添加Cookie Authentication处理。</summary>
    private static void AddCookieAuthentication(WebApplicationBuilder builder)
    {
        // Cookie 在每次请求时重新核验账号状态和角色，使管理员变更立即生效。
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "RoomControl.Auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                // requireHttps：保存require Https值。
                var requireHttps = builder.Configuration.GetValue("Authentication:RequireHttps", false);
                options.Cookie.SecurePolicy = requireHttps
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
                    // username：保存username值。
                    var username = context.Principal?.Identity?.Name;
                    // session：保存session值。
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

                    // roleName：保存名称。
                    var roleName = session.Value.Role.ToName();
                    // cookieStamp：保存cookie Stamp值。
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

                    // userId：user Id唯一标识。
                    var userId = session.Value.UserId.ToString();
                    // cookieUserId：cookie User Id唯一标识。
                    var cookieUserId = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    if (cookieUserId is not null && cookieUserId != userId)
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                        return;
                    }

                    if (context.Principal?.FindFirst(ClaimTypes.Role)?.Value == roleName &&
                        cookieStamp is not null && cookieUserId == userId)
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
                        ],
                        CookieAuthenticationDefaults.AuthenticationScheme,
                        ClaimTypes.Name,
                        ClaimTypes.Role);
                    context.ReplacePrincipal(new ClaimsPrincipal(identity));
                    context.ShouldRenew = true;
                };
            });
    }

    /// <summary>执行添加Rate Limiting处理。</summary>
    private static void AddRateLimiting(WebApplicationBuilder builder)
    {
        // 默认值与生产一致；测试宿主可通过配置放宽，避免并行用例被同一 IP 的限流误伤。
        var loginPermitLimit = Math.Max(1, builder.Configuration.GetValue("RateLimiting:LoginPermitLimit", 20));
        // apiPermitLimit：保存api Permit Limit值。
        var apiPermitLimit = Math.Max(1, builder.Configuration.GetValue("RateLimiting:ApiPermitLimit", 300));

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

    /// <summary>执行添加Background Services处理。</summary>
    private static void AddBackgroundServices(WebApplicationBuilder builder, SiteTimeZone siteTimeZone, bool remoteMedia)
    {
        // 注册后台基础设施及业务服务；控制器连接服务同时作为托管后台任务运行。
        builder.Services.AddQuartz(quartz =>
        {
            // auditLogCleanupJobKey：保存键值。
            var auditLogCleanupJobKey = new JobKey("audit-log-cleanup");
            quartz.AddJob<AuditLogCleanupJob>(options => options.WithIdentity(auditLogCleanupJobKey));
            // 每日凌晨 3 点（站点时区）按保留天数清理过期日志，避免审计表无限增长。
            quartz.AddTrigger(options => options
                .ForJob(auditLogCleanupJobKey)
                .WithIdentity("audit-log-cleanup-trigger")
                .WithCronSchedule("0 0 3 * * ?", schedule => schedule.InTimeZone(siteTimeZone.TimeZone)));

            // recordingTrashJobKey：保存键值。
            var recordingTrashJobKey = new JobKey("recording-trash-cleanup");
            quartz.AddJob<RecordingTrashCleanupJob>(options => options.WithIdentity(recordingTrashJobKey));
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
                AllowAutoRedirect = false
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
        builder.Services.AddHttpClient("MediaMtxHealth").RemoveAllLoggers();
        builder.Services.AddHttpClient<MediaMtxClient>(client =>
            client.Timeout = TimeSpan.FromSeconds(10));
        builder.Services.AddSingleton<IControlCommandSender>(services =>
            services.GetRequiredService<ControllerConnectionService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<JoinStatePipeline>());
        builder.Services.AddHostedService(services => services.GetRequiredService<ControllerConnectionService>());
        builder.Services.AddHostedService(services => services.GetRequiredService<ControllerTrafficMonitor>());
        builder.Services.AddSingleton<ScheduleService>();
        builder.Services.AddHostedService<ScheduleReconciliationService>();
        builder.Services.AddSingleton<ManualTaskService>();
        builder.Services.AddSingleton<ConfigTransferService>();
    }
}
