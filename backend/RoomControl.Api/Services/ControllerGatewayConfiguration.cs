using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Services;

/// <summary>独立 CIP 网关模式与连接参数；未显式配置时默认启用独立进程。</summary>
public static class ControllerGatewayConfiguration
{
    public const string Remote = "Remote";
    public const string InProcess = "InProcess";
    public const string DefaultEndpoint = "http://127.0.0.1:5091";
    public const string HeaderName = "X-RoomControl-Gateway-Key";

    public static bool IsRemote(IConfiguration configuration) =>
        !string.Equals(configuration["ControllerGateway:Mode"]?.Trim(), InProcess, StringComparison.OrdinalIgnoreCase);

    public static Uri ResolveEndpoint(IConfiguration configuration)
    {
        var configured = configuration["ControllerGateway:Endpoint"]?.Trim();
        var endpoint = string.IsNullOrWhiteSpace(configured) ? DefaultEndpoint : configured;
        return MediaTransportSecurity.ValidateEndpoint(endpoint, "ControllerGateway:Endpoint");
    }

    public static string ResolveKey(IConfiguration configuration) =>
        MediaTransportSecurity.ValidateKey(configuration["ControllerGateway:SharedKey"], "ControllerGateway:SharedKey");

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
