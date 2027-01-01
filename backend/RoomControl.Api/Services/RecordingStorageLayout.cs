using System.Text;
using Microsoft.Data.Sqlite;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>解析录像存储根目录、会话目录与片段路径，并负责路径边界校验。</summary>
internal sealed class RecordingStorageLayout(IConfiguration configuration, IHostEnvironment environment)
{
    /// <summary>旧版配置的录像根目录：Camera:RecordingRoot，未配置时为内容根目录下 data/recordings。</summary>
    /// <returns>录像根目录完整路径。</returns>
    public string LegacyRootDirectory()
    {
        var configured = configuration["Camera:RecordingRoot"];
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "data", "recordings")
            : Path.GetFullPath(configured);
    }

    /// <summary>解析录像根目录：优先 RecordingStorage:Root，其次 Camera:RecordingRoot，否则为数据库所在目录下的 recordings。</summary>
    /// <returns>录像根目录完整路径。</returns>
    public string RecordingRootDirectory()
    {
        var configured = configuration["RecordingStorage:Root"];
        if (string.IsNullOrWhiteSpace(configured))
            configured = configuration["Camera:RecordingRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());

        // 未显式配置时与数据库文件放在一起；内存库或未配置连接串时落在应用目录。
        var connectionString = configuration.GetConnectionString("RoomControl");
        var dataSource = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : new SqliteConnectionStringBuilder(connectionString).DataSource;
        var directory = string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:"
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetFullPath(dataSource))!;
        return Path.Combine(directory, "recordings");
    }

    /// <summary>由录像记录得到会话目录完整路径；旧记录没有 StorageRoot 时回退旧版根目录。</summary>
    /// <param name="recording">录像会话。</param>
    /// <returns>会话目录完整路径。</returns>
    public string GetSessionDirectory(CameraRecording recording) =>
        GetSessionDirectory(recording.StorageRoot ?? LegacyRootDirectory(), recording.DirectoryName);

    /// <summary>拼接并校验会话目录，拒绝跳出存储根目录的路径。</summary>
    /// <param name="root">录像存储根目录。</param>
    /// <param name="directoryName">相对根目录的会话目录名（{roomId}/{sessionId}）。</param>
    /// <returns>会话目录完整路径。</returns>
    /// <exception cref="InvalidOperationException">目录名解析后指向根目录本身或外部时抛出。</exception>
    public static string GetSessionDirectory(string root, string directoryName)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullSession = Path.GetFullPath(Path.Combine(fullRoot, directoryName));
        // 相对路径不能是 ..、以 .. 开头或 .，确保会话目录严格位于根目录之下。
        var relative = Path.GetRelativePath(fullRoot, fullSession);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative == ".")
            throw new InvalidOperationException("录像目录配置无效。");
        return fullSession;
    }

    /// <summary>返回片段文件的规范路径，路径越界或文件不存在时返回 null。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    /// <param name="fileName">相对会话目录的片段文件名。</param>
    /// <returns>存在的完整文件路径，否则为 null。</returns>
    public static string? ExistingSegmentPath(string sessionDirectory, string fileName)
    {
        var fullPath = SegmentPath(sessionDirectory, fileName);
        return fullPath is not null && File.Exists(fullPath) ? fullPath : null;
    }

    /// <summary>拼接片段完整路径并做目录穿越校验；解析结果不在会话目录内时返回 null。</summary>
    /// <param name="sessionDirectory">会话目录。</param>
    /// <param name="fileName">相对会话目录的文件名（可含子目录）。</param>
    /// <returns>位于会话目录内的规范路径；越界时返回 null。</returns>
    public static string? SegmentPath(string sessionDirectory, string fileName)
    {
        var fullPath = Path.GetFullPath(Path.Combine(sessionDirectory, fileName));
        // 通过比较规范化前缀防止 ../ 或绝对路径逃出会话目录。
        var fullSessionDirectory = Path.GetFullPath(sessionDirectory).TrimEnd(Path.DirectorySeparatorChar) +
                                   Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullPath.StartsWith(fullSessionDirectory, comparison) ? fullPath : null;
    }

    /// <summary>以共享读方式打开录像文件，允许 MediaMTX 仍在写入或删除文件时读取。</summary>
    public static FileStream OpenFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.RandomAccess);

    /// <summary>构造供 MediaMTX 使用的录像文件路径模板，并对楼栋/楼层/教室名称做文件系统安全转义。</summary>
    /// <param name="sessionDirectory">会话目录完整路径。</param>
    /// <param name="room">教室信息。</param>
    /// <returns>片段目录 <c>%path</c> 下的文件名模板（含 <c>%Y</c> 等时间占位符）。</returns>
    /// <exception cref="ArgumentException">会话目录包含 % 占位符，或名称组合后超过文件名长度限制。</exception>
    public static string BuildRecordPath(string sessionDirectory, Room room)
    {
        ValidateRecordingPath(sessionDirectory);
        static string SafeName(string value)
        {
            var result = new StringBuilder();
            // 控制字符与文件名非法字符（含路径分隔符、% 和时间占位符点号）统一替换为下划线，
            // 防止路径穿越或与 MediaMTX 的 strftime 占位符冲突。
            foreach (var rune in value.EnumerateRunes())
            {
                if (Rune.IsControl(rune) || (rune.IsAscii && "<>:\"/\\|?*%.".Contains((char)rune.Value)))
                    result.Append('_');
                else
                    result.Append(rune.ToString());
            }
            var name = result.ToString().Trim().TrimEnd('.');
            return name.Length == 0 ? "_" : name;
        }

        // 前缀包含楼栋/楼层/教室名，按典型时间戳长度预留空间后校验不超过 255 字节上限。
        var prefix = $"{SafeName(room.Building)}_{SafeName(room.Floor)}_{SafeName(room.Name)}";
        if (Encoding.UTF8.GetByteCount(prefix + "_2000-01-01_00-00-00-000000.mp4") > 255)
            throw new ArgumentException("楼栋、楼层和教室名称组合过长，无法创建录像文件。");
        return Path.Combine(sessionDirectory, "%path", $"{prefix}_%Y-%m-%d_%H-%M-%S-%f");
    }

    /// <summary>校验录像路径不含 %，避免与 MediaMTX 的 %path/%Y 等占位符冲突。</summary>
    private static void ValidateRecordingPath(string path)
    {
        if (path.Contains('%'))
            throw new ArgumentException("录像目录不能包含 %，请使用其他路径。");
    }
}
