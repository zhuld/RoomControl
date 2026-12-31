using System;
using System.IO;
using System.Text;

namespace RoomControl.Tray
{
    /// <summary>线程安全的托盘自身日志，写入 <c>%LocalAppData%\RoomControl\logs\tray.log</c>。</summary>
    internal static class TrayLog
    {
        /// <summary>单个日志文件的大小上限（1 MB），超过后轮转为 <c>tray.log.1</c>。</summary>
        private const long MaxLogBytes = 1024 * 1024;
        /// <summary>串行化初始化、日志滚动与追加写入，避免多线程同时写文件。</summary>
        private static readonly object SyncRoot = new object();
        /// <summary>延迟初始化的日志文件完整路径，为空表示尚未确定日志目录。</summary>
        private static string _logPath = string.Empty;

        /// <summary>提前创建日志目录并确定日志文件路径。</summary>
        /// <remarks>未调用时首次写入也会自动初始化；所有写入异常都会被吞掉，避免日志故障影响托盘主流程。</remarks>
        public static void Initialize()
        {
            lock (SyncRoot)
            {
                EnsureInitialized();
            }
        }

        /// <summary>写入一条普通信息日志。</summary>
        public static void Info(string message)
        {
            Write("INFO", message, null);
        }

        /// <summary>写入一条警告日志。</summary>
        public static void Warn(string message)
        {
            Write("WARN", message, null);
        }

        /// <summary>写入一条错误日志。</summary>
        public static void Error(string message, Exception? exception = null)
        {
            Write("ERROR", message, exception);
        }

        /// <summary>按统一格式追加一行日志；传入异常时另起一行记录完整异常信息。</summary>
        /// <remarks>每次写入前检查滚动，使用 UTF-8 无 BOM 追加；所有文件异常仅静默忽略。</remarks>
        private static void Write(string level, string message, Exception? exception)
        {
            lock (SyncRoot)
            {
                try
                {
                    if (string.IsNullOrEmpty(_logPath))
                    {
                        EnsureInitialized();
                    }

                    RotateIfNeeded();
                    var builder = new StringBuilder();
                    builder.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                    builder.Append(" [");
                    builder.Append(level);
                    builder.Append("] ");
                    builder.Append(message);
                    if (exception != null)
                    {
                        builder.AppendLine();
                        builder.Append(exception);
                    }

                    builder.AppendLine();
                    File.AppendAllText(_logPath, builder.ToString(), new UTF8Encoding(false));
                }
                catch (Exception)
                {
                    // 日志失败不能影响托盘主流程。
                }
            }
        }

        /// <summary>在日志首次使用时创建 <c>%LocalAppData%\RoomControl\logs</c> 目录并确定 <c>tray.log</c> 路径。</summary>
        private static void EnsureInitialized()
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RoomControl",
                "logs");
            Directory.CreateDirectory(directory);
            _logPath = Path.Combine(directory, "tray.log");
            RotateIfNeeded();
        }

        /// <summary>日志文件超过 1 MB 时将现有文件重命名为 <c>tray.log.1</c>（覆盖旧备份）。</summary>
        /// <remarks>轮转失败（例如文件被占用）时保持原文件并继续追加，只保留一代历史日志。</remarks>
        private static void RotateIfNeeded()
        {
            if (string.IsNullOrEmpty(_logPath) || !File.Exists(_logPath))
            {
                return;
            }

            try
            {
                var info = new FileInfo(_logPath);
                if (info.Length > MaxLogBytes)
                {
                    var backup = _logPath + ".1";
                    if (File.Exists(backup))
                    {
                        File.Delete(backup);
                    }

                    File.Move(_logPath, backup);
                }
            }
            catch (Exception)
            {
                // 日志轮转失败时继续追加。
            }
        }
    }
}
