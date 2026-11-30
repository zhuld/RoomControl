using System;
using System.IO;
using System.Text;

namespace RoomControl.Tray
{
    internal static class TrayLog
    {
        private const long MaxLogBytes = 1024 * 1024;
        private static readonly object SyncRoot = new object();
        private static string _logPath = string.Empty;

        public static string LogPath
        {
            get { return _logPath; }
        }

        public static string LogDirectory
        {
            get
            {
                return string.IsNullOrEmpty(_logPath)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoomControl", "logs")
                    : Path.GetDirectoryName(_logPath);
            }
        }

        public static void Initialize(string? logDirectory = null)
        {
            lock (SyncRoot)
            {
                var directory = string.IsNullOrWhiteSpace(logDirectory)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoomControl", "logs")
                    : logDirectory;
                Directory.CreateDirectory(directory);
                _logPath = Path.Combine(directory, "tray.log");
                RotateIfNeeded();
            }
        }

        public static void Info(string message)
        {
            Write("INFO", message, null);
        }

        public static void Warn(string message)
        {
            Write("WARN", message, null);
        }

        public static void Error(string message, Exception? exception = null)
        {
            Write("ERROR", message, exception);
        }

        private static void Write(string level, string message, Exception? exception)
        {
            lock (SyncRoot)
            {
                try
                {
                    if (string.IsNullOrEmpty(_logPath))
                    {
                        Initialize();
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
