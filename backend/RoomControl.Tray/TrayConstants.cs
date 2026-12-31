using System;
using System.IO;
using System.Reflection;

namespace RoomControl.Tray
{
    /// <summary>托盘程序使用的固定名称、默认值、文件名与路径约定。</summary>
    internal static class TrayConstants
    {
        /// <summary>单实例互斥体名称；<c>Local\</c> 前缀将其限定在当前登录会话。</summary>
        public const string SingleInstanceMutexName = @"Local\RoomControl.Tray";
        /// <summary>托盘激活与模块控制使用的命名管道名称。</summary>
        public const string ActivatePipeName = "RoomControl.Tray.Activate";
        /// <summary>通知、消息框和默认开始菜单快捷方式使用的显示名称。</summary>
        public const string TrayDisplayName = "RoomControl 管理器";
        /// <summary>当前用户 Run 注册表项下保存自启动命令的值名称。</summary>
        public const string AutoStartRegistryValueName = "RoomControl.Tray";
        /// <summary>当前用户的开机自启动注册表项路径（相对 HKCU）。</summary>
        public const string AutoStartRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        /// <summary>未配置监听端口时使用的默认端口。</summary>
        public const int DefaultPort = 5000;
        /// <summary>未配置监听地址时使用的默认地址，允许局域网访问。</summary>
        public const string DefaultListenHost = "0.0.0.0";
        /// <summary>API 主程序集文件名，也是判定安装目录有效的依据。</summary>
        public const string ApiDllFileName = "RoomControl.Api.dll";
        /// <summary>API 可执行文件名，用于匹配以 exe 方式运行的平台进程。</summary>
        public const string ApiExeFileName = "RoomControl.Api.exe";
        /// <summary>托盘自身可执行文件名，用于定位安装目录中的自启动入口。</summary>
        public const string TrayExeFileName = "RoomControl.Tray.exe";
        /// <summary>核心 SQLite 数据库文件名。</summary>
        public const string DatabaseFileName = "roomcontrol.db";
        /// <summary>媒体 SQLite 数据库文件名，与核心库分开存放。</summary>
        public const string MediaDatabaseFileName = "roomcontrol.media.db";
        /// <summary>安装目录下独立媒体服务的子目录名。</summary>
        public const string MediaHostDirectoryName = "mediahost";
        /// <summary>独立媒体服务通过 dotnet 启动时的入口程序集名称。</summary>
        public const string MediaHostDllFileName = "RoomControl.Media.Host.dll";
        /// <summary>独立媒体服务可执行文件名，用于匹配以 exe 方式启动的进程。</summary>
        public const string MediaHostExeFileName = "RoomControl.Media.Host.exe";
        /// <summary>独立媒体服务未配置监听地址时使用的回环地址。</summary>
        public const string DefaultMediaHostListenUrl = "http://127.0.0.1:5092";
        /// <summary>写入数据目录 logs 下的媒体服务标准输出日志文件名。</summary>
        public const string MediaHostOutLogFileName = "media-out.log";
        /// <summary>写入数据目录 logs 下的媒体服务标准错误日志文件名。</summary>
        public const string MediaHostErrorLogFileName = "media-error.log";
        /// <summary>独立 CIP 网关未配置监听地址时使用的回环地址。</summary>
        public const string DefaultGatewayListenUrl = "http://127.0.0.1:5091";
        /// <summary>安装目录下独立 CIP 网关的子目录名。</summary>
        public const string GatewayDirectoryName = "gateway";
        /// <summary>独立 CIP 网关通过 dotnet 启动时的入口程序集名称。</summary>
        public const string GatewayDllFileName = "RoomControl.Gateway.Host.dll";
        /// <summary>独立 CIP 网关可执行文件名，用于匹配以 exe 方式启动的进程。</summary>
        public const string GatewayExeFileName = "RoomControl.Gateway.Host.exe";
        /// <summary>写入数据目录 logs 下的 CIP 网关标准输出日志文件名。</summary>
        public const string GatewayOutLogFileName = "gateway-out.log";
        /// <summary>写入数据目录 logs 下的 CIP 网关标准错误日志文件名。</summary>
        public const string GatewayErrorLogFileName = "gateway-error.log";
        /// <summary>用于在首次缺少托盘配置时推断安装目录、数据目录和监听设置的启动脚本文件名。</summary>
        public const string StartScriptFileName = "Start-RoomControl.ps1";
        /// <summary>写入数据目录 logs 下的 API 标准输出日志文件名。</summary>
        public const string ApiOutLogFileName = "api-out.log";
        /// <summary>写入数据目录 logs 下的 API 标准错误日志文件名。</summary>
        public const string ApiErrorLogFileName = "api-error.log";
        /// <summary>启动 API、媒体服务和网关共用的 dotnet 命令名。</summary>
        public const string DotnetCommand = "dotnet";
        /// <summary>在 WMI 进程查询中匹配 dotnet 宿主进程的映像名。</summary>
        public const string DotnetProcessName = "dotnet.exe";
        /// <summary>通过系统目录调用的进程树终止工具名称。</summary>
        public const string TaskkillFileName = "taskkill.exe";

        /// <summary>托盘程序集所在目录（末尾不带反斜杠）；无法从程序集位置取得时退回应用基目录。</summary>
        public static string ExeDirectory
        {
            get
            {
                var location = Assembly.GetExecutingAssembly().Location;
                var directory = Path.GetDirectoryName(location);
                return string.IsNullOrEmpty(directory)
                    ? AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\')
                    : directory.TrimEnd('\\');
            }
        }

        /// <summary>默认配置文件路径：程序目录下的 <c>RoomControl.Tray.json</c>。</summary>
        public static string DefaultConfigPath => Path.Combine(ExeDirectory, "RoomControl.Tray.json");

        /// <summary>默认共享数据目录：<c>%ProgramData%\RoomControl</c>。</summary>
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

    /// <summary>解析后的托盘命令行选项。</summary>
    internal sealed class TrayLaunchOptions
    {
        /// <summary>是否由开机自启动注册表项传入 <c>--autostart</c>。</summary>
        public bool AutoStart { get; private set; }
        /// <summary>是否传入 <c>--start</c>，要求托盘启动后立即尝试启动平台。</summary>
        public bool StartPlatform { get; private set; }
        /// <summary>是否传入 <c>--settings</c>，要求启动后打开设置窗口。</summary>
        public bool OpenSettings { get; private set; }
        /// <summary><c>--config</c> 指定的配置文件路径；未指定时为 <c>null</c>。</summary>
        public string? ConfigPath { get; private set; }

        /// <summary>解析命令行参数（忽略大小写，未知参数忽略）。</summary>
        /// <param name="args">进程启动参数数组（不含可执行文件名）。</param>
        /// <returns>包含识别到的开关与配置文件路径的选项对象。</returns>
        public static TrayLaunchOptions Parse(string[] args)
        {
            var options = new TrayLaunchOptions();
            for (var index = 0; index < args.Length; index++)
            {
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
                    // 消耗下一个参数作为配置文件路径，避免其被当作独立开关再次解析。
                    options.ConfigPath = args[++index];
                }
            }

            return options;
        }
    }
}
