using System;
using System.IO;

namespace RoomControl.Tray
{
    /// <summary>启动平台前的配置与文件依赖校验。</summary>
    internal static class PlatformStartupValidator
    {
        /// <summary>启动前校验安装目录、数据目录、数据库与独立宿主文件依赖；通过时返回 null。</summary>
        public static string? ValidateForStart(TraySettings settings)
        {
            if (!settings.IsConfigured)
            {
                return "未找到 RoomControl.Api.dll，请在设置中选择正确的安装目录。";
            }

            if (!Directory.Exists(settings.DataDir))
            {
                try
                {
                    Directory.CreateDirectory(settings.DataDir);
                }
                catch (Exception ex)
                {
                    return "无法创建数据目录：" + ex.Message;
                }
            }

            if (!File.Exists(settings.DatabasePath))
            {
                return "数据库不存在，请先运行安装脚本完成首次启动。数据库路径：" + settings.DatabasePath;
            }

            if (settings.UsesRemoteMediaHost)
            {
                if (!File.Exists(settings.MediaHostDllPath))
                {
                    return "未找到独立媒体服务文件，请重新运行安装脚本：" + settings.MediaHostDllPath;
                }

                if (!IsLoopbackCoreEndpoint(settings.MediaHostCoreEndpoint))
                {
                    return "独立媒体服务通过 HTTP 连接 API 时只能使用回环地址，请将监听主机改为 0.0.0.0 或 127.0.0.1。";
                }
            }

            if (settings.UsesRemoteControllerGateway && !File.Exists(settings.GatewayDllPath))
            {
                return "未找到独立 CIP 网关文件，请重新运行安装脚本：" + settings.GatewayDllPath;
            }

            if (settings.UsesRemoteRealtimeHost && !File.Exists(settings.RealtimeHostDllPath))
            {
                return "未找到独立实时宿主文件，请重新运行安装脚本：" + settings.RealtimeHostDllPath;
            }

            if (settings.UsesRemoteSchedulerHost && !File.Exists(settings.SchedulerHostDllPath))
            {
                return "未找到独立调度宿主文件，请重新运行安装脚本：" + settings.SchedulerHostDllPath;
            }

            return null;
        }

        private static bool IsLoopbackCoreEndpoint(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return true;
            }

            if (uri.Scheme != Uri.UriSchemeHttp)
            {
                return false;
            }

            return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || (System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address)
                    && System.Net.IPAddress.IsLoopback(address));
        }
    }
}
