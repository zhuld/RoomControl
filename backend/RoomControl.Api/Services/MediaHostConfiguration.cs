using Microsoft.Extensions.Configuration;

namespace RoomControl.Api.Services;

/// <summary>独立媒体服务模式与连接参数；未显式配置时默认启用独立进程。</summary>
public static class MediaHostConfiguration
{
    /// <summary>独立媒体宿主进程模式，核心 API 通过内部 HTTP 调用媒体服务。</summary>
    public const string Remote = "Remote";
    /// <summary>进程内模式，媒体服务与核心 API 运行在同一进程。</summary>
    public const string InProcess = "InProcess";
    /// <summary>独立媒体宿主默认监听地址。</summary>
    public const string DefaultEndpoint = "http://127.0.0.1:5092";

    /// <summary>判断当前是否启用独立媒体宿主模式。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>未配置或配置为 InProcess 以外的值时返回 true，默认启用独立进程。</returns>
    public static bool IsRemote(IConfiguration configuration) =>
        !string.Equals(configuration["MediaHost:Mode"]?.Trim(), InProcess, StringComparison.OrdinalIgnoreCase);

    /// <summary>解析并校验媒体宿主端点地址，未配置时回退到默认地址。</summary>
    /// <param name="configuration">应用配置，读取 MediaHost:Endpoint。</param>
    /// <returns>校验通过的端点 URI。</returns>
    /// <remarks>校验规则与 <see cref="MediaTransportSecurity.ValidateEndpoint"/> 一致：HTTP 仅允许回环地址。</remarks>
    public static Uri ResolveEndpoint(IConfiguration configuration)
    {
        var configured = configuration["MediaHost:Endpoint"]?.Trim();
        var endpoint = string.IsNullOrWhiteSpace(configured) ? DefaultEndpoint : configured;
        return MediaTransportSecurity.ValidateEndpoint(endpoint, "MediaHost:Endpoint");
    }

    /// <summary>解析并校验内部通信共享密钥。</summary>
    /// <param name="configuration">应用配置，读取 MediaHost:SharedKey。</param>
    /// <returns>校验通过的共享密钥。</returns>
    public static string ResolveKey(IConfiguration configuration) =>
        MediaTransportSecurity.ValidateKey(configuration["MediaHost:SharedKey"], "MediaHost:SharedKey");

    /// <summary>校验媒体宿主配置完整性；Remote 模式下要求端点与密钥均合法。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <remarks>Mode 为空时按 Remote 处理；Mode 无法识别、端点非法或密钥不足 32 字节时抛出 <see cref="InvalidOperationException"/>。</remarks>
    public static void Validate(IConfiguration configuration)
    {
        var mode = configuration["MediaHost:Mode"]?.Trim();
        if (!string.IsNullOrWhiteSpace(mode) &&
            !string.Equals(mode, Remote, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mode, InProcess, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"MediaHost:Mode「{mode}」无效；支持 {Remote} 或 {InProcess}。");
        }

        if (!IsRemote(configuration))
        {
            return;
        }

        // Remote 模式下两项配置都必须合法，仅触发校验并丢弃结果。
        _ = ResolveEndpoint(configuration);
        _ = ResolveKey(configuration);
    }
}
