using System.Security.Cryptography;
using System.Text;

namespace RoomControl.Api.Integrations;

/// <summary>把摄像头返回的 WWW-Authenticate 挑战转换为 Digest（RFC 7616，qop=auth）认证头；不再发送明文 Basic 凭据。</summary>
public static class DigestAuth
{
    /// <summary>
    /// 根据摄像头返回的 <c>WWW-Authenticate</c> 挑战生成 Authorization 头；挑战为空、仅支持 Basic、缺少 nonce 或算法不受支持时返回 <c>null</c>。
    /// </summary>
    /// <param name="challenge">摄像头 401 响应中的认证挑战，仅支持 Digest（Basic 会明文暴露账号密码，已拒绝）。</param>
    /// <param name="username">摄像头账号。</param>
    /// <param name="password">摄像头密码。</param>
    /// <param name="method">HTTP 方法，参与 Digest HA2 计算。</param>
    /// <param name="requestUri">请求路径与查询串，需与发送请求时保持一致。</param>
    /// <param name="clientNonce">Digest cnonce；为 <c>null</c> 时随机生成，测试可固定以保证输出稳定。</param>
    /// <param name="nonceCount">Digest nc 计数值，默认首个请求为 00000001。</param>
    /// <returns>可直接写入 Authorization 请求头的字符串，或 <c>null</c> 表示无法完成认证。</returns>
    /// <remarks>仅支持 RFC 7616 的 MD5 算法；若挑战声明 qop 则只使用 auth（无 qop 时按兼容旧设备的公式计算）。</remarks>
    public static string? CreateAuthorizationHeader(
        string? challenge,
        string username,
        string password,
        string method,
        string requestUri,
        // clientNonce：测试时可注入固定 cnonce；为 null 时随机生成，避免每次请求重放。
        string? clientNonce = null,
        // nonceCount：同一 nonce 下的请求递增计数，默认首个请求为 00000001。
        string nonceCount = "00000001")
    {
        if (string.IsNullOrWhiteSpace(challenge))
        {
            return null;
        }

        var text = challenge.Trim();
        if (text.StartsWith("Basic", StringComparison.OrdinalIgnoreCase))
        {
            // 摄像头 HTTP 客户端固定使用明文 HTTP，不能通过 Basic 发送可逆的账号密码。
            return null;
        }

        if (!text.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // 解析 key=value 列表，参数名大小写不敏感。
        var parameters = ParseParameters(text["Digest".Length..]);
        var realm = parameters.GetValueOrDefault("realm") ?? string.Empty;
        var nonce = parameters.GetValueOrDefault("nonce");
        if (string.IsNullOrEmpty(nonce))
        {
            return null;
        }

        // 海康摄像头固定使用 MD5；其它算法暂不支持，交给调用方报错。
        var algorithm = parameters.GetValueOrDefault("algorithm");
        if (!string.IsNullOrEmpty(algorithm) && !algorithm.Equals("MD5", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // 挑战可能列出多个 qop 选项，优先选择 auth；找不到则退回无 qop 的旧公式。
        var qop = parameters.GetValueOrDefault("qop")?
            .Split(',', StringSplitOptions.TrimEntries)
            .FirstOrDefault(value => value.Equals("auth", StringComparison.OrdinalIgnoreCase));
        var cnonce = clientNonce ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

        // HA1 = MD5(username:realm:password)，HA2 = MD5(method:requestUri)。
        var ha1 = Md5($"{username}:{realm}:{password}");
        var ha2 = Md5($"{method}:{requestUri}");
        // 有 qop 时响应包含 nc/cnonce/qop，否则使用旧版三段公式。
        var response = qop is null
            ? Md5($"{ha1}:{nonce}:{ha2}")
            : Md5($"{ha1}:{nonce}:{nonceCount}:{cnonce}:{qop}:{ha2}");

        // 所有写入引号参数的字段先转义引号/反斜杠并拒绝控制字符，避免挑战内容造成请求头注入或畸形。
        var safeUsername = EscapeQuoted(username);
        var safeRealm = EscapeQuoted(realm);
        var safeNonce = EscapeQuoted(nonce);
        var safeUri = EscapeQuoted(requestUri);
        var safeCnonce = EscapeQuoted(cnonce);
        if (safeUsername is null || safeRealm is null || safeNonce is null ||
            safeUri is null || safeCnonce is null ||
            nonceCount.Length == 0 || nonceCount.Length > 16 || !nonceCount.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        var header = new StringBuilder()
            .Append("Digest username=\"").Append(safeUsername)
            .Append("\", realm=\"").Append(safeRealm)
            .Append("\", nonce=\"").Append(safeNonce)
            .Append("\", uri=\"").Append(safeUri)
            .Append("\", response=\"").Append(response)
            .Append("\", algorithm=MD5");

        if (qop is not null)
        {
            header.Append(", qop=").Append(qop)
                .Append(", nc=").Append(nonceCount)
                .Append(", cnonce=\"").Append(safeCnonce).Append('"');
        }

        // 服务端返回的 opaque 必须原样回传；包含控制字符或非法转义时拒绝构造请求头。
        if (parameters.GetValueOrDefault("opaque") is { Length: > 0 } opaque)
        {
            var safeOpaque = EscapeQuoted(opaque);
            if (safeOpaque is null)
            {
                return null;
            }
            header.Append(", opaque=\"").Append(safeOpaque).Append('"');
        }

        return header.ToString();
    }

    /// <summary>转义 Digest 引号参数中的反斜杠与双引号；包含控制字符时返回 null。</summary>
    private static string? EscapeQuoted(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return null;
            }
        }

        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    /// <summary>解析 Digest 挑战中的参数列表：按逗号切分 key=value，引号内的逗号与反斜杠转义不参与切分。</summary>
    private static Dictionary<string, string> ParseParameters(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < text.Length)
        {
            // 跳过参数之间的逗号与空白。
            while (index < text.Length && (text[index] == ',' || char.IsWhiteSpace(text[index])))
            {
                index++;
            }

            var nameStart = index;
            while (index < text.Length && text[index] != '=')
            {
                index++;
            }

            if (index >= text.Length)
            {
                break;
            }

            var name = text[nameStart..index].Trim();
            index++;
            string value;
            if (index < text.Length && text[index] == '"')
            {
                // 引号包裹的值允许包含逗号，反斜杠转义下一个字符。
                index++;
                var builder = new StringBuilder();
                while (index < text.Length && text[index] != '"')
                {
                    if (text[index] == '\\' && index + 1 < text.Length)
                    {
                        index++;
                    }

                    builder.Append(text[index]);
                    index++;
                }

                index++;
                value = builder.ToString();
            }
            else
            {
                // 未加引号的值一直读到下一个逗号。
                var valueStart = index;
                while (index < text.Length && text[index] != ',')
                {
                    index++;
                }

                value = text[valueStart..index].Trim();
            }

            result[name] = value;
        }

        return result;
    }

    /// <summary>计算字符串 UTF-8 字节的 MD5，并以小写十六进制返回。</summary>
    private static string Md5(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
