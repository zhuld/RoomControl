namespace RoomControl.Api.Services;

/// <summary>日志目录解析；生产环境由部署脚本指向数据目录，开发环境落到程序目录下的 logs。</summary>
public static class LogPaths
{
    /// <summary>解析日志目录：优先使用配置 Diagnostics:LogDirectory，否则回退到程序目录下的 logs。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>规范化为绝对路径的日志目录。</returns>
    public static string ResolveDirectory(IConfiguration configuration)
    {
        // 配置了目录则规范化绝对路径，并限制在应用程序目录或数据目录内，防止配置被指向任意路径。
        var configured = configuration["Diagnostics:LogDirectory"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var fullPath = Path.GetFullPath(configured.Trim());
            var inMemoryDatabase = (configuration.GetConnectionString("RoomControl") ?? string.Empty)
                .Contains(":memory:", StringComparison.OrdinalIgnoreCase);
            if (!inMemoryDatabase && !LocalPathPolicy.IsAllowed(configuration, fullPath))
            {
                throw new InvalidOperationException(
                    $"日志目录必须位于应用程序目录或数据目录下，禁止指向上级或其他盘符：{configured}");
            }
            return fullPath;
        }

        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    /// <summary>创建目录并验证可写；失败时返回 false，由调用方降级为仅控制台日志。</summary>
    /// <param name="path">待准备的日志目录。</param>
    /// <returns>目录存在且探测文件可写时返回 true。</returns>
    /// <remarks>通过创建并删除临时探测文件确认实际可写；仅将 I/O 与权限异常视为失败。</remarks>
    public static bool TryPrepareDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            // 写入并删除临时探测文件，确认目录实际可写而非仅权限位满足。
            var probe = Path.Combine(path, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
