using System.Net;
using System.Net.Sockets;

namespace RoomControl.Gateway;

/// <summary>中控连接允许的网络地址。</summary>
public static class ControllerAddressPolicy
{
    /// <summary>
    /// 判断地址是否禁止作为中控目标：仅允许 IPv4，拒绝 0.0.0.0/8、链路本地 169.254.0.0/16
    /// 以及组播/保留段（首字节 ≥ 224）。
    /// </summary>
    public static bool IsBlocked(IPAddress address)
    {
        // IPv6 及其他地址族当前不支持，直接视为阻塞。
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        var ipv4 = address.GetAddressBytes();
        return ipv4[0] == 0
            || (ipv4[0] == 169 && ipv4[1] == 254)
            || ipv4[0] >= 224;
    }
}
