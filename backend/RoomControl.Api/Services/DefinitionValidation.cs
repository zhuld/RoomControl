using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>接口保存与配置导入共用的品牌、中控与控制点定义校验。</summary>
internal static class DefinitionValidation
{
    public static string RequiredName(string? value, int maxLength, string label)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLength)
        {
            throw new ArgumentException($"{label}名称必填且不能超过 {maxLength} 个字符。");
        }

        return trimmed;
    }

    public static (string DisplayName, string Subtitle, string? LogoDataUrl) NormalizeBranding(
        string? displayName,
        string? subtitle,
        string? logoDataUrl)
    {
        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > Limits.MaxDisplayNameLength)
        {
            throw new ArgumentException($"站点名称必填且不能超过 {Limits.MaxDisplayNameLength} 个字符。");
        }

        var normalizedSubtitle = subtitle?.Trim() ?? string.Empty;
        if (normalizedSubtitle.Length > Limits.MaxSubtitleLength)
        {
            throw new ArgumentException($"副标题不能超过 {Limits.MaxSubtitleLength} 个字符。");
        }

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

    public static ControllerAdapterOption ValidateController(
        string? adapterTypeKey,
        string? host,
        int port,
        int ipid,
        string subject = "")
    {
        var prefix = string.IsNullOrEmpty(subject) ? string.Empty : $"{subject}的";
        var adapterType = ControllerAdapterTypes.Find(adapterTypeKey)
            ?? throw new ArgumentException($"{prefix}中控类型「{adapterTypeKey}」不受支持。");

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

        return adapterType;
    }

    public static string ValidateJoin(
        string? name,
        int sendJoinNumber,
        int stateJoinNumber,
        int? enableJoinNumber,
        string subject = "")
    {
        var prefix = string.IsNullOrEmpty(subject) ? string.Empty : $"{subject}的";
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > Limits.MaxNameLength)
        {
            throw new ArgumentException($"{prefix}控制点名称必填且不能超过 {Limits.MaxNameLength} 个字符。");
        }
        if (sendJoinNumber is < Limits.MinJoinNumber or > Limits.MaxJoinNumber ||
            stateJoinNumber is < Limits.MinJoinNumber or > Limits.MaxJoinNumber ||
            enableJoinNumber is < 0 or > Limits.MaxJoinNumber)
        {
            throw new ArgumentException(
                $"{prefix}发送与状态 Join 需在 {Limits.MinJoinNumber}–{Limits.MaxJoinNumber} 之间；使能 Join 可为 0 或 {Limits.MinJoinNumber}–{Limits.MaxJoinNumber}。");
        }

        return trimmed;
    }
}
