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
    public static IReadOnlyList<ControllerAdapterOption> All { get; } =
    [
        new(
            ControllerDefaults.AdapterType,
            "Crestron 中控",
            "CIP 协议 · Crestron 中控",
            ControllerDefaults.Host,
            ControllerDefaults.Port,
            ControllerDefaults.Ipid)
    ];

    public static ControllerAdapterOption? Find(string? key) =>
        All.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
}
