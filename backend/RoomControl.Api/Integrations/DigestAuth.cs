using System.Security.Cryptography;
using System.Text;

namespace RoomControl.Api.Integrations;

/// <summary>把海康摄像头返回的 WWW-Authenticate 挑战转换为 Basic 或 Digest（RFC 7616，qop=auth）认证头。</summary>
public static class DigestAuth
{
    /// <summary>
    /// 生成 Authorization 头；挑战为空或算法不受支持时返回 <c>null</c>。
    /// <paramref name="clientNonce"/> 与 <paramref name="nonceCount"/> 仅为固定输出便于测试。
    /// </summary>
    public static string? CreateAuthorizationHeader(
        string? challenge,
        string username,
        string password,
        string method,
        string requestUri,
        // clientNonce：保存client Nonce值。
        string? clientNonce = null,
        // nonceCount：nonce Count数量。
        string nonceCount = "00000001")
    {
        if (string.IsNullOrWhiteSpace(challenge))
        {
            return null;
        }

        // text：保存text值。
        var text = challenge.Trim();
        if (text.StartsWith("Basic", StringComparison.OrdinalIgnoreCase))
        {
            // credentials：保存credentials值。
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            return $"Basic {credentials}";
        }

        if (!text.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // parameters：保存parameters值。
        var parameters = ParseParameters(text["Digest".Length..]);
        // realm：保存realm值。
        var realm = parameters.GetValueOrDefault("realm") ?? string.Empty;
        // nonce：保存nonce值。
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

        // qop：保存qop值。
        var qop = parameters.GetValueOrDefault("qop")?
            .Split(',', StringSplitOptions.TrimEntries)
            .FirstOrDefault(value => value.Equals("auth", StringComparison.OrdinalIgnoreCase));
        // cnonce：保存cnonce值。
        var cnonce = clientNonce ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

        // ha1：保存ha1值。
        var ha1 = Md5($"{username}:{realm}:{password}");
        // ha2：保存ha2值。
        var ha2 = Md5($"{method}:{requestUri}");
        // response：远端或方法返回的响应对象。
        var response = qop is null
            ? Md5($"{ha1}:{nonce}:{ha2}")
            : Md5($"{ha1}:{nonce}:{nonceCount}:{cnonce}:{qop}:{ha2}");

        // header：保存header值。
        var header = new StringBuilder()
            .Append("Digest username=\"").Append(username)
            .Append("\", realm=\"").Append(realm)
            .Append("\", nonce=\"").Append(nonce)
            .Append("\", uri=\"").Append(requestUri)
            .Append("\", response=\"").Append(response)
            .Append("\", algorithm=MD5");

        if (qop is not null)
        {
            header.Append(", qop=").Append(qop)
                .Append(", nc=").Append(nonceCount)
                .Append(", cnonce=\"").Append(cnonce).Append('"');
        }

        if (parameters.GetValueOrDefault("opaque") is { Length: > 0 } opaque)
        {
            header.Append(", opaque=\"").Append(opaque).Append('"');
        }

        return header.ToString();
    }

    // 按逗号切分 key=value；引号内的逗号与转义字符不参与切分。
    private static Dictionary<string, string> ParseParameters(string text)
    {
        // result：新创建的 本次操作产生的结果。
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // index：集合或缓冲区中的位置。
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && (text[index] == ',' || char.IsWhiteSpace(text[index])))
            {
                index++;
            }

            // nameStart：保存name Start值。
            var nameStart = index;
            while (index < text.Length && text[index] != '=')
            {
                index++;
            }

            if (index >= text.Length)
            {
                break;
            }

            // name：用于匹配或展示的名称。
            var name = text[nameStart..index].Trim();
            index++;
            // value：经判断或转换后的单个值。
            string value;
            if (index < text.Length && text[index] == '"')
            {
                index++;
                // builder：新创建的 用于配置或构造对象的生成器。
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
                // valueStart：保存value Start值。
                var valueStart = index;
                while (index < text.Length && text[index] != ',')
                {
                    index++;
                }

                value = text[valueStart..index].Trim();
            }

            result[name] = value;
        }

        // result：本次操作产生的结果。
        return result;
    }

    /// <summary>执行Md5的具体处理。</summary>
    private static string Md5(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
