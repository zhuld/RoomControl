using System.Text;

namespace RoomControl.Gateway;

/// <summary>内部服务共享密钥的校验规则，供独立宿主启动与 API 配置校验共用。</summary>
public static class InternalHttpSecurity
{
    /// <summary>校验内部通信共享密钥的强度并拒绝文档示例占位符。</summary>
    /// <param name="value">待校验的密钥配置值。</param>
    /// <param name="setting">配置项名称，用于错误消息。</param>
    /// <returns>校验通过的原始密钥。</returns>
    public static string ValidateSharedKey(string? value, string setting)
    {
        // 按 UTF-8 字节数而非字符数校验，确保实际密钥强度下限。
        var byteCount = string.IsNullOrWhiteSpace(value) ? 0 : Encoding.UTF8.GetByteCount(value);
        if (byteCount < 32)
        {
            throw new InvalidOperationException(
                $"{setting} 必须至少包含 32 个 UTF-8 字节，当前值为 {byteCount} 字节。");
        }

        if (IsPlaceholderKey(value))
        {
            throw new InvalidOperationException($"{setting} 不能使用示例占位符，请替换为随机生成的密钥。");
        }

        return value!;
    }

    /// <summary>判断密钥是否属于文档示例或常见占位符。</summary>
    /// <param name="value">待检查的密钥文本。</param>
    /// <returns>属于占位符时返回 true。</returns>
    public static bool IsPlaceholderKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim();
        return normalized.StartsWith("replace-with", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("change-me", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("changeme", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("example-secret", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("your-secret", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("placeholder", StringComparison.OrdinalIgnoreCase);
    }
}
