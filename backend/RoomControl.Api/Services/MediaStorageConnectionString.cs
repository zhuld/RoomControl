using Microsoft.Data.Sqlite;

namespace RoomControl.Api.Services;

public static class MediaStorageConnectionString
{
    public static string Resolve(IConfiguration configuration, string controlConnectionString)
    {
        var configured = configuration.GetConnectionString("Media");
        var control = new SqliteConnectionStringBuilder(controlConnectionString);
        var media = string.IsNullOrWhiteSpace(configured)
            ? new SqliteConnectionStringBuilder(controlConnectionString)
            : new SqliteConnectionStringBuilder(configured);

        if (string.IsNullOrWhiteSpace(configured))
        {
            media.DataSource = control.DataSource == ":memory:"
                ? ":memory:"
                : Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(control.DataSource))!,
                    "roomcontrol.media.db");
        }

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
            var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
        }

        return media.ToString();
    }
}
