using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Services;

/// <summary>限制可配置的本机路径只能位于应用程序目录或数据库所在的数据目录内。</summary>
public static class LocalPathPolicy
{
    public static bool IsAllowed(IConfiguration configuration, string fullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in AllowedRoots(configuration))
        {
            var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(fullPath, normalizedRoot, comparison) ||
                fullPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison))
            {
                return true;
            }
        }
        return false;
    }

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
            }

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
            }

            if (!string.IsNullOrWhiteSpace(directory))
            {
                yield return directory;
            }
        }
    }
}
