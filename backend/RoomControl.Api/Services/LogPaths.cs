namespace RoomControl.Api.Services;

/// <summary>日志目录解析；生产环境由部署脚本指向数据目录，开发环境落到程序目录下的 logs。</summary>
public static class LogPaths
{
    public static string ResolveDirectory(IConfiguration configuration)
    {
        var configured = configuration["Diagnostics:LogDirectory"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured.Trim());
        }

        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    /// <summary>创建目录并验证可写；失败时返回 false，由调用方降级为仅控制台日志。</summary>
    public static bool TryPrepareDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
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
