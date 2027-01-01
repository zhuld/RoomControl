using Microsoft.AspNetCore.Routing;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>判断请求是否进入审计并归入日志分类。</summary>
internal static partial class AuditRequestClassifier
{
    /// <summary>判断请求是否需要审计：/api/ 下的写操作，以及敏感读取（配置导出、录像下载、备份列表）；跳过界面偏好设置。</summary>
    /// <param name="context">当前 HTTP 上下文。</param>
    /// <returns>需要审计时返回 <c>true</c>。</returns>
    public static bool IsAuditedRequest(HttpContext context)
    {
        var method = context.Request.Method;
        var path = NormalizePath(context.Request.Path.Value);
        if (path.Equals("/api/auth/ui-preferences", StringComparison.OrdinalIgnoreCase) ||
            !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (HttpMethods.IsPost(method) ||
            HttpMethods.IsPut(method) ||
            HttpMethods.IsPatch(method) ||
            HttpMethods.IsDelete(method))
        {
            return true;
        }

        if (!HttpMethods.IsGet(method))
        {
            return false;
        }

        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? string.Empty;
        // 日志查询自身不写审计，避免每次翻页产生新记录破坏分页稳定性并自我放大日志量。
        return IsConfigExportRequest(path, route) ||
            path.Equals("/api/backups", StringComparison.OrdinalIgnoreCase) ||
            RecordingDownloadPattern().IsMatch(path) ||
            TrashDownloadPattern().IsMatch(path);
    }

    /// <summary>去掉末尾斜杠并保留根路径，避免尾斜杠写法绕过精确路径判断。</summary>
    public static string NormalizePath(string? path)
    {
        var value = path ?? string.Empty;
        return value.Length > 1 ? value.TrimEnd('/') : value;
    }

    /// <summary>判断请求是否为配置导出端点，同时兼容路由模板与规范化后的请求路径。</summary>
    public static bool IsConfigExportRequest(string path, string route)
    {
        var normalizedRoute = route.TrimEnd('/');
        return path.Equals("/api/config/export", StringComparison.OrdinalIgnoreCase) ||
            normalizedRoute.Equals("/api/config/export", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析查询参数是否表示 true（不区分大小写，兼容模型绑定接受的布尔写法）。</summary>
    public static bool IsTruthyQueryValue(Microsoft.Extensions.Primitives.StringValues values)
    {
        foreach (var value in values)
        {
            if (bool.TryParse(value, out var parsed))
            {
                return parsed;
            }
        }
        return false;
    }

    /// <summary>匹配录像片段下载/预览端点：/api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}。</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^/api/rooms/[^/]+/camera/recordings/[^/]+/[^/]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex RecordingDownloadPattern();

    /// <summary>匹配回收站录像下载端点：/api/camera/recordings/trash/{trashId}，仅限 GUID，排除静态子路径。</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^/api/camera/recordings/trash/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex TrashDownloadPattern();

    /// <summary>按路由前缀把写操作归入认证、摄像头、任务、控制或配置分类。</summary>
    /// <param name="path">请求路径。</param>
    /// <returns>日志分类常量。</returns>
    public static string GetCategory(string path)
    {
        if (path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Authentication;
        }
        if (path.Contains("/camera/ptz", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/camera/recordings", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/camera/whep", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/cameras", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Camera;
        }
        // 定时任务与手动任务的改动都归入「任务」分类，界面按同一栏筛选。
        if (path.StartsWith("/api/schedules", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Schedule;
        }
        // 手动任务的执行属于人工下发，其余定义变更与定时任务一样记入任务分类。
        if (path.StartsWith("/api/manual-tasks", StringComparison.OrdinalIgnoreCase))
        {
            return path.EndsWith("/run", StringComparison.OrdinalIgnoreCase)
                ? AuditLogCategories.Control
                : AuditLogCategories.Schedule;
        }
        if (path.EndsWith("/pulse", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/analog", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/serial", StringComparison.OrdinalIgnoreCase))
        {
            return AuditLogCategories.Control;
        }
        return AuditLogCategories.Configuration;
    }
}
