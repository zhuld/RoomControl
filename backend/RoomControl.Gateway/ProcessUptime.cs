using System.Diagnostics;

namespace RoomControl.Gateway;

/// <summary>进程运行时长读取，供 API、CIP 网关与媒体宿主的诊断状态端点共用。</summary>
public static class ProcessUptime
{
    /// <summary>返回当前进程启动至今的秒数；受限环境无法读取启动时间时返回 0。</summary>
    public static long Seconds()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return Math.Max(0, (long)(DateTime.Now - process.StartTime).TotalSeconds);
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
