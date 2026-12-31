using System.Net;
using System.Net.Sockets;

namespace RoomControl.Api.Services;

/// <summary>
/// 摄像头出站访问的地址策略：在真正建立连接时校验域名解析结果，
/// 阻止回环、链路本地、未指定和多播地址，避免通过摄像头配置或 DNS 重绑定访问本机与云元数据服务。
/// </summary>
public static class CameraNetworkPolicy
{
    /// <summary>判断地址是否禁止作为摄像头访问目标（IPv4 与 IPv6 均检查）。</summary>
    public static bool IsBlocked(IPAddress address)
    {
        // 将 IPv4 映射的 IPv6 地址还原为 IPv4 后再按同一规则检查，避免 ::ffff:127.0.0.1 绕过。
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var ipv4 = address.GetAddressBytes();
            return IPAddress.IsLoopback(address)
                || ipv4[0] == 0
                || (ipv4[0] == 169 && ipv4[1] == 254)
                || ipv4[0] >= 224;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // IPv4 兼容的旧式 IPv6（::/96）可编码回环等地址，统一拒绝；映射地址已在上方还原。
            var ipv6 = address.GetAddressBytes();
            var isIpv4Compatible = true;
            for (var i = 0; i < 12; i++)
            {
                if (ipv6[i] != 0)
                {
                    isIpv4Compatible = false;
                    break;
                }
            }

            return IPAddress.IsLoopback(address)
                || address.Equals(IPAddress.IPv6Any)
                || address.IsIPv6LinkLocal
                || address.IsIPv6Multicast
                || address.IsIPv6SiteLocal
                || isIpv4Compatible;
        }

        // 非 IP 地址族一律拒绝，防止未来新增地址类型绕过。
        return true;
    }

    /// <summary>创建只访问允许地址的 HTTP 处理器；每次建连前重新解析并过滤，解析结果不会在校验前被直接使用。</summary>
    /// <param name="connectTimeout">单次连接的宽限时间。</param>
    public static SocketsHttpHandler CreateHttpHandler(TimeSpan connectTimeout)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = connectTimeout,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;
                var addresses = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, cancellationToken);
                var allowed = addresses.Where(address => !IsBlocked(address)).ToArray();
                if (allowed.Length == 0)
                {
                    throw new HttpRequestException("摄像头主机解析到了禁止访问的网络地址。");
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(connectTimeout);
                SocketException? lastError = null;
                foreach (var address in allowed)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException exception)
                    {
                        lastError = exception;
                        socket.Dispose();
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw new HttpRequestException("无法连接摄像头。", lastError);
            }
        };
    }
}
