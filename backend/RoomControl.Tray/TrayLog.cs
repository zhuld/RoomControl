using System;
using System.IO;
using System.Text;

namespace RoomControl.Tray
{
    /// <summary>表示Tray Log相关的数据和职责。</summary>
    internal static class TrayLog
    {
        /// <summary>编译时常量；初始化值为 1024 * 1024。</summary>
        private const long MaxLogBytes = 1024 * 1024;
        /// <summary>保存用于Sync Root的类型级状态。</summary>
        private static readonly object SyncRoot = new object();
        /// <summary>保存所属实例的log Path状态。</summary>
        private static string _logPath = string.Empty;

        /// <summary>执行初始化Initialize处理。</summary>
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

        /// <summary>将Write写入目标。</summary>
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
                    // builder：新创建的 用于配置或构造对象的生成器。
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

        /// <summary>在日志首次使用时初始化日志目录和文件。</summary>
        private static void EnsureInitialized()
        {
            // directory：本次使用的目录。
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RoomControl",
                "logs");
            Directory.CreateDirectory(directory);
            _logPath = Path.Combine(directory, "tray.log");
            RotateIfNeeded();
        }

        /// <summary>检查日志大小并在超过上限时轮转。</summary>
        private static void RotateIfNeeded()
        {
            if (string.IsNullOrEmpty(_logPath) || !File.Exists(_logPath))
            {
                return;
            }

            try
            {
                // info：保存info值。
                var info = new FileInfo(_logPath);
                if (info.Length > MaxLogBytes)
                {
                    // backup：迁移或轮转前创建的备份。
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
