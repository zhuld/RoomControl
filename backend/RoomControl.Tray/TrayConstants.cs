using System;
using System.IO;
using System.Reflection;

namespace RoomControl.Tray
{
    /// <summary>表示Tray Constants相关的数据和职责。</summary>
    internal static class TrayConstants
    {
        /// <summary>编译时常量；初始化值为 @"Local\RoomControl.Tray"。</summary>
        public const string SingleInstanceMutexName = @"Local\RoomControl.Tray";
        /// <summary>编译时常量；初始化值为 "RoomControl.Tray.Activate"。</summary>
        public const string ActivatePipeName = "RoomControl.Tray.Activate";
        /// <summary>编译时常量；初始化值为 "RoomControl 管理器"。</summary>
        public const string TrayDisplayName = "RoomControl 管理器";
        /// <summary>编译时常量；初始化值为 "RoomControl.Tray"。</summary>
        public const string AutoStartRegistryValueName = "RoomControl.Tray";
        /// <summary>编译时常量；初始化值为 @"Software\Microsoft\Windows\CurrentVersion\Run"。</summary>
        public const string AutoStartRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        /// <summary>编译时常量；初始化值为 5000。</summary>
        public const int DefaultPort = 5000;
        /// <summary>编译时常量；初始化值为 "0.0.0.0"。</summary>
        public const string DefaultListenHost = "0.0.0.0";
        /// <summary>编译时常量；初始化值为 "RoomControl.Api.dll"。</summary>
        public const string ApiDllFileName = "RoomControl.Api.dll";
        /// <summary>编译时常量；初始化值为 "RoomControl.Api.exe"。</summary>
        public const string ApiExeFileName = "RoomControl.Api.exe";
        /// <summary>编译时常量；初始化值为 "RoomControl.Tray.exe"。</summary>
        public const string TrayExeFileName = "RoomControl.Tray.exe";
        /// <summary>编译时常量；初始化值为 "roomcontrol.db"。</summary>
        public const string DatabaseFileName = "roomcontrol.db";
        /// <summary>编译时常量；初始化值为 "roomcontrol.media.db"。</summary>
        public const string MediaDatabaseFileName = "roomcontrol.media.db";
        /// <summary>编译时常量；初始化值为 "mediahost"。</summary>
        public const string MediaHostDirectoryName = "mediahost";
        /// <summary>编译时常量；初始化值为 "RoomControl.Media.Host.dll"。</summary>
        public const string MediaHostDllFileName = "RoomControl.Media.Host.dll";
        /// <summary>编译时常量；初始化值为 "RoomControl.Media.Host.exe"。</summary>
        public const string MediaHostExeFileName = "RoomControl.Media.Host.exe";
        /// <summary>编译时常量；初始化值为 "http://127.0.0.1:5092"。</summary>
        public const string DefaultMediaHostListenUrl = "http://127.0.0.1:5092";
        /// <summary>编译时常量；初始化值为 "media-out.log"。</summary>
        public const string MediaHostOutLogFileName = "media-out.log";
        /// <summary>编译时常量；初始化值为 "media-error.log"。</summary>
        public const string MediaHostErrorLogFileName = "media-error.log";
        /// <summary>编译时常量；初始化值为 "http://127.0.0.1:5091"。</summary>
        public const string DefaultGatewayListenUrl = "http://127.0.0.1:5091";
        /// <summary>编译时常量；初始化值为 "gateway"。</summary>
        public const string GatewayDirectoryName = "gateway";
        /// <summary>编译时常量；初始化值为 "RoomControl.Gateway.Host.dll"。</summary>
        public const string GatewayDllFileName = "RoomControl.Gateway.Host.dll";
        /// <summary>编译时常量；初始化值为 "RoomControl.Gateway.Host.exe"。</summary>
        public const string GatewayExeFileName = "RoomControl.Gateway.Host.exe";
        /// <summary>编译时常量；初始化值为 "gateway-out.log"。</summary>
        public const string GatewayOutLogFileName = "gateway-out.log";
        /// <summary>编译时常量；初始化值为 "gateway-error.log"。</summary>
        public const string GatewayErrorLogFileName = "gateway-error.log";
        /// <summary>编译时常量；初始化值为 "Start-RoomControl.ps1"。</summary>
        public const string StartScriptFileName = "Start-RoomControl.ps1";
        /// <summary>编译时常量；初始化值为 "api-out.log"。</summary>
        public const string ApiOutLogFileName = "api-out.log";
        /// <summary>编译时常量；初始化值为 "api-error.log"。</summary>
        public const string ApiErrorLogFileName = "api-error.log";
        /// <summary>编译时常量；初始化值为 "dotnet"。</summary>
        public const string DotnetCommand = "dotnet";
        /// <summary>编译时常量；初始化值为 "dotnet.exe"。</summary>
        public const string DotnetProcessName = "dotnet.exe";
        /// <summary>编译时常量；初始化值为 "taskkill.exe"。</summary>
        public const string TaskkillFileName = "taskkill.exe";

        public static string ExeDirectory
        {
            get
            {
                // location：保存location值。
                var location = Assembly.GetExecutingAssembly().Location;
                // directory：本次使用的目录。
                var directory = Path.GetDirectoryName(location);
                return string.IsNullOrEmpty(directory)
                    ? AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\')
                    : directory.TrimEnd('\\');
            }
        }

        /// <summary>获取或设置DefaultConfigPath的当前值。</summary>
        public static string DefaultConfigPath => Path.Combine(ExeDirectory, "RoomControl.Tray.json");

        public static string DefaultDataDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "RoomControl");
            }
        }
    }

    /// <summary>保存Tray Launch Options相关的配置值。</summary>
    internal sealed class TrayLaunchOptions
    {
        /// <summary>获取或设置AutoStart的当前值。</summary>
        public bool AutoStart { get; private set; }
        /// <summary>获取或设置StartPlatform的当前值。</summary>
        public bool StartPlatform { get; private set; }
        /// <summary>获取或设置OpenSettings的当前值。</summary>
        public bool OpenSettings { get; private set; }
        /// <summary>获取或设置ConfigPath的当前值。</summary>
        public string? ConfigPath { get; private set; }

        /// <summary>执行解析Parse处理。</summary>
        public static TrayLaunchOptions Parse(string[] args)
        {
            // options：新创建的 方法或连接使用的配置选项。
            var options = new TrayLaunchOptions();
            // index：循环使用的局部状态或迭代变量。
            for (var index = 0; index < args.Length; index++)
            {
                // arg：保存arg值。
                var arg = args[index];
                if (string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase))
                {
                    options.AutoStart = true;
                }
                else if (string.Equals(arg, "--start", StringComparison.OrdinalIgnoreCase))
                {
                    options.StartPlatform = true;
                }
                else if (string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase))
                {
                    options.OpenSettings = true;
                }
                else if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
                {
                    options.ConfigPath = args[++index];
                }
            }

            // options：方法或连接使用的配置选项。
            return options;
        }
    }
}
