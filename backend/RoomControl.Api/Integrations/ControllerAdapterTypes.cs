using RoomControl.Api.Models;

namespace RoomControl.Api.Integrations;

/// <summary>供 API 和配置界面展示的控制器适配器类型描述及新建默认值。</summary>
public sealed record ControllerAdapterOption(
    string Key,
    string DisplayName,
    string Description,
    string DefaultHost,
    int DefaultPort,
    int DefaultIpid);

/// <summary>受支持的中控适配器清单及其稳定配置键。</summary>
public static class ControllerAdapterTypes
{
    /// <summary>获取或设置All的当前值。</summary>
    public static IReadOnlyList<ControllerAdapterOption> All { get; } =
    [
        new(
            ControllerDefaults.AdapterType,
            "Crestron",
            "CIP 协议 · Crestron 中控",
            ControllerDefaults.Host,
            ControllerDefaults.Port,
            ControllerDefaults.Ipid)
    ];

    /// <summary>查找Find。</summary>
    public static ControllerAdapterOption? Find(string? key) =>
        All.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
}
