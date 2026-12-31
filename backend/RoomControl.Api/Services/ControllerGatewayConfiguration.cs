using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Services;

/// <summary>独立 CIP 网关模式与连接参数；未显式配置时默认启用独立进程。</summary>
public static class ControllerGatewayConfiguration
{
    /// <summary>独立网关进程模式（通过 HTTP 调用远程网关）。</summary>
    public const string Remote = "Remote";
    /// <summary>网关进程内运行模式（不跨进程调用）。</summary>
    public const string InProcess = "InProcess";
    /// <summary>未配置 Endpoint 时默认连接的本机网关地址。</summary>
    public const string DefaultEndpoint = "http://127.0.0.1:5091";

    /// <summary>判断是否使用独立网关进程；只有显式配置为 InProcess 才返回 false，默认启用 Remote。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>使用远程网关时返回 <c>true</c>。</returns>
    public static bool IsRemote(IConfiguration configuration) =>
        !string.Equals(configuration["ControllerGateway:Mode"]?.Trim(), InProcess, StringComparison.OrdinalIgnoreCase);

    /// <summary>解析并校验独立网关的访问地址；未配置时回退为本机默认地址。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>校验通过的网关 URI。</returns>
    /// <exception cref="InvalidOperationException">地址不符合传输安全策略时抛出。</exception>
    public static Uri ResolveEndpoint(IConfiguration configuration)
    {
        var configured = configuration["ControllerGateway:Endpoint"]?.Trim();
        // 未配置时使用本机回环默认地址；配置值需通过传输安全校验（如 TLS/本机限制）。
        var endpoint = string.IsNullOrWhiteSpace(configured) ? DefaultEndpoint : configured;
        return MediaTransportSecurity.ValidateEndpoint(endpoint, "ControllerGateway:Endpoint");
    }

    /// <summary>读取并校验独立网关的共享密钥。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>校验通过的共享密钥。</returns>
    /// <exception cref="InvalidOperationException">密钥缺失或强度不足时抛出。</exception>
    public static string ResolveKey(IConfiguration configuration) =>
        MediaTransportSecurity.ValidateKey(configuration["ControllerGateway:SharedKey"], "ControllerGateway:SharedKey");

    /// <summary>启动前校验网关模式与远程连接参数；进程内模式只校验模式取值。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <exception cref="InvalidOperationException">模式取值非法或远程模式的地址/密钥校验失败时抛出。</exception>
    public static void Validate(IConfiguration configuration)
    {
        var mode = configuration["ControllerGateway:Mode"]?.Trim();
        if (!string.IsNullOrWhiteSpace(mode) &&
            !string.Equals(mode, Remote, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mode, InProcess, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"ControllerGateway:Mode「{mode}」无效；支持 {Remote} 或 {InProcess}。");
        }

        if (!IsRemote(configuration))
        {
            return;
        }

        _ = ResolveEndpoint(configuration);
        _ = ResolveKey(configuration);
    }
}
