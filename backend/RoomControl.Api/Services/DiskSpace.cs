namespace RoomControl.Api.Services;

/// <summary>读取数据库文件所在磁盘的剩余空间；无法判断时（如内存库）返回 false。</summary>
public static class DiskSpace
{
    /// <summary>尝试获取 SQLite 数据源所在磁盘的可用字节数；内存库、无根路径或查询异常时返回 false。</summary>
    public static bool TryGetFreeBytes(string? dataSource, out long freeBytes)
    {
        freeBytes = 0;
        if (string.IsNullOrWhiteSpace(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(dataSource);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return false;
            }

            freeBytes = drive.AvailableFreeSpace;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
