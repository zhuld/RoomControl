using System.Reflection;

namespace RoomControl.Api.Services;

/// <summary>读取构建时从独立宿主项目 csproj 嵌入的版本号；进程内模式也使用宿主项目版本。</summary>
public static class HostVersions
{
    /// <summary>Gateway Host 项目版本。</summary>
    public static string Gateway { get; } = Read("GatewayHostVersion");

    /// <summary>Media Host 项目版本。</summary>
    public static string Media { get; } = Read("MediaHostVersion");

    private static string Read(string key)
    {
        var value = typeof(HostVersions).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(item => item.Key == key)?.Value;
        return string.IsNullOrWhiteSpace(value) ? "0.0.0" : value;
    }
}
