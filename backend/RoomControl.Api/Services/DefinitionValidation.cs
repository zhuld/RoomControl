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
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLength)
        {
            throw new ArgumentException($"{label}名称必填且不能超过 {maxLength} 个字符。");
        }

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

        // 只接受限定栅格格式的 base64 Data URL，并校验解码后的文件头与大小，拒绝 SVG/HTML 等内容。
        var logo = string.IsNullOrWhiteSpace(logoDataUrl) ? null : logoDataUrl;
        if (logo is not null && !IsValidLogoDataUrl(logo))
        {
            throw new ArgumentException(
                $"Logo 必须是 PNG、JPG、GIF 或 WebP 图片且不能超过 {Limits.MaxLogoImageKilobytes} KB。");
        }

        return (name, normalizedSubtitle, logo);
    }

    /// <summary>校验 Logo 为指定栅格图片格式的 base64 Data URL，解码后不超过大小限制且文件头与声明格式一致。</summary>
    private static bool IsValidLogoDataUrl(string logo)
    {
        if (logo.Length > Limits.MaxLogoLength)
        {
            return false;
        }

        var comma = logo.IndexOf(',');
        if (comma <= 0 || !logo[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var mime = logo[..comma][..^";base64".Length];
        string? format = mime.ToLowerInvariant() switch
        {
            "data:image/png" => "png",
            "data:image/jpeg" or "data:image/jpg" => "jpeg",
            "data:image/gif" => "gif",
            "data:image/webp" => "webp",
            _ => null
        };
        if (format is null)
        {
            return false;
        }

        var payload = logo[(comma + 1)..];
        if (payload.Length == 0 || payload.Length > Limits.MaxLogoImageKilobytes * 1024 * 2)
        {
            return false;
        }

        var buffer = new byte[Limits.MaxLogoImageKilobytes * 1024];
        if (!Convert.TryFromBase64String(payload, buffer, out var written) || written == 0)
        {
            return false;
        }

        var bytes = buffer.AsSpan(0, written);
        return format switch
        {
            "png" => bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
            "jpeg" => bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
            "gif" => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8),
            "webp" => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
            _ => false
        };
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
        string subject = "")
    {
        // subject 是错误提示中的对象前缀（如“教室A的”），为空时不加前缀。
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

        // 主机地址若为 IP 字面量，拒绝广播、链路本地、多播等危险网段，防止被用作 SSRF 跳板。
        if (IPAddress.TryParse(trimmedHost, out var hostAddress) && ControllerAddressPolicy.IsBlocked(hostAddress))
        {
            throw new ArgumentException($"{prefix}中控主机地址不能是 0.0.0.0/8、链路本地、多播、240.0.0.0/4 或 IPv6 地址。");
        }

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
        string subject = "",
        JoinKind kind = JoinKind.Digital)
    {
        var prefix = string.IsNullOrEmpty(subject) ? string.Empty : $"{subject}的";
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > Limits.MaxNameLength)
        {
            throw new ArgumentException($"{prefix}控制点名称必填且不能超过 {Limits.MaxNameLength} 个字符。");
        }
        // 数字 Join 按 Crestron 约定上限为 32768；模拟与串口 Join 可使用完整的 16 位无符号范围。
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

        return trimmed;
    }

}
