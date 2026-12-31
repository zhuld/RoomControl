using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Services;

/// <summary>限制可配置的本机路径只能位于应用程序目录或数据库所在的数据目录内。</summary>
public static class LocalPathPolicy
{
    /// <summary>判断规范化后的绝对路径是否位于允许根目录之一内。</summary>
    /// <param name="configuration">应用配置，用于解析数据库所在目录。</param>
    /// <param name="fullPath">已经过 <see cref="Path.GetFullPath(string)"/> 规范化的绝对路径。</param>
    /// <returns>路径等于允许根目录或位于其子目录下时返回 true。</returns>
    /// <remarks>按目录分隔符边界比较，Windows 下忽略大小写，避免根目录前缀误匹配其他路径。</remarks>
    public static bool IsAllowed(IConfiguration configuration, string fullPath)
    {
        // Windows 文件系统路径不区分大小写，路径比较保持一致。
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in AllowedRoots(configuration))
        {
            // 去掉末尾分隔符后按“目录边界”比较，防止 C:\data 误匹配 C:\data-other。
            var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(fullPath, normalizedRoot, comparison) ||
                fullPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>枚举允许的根目录：应用基目录，以及核心库和媒体库文件所在目录。</summary>
    /// <param name="configuration">应用配置。</param>
    private static IEnumerable<string> AllowedRoots(IConfiguration configuration)
    {
        yield return AppContext.BaseDirectory;
        foreach (var name in new[] { "RoomControl", "Media" })
        {
            string? dataSource = null;
            try
            {
                var connectionString = configuration.GetConnectionString(name);
                if (!string.IsNullOrWhiteSpace(connectionString))
                {
                    dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
                }
            }
            catch (ArgumentException)
            {
                // 连接字符串格式无效时跳过该候选根目录。
            }

            // 内存库与 file: URI 没有可用的本地数据目录，不贡献允许根目录。
            if (string.IsNullOrWhiteSpace(dataSource) ||
                string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) ||
                dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? directory = null;
            try
            {
                directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));
            }
            catch (ArgumentException)
            {
                // 数据源路径非法时跳过。
            }

            if (!string.IsNullOrWhiteSpace(directory))
            {
                yield return directory;
            }
        }
    }
}
