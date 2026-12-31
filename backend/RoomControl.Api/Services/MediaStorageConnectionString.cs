using Microsoft.Data.Sqlite;

namespace RoomControl.Api.Services;

/// <summary>解析并校验媒体 SQLite 数据库连接字符串：显式配置优先，否则与核心数据库同目录生成独立的 roomcontrol.media.db 文件。</summary>
public static class MediaStorageConnectionString
{
    /// <summary>解析媒体数据库连接字符串并确保核心库与媒体库彼此隔离。</summary>
    /// <param name="configuration">应用配置，读取 ConnectionStrings:Media。</param>
    /// <param name="controlConnectionString">核心数据库连接字符串。</param>
    /// <returns>可直接用于打开媒体数据库的连接字符串。</returns>
    /// <remarks>
    /// 未显式配置 ConnectionStrings:Media 时复制核心库连接参数并替换数据源：核心库为内存库时沿用 :memory:，
    /// 否则指向核心库同目录的 roomcontrol.media.db。除内存库外，媒体库与核心库不得指向同一文件，否则抛出
    /// <see cref="InvalidOperationException"/>；本地文件数据库所在目录不存在时会自动创建。
    /// </remarks>
    public static string Resolve(IConfiguration configuration, string controlConnectionString)
    {
        // 优先使用显式配置的媒体库连接字符串。
        var configured = configuration.GetConnectionString("Media");
        var control = new SqliteConnectionStringBuilder(controlConnectionString);
        var media = string.IsNullOrWhiteSpace(configured)
            ? new SqliteConnectionStringBuilder(controlConnectionString)
            : new SqliteConnectionStringBuilder(configured);

        if (string.IsNullOrWhiteSpace(configured))
        {
            // 未显式配置时仅替换数据源，继承核心库连接参数；内存核心库保持内存库，测试场景无需落盘。
            media.DataSource = control.DataSource == ":memory:"
                ? ":memory:"
                : Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(control.DataSource))!,
                    "roomcontrol.media.db");
        }

        // 媒体库与核心库必须使用不同文件，防止两类数据混写；Windows 路径比较忽略大小写。
        if (!string.Equals(control.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(media.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                Path.GetFullPath(control.DataSource),
                Path.GetFullPath(media.DataSource),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(configured)
                ? "ConnectionStrings:RoomControl 必须指向核心数据库，不能指向媒体库文件 roomcontrol.media.db。"
                : "ConnectionStrings:Media 必须指向独立于 ConnectionStrings:RoomControl 的数据库文件。");
        }

        var dataSource = media.DataSource;
        if (!string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) &&
            !dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            // 提前创建本地数据库文件所在目录，避免首次打开时因目录缺失失败。
            var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
        }

        return media.ToString();
    }
}
