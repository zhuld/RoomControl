using System.Net;
using System.Net.Sockets;

namespace RoomControl.Gateway;

/// <summary>中控连接允许的网络地址。</summary>
public static class ControllerAddressPolicy
{
    public static bool IsBlocked(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        var ipv4 = address.GetAddressBytes();
        return IPAddress.IsLoopback(address)
            || ipv4[0] == 0
            || (ipv4[0] == 169 && ipv4[1] == 254)
            || ipv4[0] >= 224;
    }
}
