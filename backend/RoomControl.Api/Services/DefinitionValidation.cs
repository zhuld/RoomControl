using System.Net;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>接口保存与配置导入共用的品牌、中控与控制点定义校验。</summary>
internal static class DefinitionValidation
{
    /// <summary>校验并返回必填名称，去除两端空白并检查最大长度。</summary>
    /// <param name="value">原始名称。</param>
    /// <param name="maxLength">最大允许长度。</param>
    /// <param name="label">用于错误提示的对象标签。</param>
    /// <returns>去除空白后的名称。</returns>
    public static string RequiredName(string? value, int maxLength, string label)
    {
        // trimmed：保存trimmed值。
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLength)
        {
            throw new ArgumentException($"{label}名称必填且不能超过 {maxLength} 个字符。");
        }

        // trimmed：保存trimmed值。
        return trimmed;
    }

    /// <summary>规范化品牌信息：名称、副标题与 Logo Data URL。</summary>
    /// <param name="displayName">站点显示名称。</param>
    /// <param name="subtitle">站点副标题。</param>
    /// <param name="logoDataUrl">Logo Data URL。</param>
    /// <returns>规范化后的 (名称, 副标题, Logo URL)。</returns>
    public static (string DisplayName, string Subtitle, string? LogoDataUrl) NormalizeBranding(
        string? displayName,
        string? subtitle,
        string? logoDataUrl)
    {
        // name：用于匹配或展示的名称。
        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > Limits.MaxDisplayNameLength)
        {
            throw new ArgumentException($"站点名称必填且不能超过 {Limits.MaxDisplayNameLength} 个字符。");
        }

        // normalizedSubtitle：保存normalized Subtitle值。
        var normalizedSubtitle = subtitle?.Trim() ?? string.Empty;
        if (normalizedSubtitle.Length > Limits.MaxSubtitleLength)
        {
            throw new ArgumentException($"副标题不能超过 {Limits.MaxSubtitleLength} 个字符。");
        }

        // logo：保存logo值。
        var logo = string.IsNullOrWhiteSpace(logoDataUrl) ? null : logoDataUrl;
        if (logo is not null &&
            (logo.Length > Limits.MaxLogoLength ||
             !logo.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                $"Logo 必须是上传的图片且不能超过 {Limits.MaxLogoImageKilobytes} KB。");
        }

        return (name, normalizedSubtitle, logo);
    }

    /// <summary>校验中控定义并返回匹配的适配器选项。</summary>
    /// <param name="adapterTypeKey">中控适配器类型标识。</param>
    /// <param name="host">中控主机地址。</param>
    /// <param name="port">中控 TCP 端口。</param>
    /// <param name="ipid">Crestron IPID。</param>
    /// <param name="subject">用于错误提示前缀的对象描述。</param>
    /// <returns>匹配的中控适配器选项。</returns>
    public static ControllerAdapterOption ValidateController(
        string? adapterTypeKey,
        string? host,
        int port,
        int ipid,
        // subject：保存subject值。
        string subject = "")
    {
        // prefix：保存prefix值。
        var prefix = string.IsNullOrEmpty(subject) ? string.Empty : $"{subject}的";
        // adapterType：保存adapter Type值。
        var adapterType = ControllerAdapterTypes.Find(adapterTypeKey)
            ?? throw new ArgumentException($"{prefix}中控类型「{adapterTypeKey}」不受支持。");

        // trimmedHost：保存主机地址。
        var trimmedHost = host?.Trim() ?? string.Empty;
        if (trimmedHost.Length == 0)
        {
            throw new ArgumentException($"{prefix}中控主机地址必填。");
        }
        if (trimmedHost.Length > Limits.MaxHostLength)
        {
            throw new ArgumentException($"{prefix}中控主机地址不能超过 {Limits.MaxHostLength} 个字符。");
        }
        if (port is < 1 or > Limits.MaxTcpPort || ipid is < 0 or > Limits.MaxIpid)
        {
            throw new ArgumentException(
                $"{prefix}中控端口需在 1–{Limits.MaxTcpPort} 之间，IPID 需在 0–{Limits.MaxIpid} 之间。");
        }

        if (IPAddress.TryParse(trimmedHost, out var hostAddress) && ControllerAddressPolicy.IsBlocked(hostAddress))
        {
            throw new ArgumentException($"{prefix}中控主机地址不能是 0.0.0.0/8、链路本地、多播、240.0.0.0/4 或 IPv6 地址。");
        }

        // adapterType：保存adapter Type值。
        return adapterType;
    }

    /// <summary>校验控制点 Join 号并返回规范化后的名称。</summary>
    /// <param name="name">控制点名称。</param>
    /// <param name="sendJoinNumber">发送 Join 号。</param>
    /// <param name="stateJoinNumber">状态 Join 号。</param>
    /// <param name="enableJoinNumber">使能 Join 号，0 表示未配置。</param>
    /// <param name="subject">用于错误提示前缀的对象描述。</param>
    /// <returns>去除空白后的控制点名称。</returns>
    public static string ValidateJoin(
        string? name,
        int sendJoinNumber,
        int stateJoinNumber,
        int? enableJoinNumber,
        // subject：保存subject值。
        string subject = "",
        // kind：保存kind值。
        JoinKind kind = JoinKind.Digital)
    {
        // prefix：保存prefix值。
        var prefix = string.IsNullOrEmpty(subject) ? string.Empty : $"{subject}的";
        // trimmed：保存trimmed值。
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > Limits.MaxNameLength)
        {
            throw new ArgumentException($"{prefix}控制点名称必填且不能超过 {Limits.MaxNameLength} 个字符。");
        }
        // maxJoinNumber：保存max Join Number值。
        var maxJoinNumber = kind == JoinKind.Digital ? Limits.MaxJoinNumber : ushort.MaxValue + 1;
        if (!Enum.IsDefined(kind) ||
            sendJoinNumber is < Limits.MinJoinNumber || sendJoinNumber > maxJoinNumber ||
            stateJoinNumber is < Limits.MinJoinNumber || stateJoinNumber > maxJoinNumber ||
            enableJoinNumber is < 0 || enableJoinNumber > Limits.MaxJoinNumber ||
            (kind != JoinKind.Digital && enableJoinNumber.GetValueOrDefault() != 0))
        {
            throw new ArgumentException(kind == JoinKind.Digital
                ? $"{prefix}发送与状态 Join 需在 {Limits.MinJoinNumber}–{Limits.MaxJoinNumber} 之间；使能 Join 可为 0 或 {Limits.MinJoinNumber}–{Limits.MaxJoinNumber}。"
                : $"{prefix}模拟与串口 Join 需在 {Limits.MinJoinNumber}–{maxJoinNumber} 之间，且不能配置使能 Join。");
        }

        // trimmed：保存trimmed值。
        return trimmed;
    }

}
