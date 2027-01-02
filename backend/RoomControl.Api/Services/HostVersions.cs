using System.Reflection;

namespace RoomControl.Api.Services;

/// <summary>后端各宿主共用同一构建版本号；进程内模式没有加载宿主程序集，直接使用 API 程序集版本。</summary>
public static class HostVersions
{
    /// <summary>Gateway Host 项目版本。</summary>
    public static string Gateway { get; } = Read();

    /// <summary>Media Host 项目版本。</summary>
    public static string Media { get; } = Read();

    /// <summary>Realtime Host 项目版本。</summary>
    public static string Realtime { get; } = Read();

    /// <summary>Scheduler Host 项目版本。</summary>
    public static string Scheduler { get; } = Read();

    private static string Read() =>
        typeof(HostVersions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
