using System;
using System.Net.Http;

namespace RoomControl.Tray
{
    /// <summary>通过 HTTP 检查平台 API、独立宿主与 MediaMTX 的健康状态。</summary>
    internal static class PlatformHealth
    {
        /// <summary>共享 HTTP 客户端，用于健康检查；超时 2 秒，避免拖慢托盘刷新。</summary>
        private static readonly HttpClient HealthClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        /// <summary>检查指定健康检查地址是否返回成功状态码。</summary>
        public static bool CheckHostHealth(string healthUrl)
        {
            try
            {
                using (var response = HealthClient.GetAsync(healthUrl).GetAwaiter().GetResult())
                {
                    return response.IsSuccessStatusCode;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>检查平台 API 健康状态。</summary>
        public static bool CheckHealth(TraySettings settings)
        {
            try
            {
                using (var response = HealthClient.GetAsync(settings.LocalHealthUrl + "/health").GetAwaiter().GetResult())
                {
                    return response.IsSuccessStatusCode;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>检查 MediaMTX 健康状态并返回展示文本。</summary>
        public static string CheckMediaMtx(TraySettings settings)
        {
            try
            {
                using (var response = HealthClient.GetAsync(settings.LocalHealthUrl + "/health/mediamtx").GetAwaiter().GetResult())
                {
                    if (response.IsSuccessStatusCode) return "运行中";
                    if ((int)response.StatusCode == 503) return "不可用";
                    return "状态未知";
                }
            }
            catch (HttpRequestException)
            {
                return "状态未知";
            }
            catch (OperationCanceledException)
            {
                return "状态未知";
            }
        }
    }
}
