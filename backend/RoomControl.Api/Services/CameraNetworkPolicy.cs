using System.Net;
using System.Net.Sockets;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>
/// 摄像头出站访问的地址策略：在真正建立连接时校验域名解析结果，
/// 阻止回环、链路本地、未指定和多播地址，避免通过摄像头配置或 DNS 重绑定访问本机与云元数据服务。
/// </summary>
public static class CameraNetworkPolicy
{
    /// <summary>摄像机明文 PTZ HTTP 的显式兼容开关配置项。</summary>
    public const string AllowInsecurePtzHttpKey = "Camera:AllowInsecurePtzHttp";

    /// <summary>读取摄像机明文 PTZ HTTP 是否经过显式兼容配置启用。</summary>
    public static bool AllowsInsecurePtzHttp(IConfiguration configuration) =>
        configuration.GetValue<bool>(AllowInsecurePtzHttpKey);

    /// <summary>校验摄像机控制端点；明文 HTTP 只能由显式兼容开关启用。</summary>
    public static void ValidatePtzEndpoint(Uri endpoint, bool allowInsecureHttp)
    {
        if ((!string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Fragment))
        {
            throw new CameraUnavailableException("摄像头 PTZ 服务地址无效。");
        }

        if (string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !allowInsecureHttp)
        {
            throw new CameraUnavailableException(
                "已拒绝明文 HTTP 摄像头 PTZ 服务，请启用摄像头 HTTPS 或显式配置 Camera:AllowInsecurePtzHttp=true。");
        }
    }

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
            var ipv6 = address.GetAddressBytes();
            // 前 8 字节为 0 覆盖 IPv4 兼容（::/96）、IPv4 映射（::ffff:0:0/96）与 IPv4 翻译等保留前缀。
            var hasZeroPrefix64 = true;
            for (var i = 0; i < 8; i++)
            {
                if (ipv6[i] != 0)
                {
                    hasZeroPrefix64 = false;
                    break;
                }
            }
            // 同时拦截可内嵌 IPv4 的过渡机制：NAT64（64:ff9b::/96、64:ff9b:1::/48）、6to4（2002::/16）、Teredo（2001::/32）。
            var isNat64 = ipv6[0] == 0x00 && ipv6[1] == 0x64 && ipv6[2] == 0xff && ipv6[3] == 0x9b;
            var is6To4 = ipv6[0] == 0x20 && ipv6[1] == 0x02;
            var isTeredo = ipv6[0] == 0x20 && ipv6[1] == 0x01 && ipv6[2] == 0x00 && ipv6[3] == 0x00;

            return IPAddress.IsLoopback(address)
                || address.Equals(IPAddress.IPv6Any)
                || address.IsIPv6LinkLocal
                || address.IsIPv6Multicast
                || address.IsIPv6SiteLocal
                || hasZeroPrefix64
                || isNat64
                || is6To4
                || isTeredo;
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
