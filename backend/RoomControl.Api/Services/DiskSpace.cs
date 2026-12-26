namespace RoomControl.Api.Services;

/// <summary>读取数据库文件所在磁盘的剩余空间；无法判断时（如内存库）返回 false。</summary>
public static class DiskSpace
{
    /// <summary>尝试Get Free Bytes；失败时返回失败状态而不抛出预期外异常。</summary>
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
            // fullPath：规范化后的完整路径。
            var fullPath = Path.GetFullPath(dataSource);
            // root：目录或查找范围的根路径。
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            // drive：保存drive值。
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return false;
            }

            freeBytes = drive.AvailableFreeSpace;
            return true;
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
