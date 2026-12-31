using RoomControl.Api.Models;

namespace RoomControl.Api.Integrations;

/// <summary>供 API 和配置界面展示的控制器适配器类型描述及新建默认值。</summary>
/// <param name="Key">稳定的适配器类型键，持久化到 Controller.AdapterType。</param>
/// <param name="DisplayName">界面展示名称。</param>
/// <param name="Description">协议与设备说明。</param>
/// <param name="DefaultHost">新建时的默认主机地址。</param>
/// <param name="DefaultPort">新建时的默认端口。</param>
/// <param name="DefaultIpid">新建时的默认 IPID。</param>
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
    /// <summary>当前支持的全部中控适配器类型，供配置页与接入表单枚举。</summary>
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

    /// <summary>按稳定配置键查找适配器类型，忽略大小写。</summary>
    /// <param name="key">适配器类型键，允许为 <c>null</c>。</param>
    /// <returns>匹配的适配器选项；未找到时返回 <c>null</c>。</returns>
    public static ControllerAdapterOption? Find(string? key) =>
        All.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
}
