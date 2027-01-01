using System.Text.Json;

namespace RoomControl.Api.Services;

/// <summary>从云台请求体与路由值提取方向、动作和预置位编号，生成更精确的审计动作。</summary>
internal static class AuditPtzActionResolver
{
    /// <summary>从云台请求体与路由值提取方向、动作和预置位编号，生成更精确的审计动作。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="route">匹配到的路由模板。</param>
    /// <returns>非云台请求返回 null。</returns>
    /// <remarks>读取请求体前启用缓冲并在读取后复位流位置，保证后续模型绑定仍能读取原始 JSON。</remarks>
    public static async Task<string?> ResolveAsync(HttpContext context, string route)
    {
        var path = context.Request.Path.Value;
        if (string.IsNullOrEmpty(path) ||
            !(path.Contains("/camera/ptz", StringComparison.OrdinalIgnoreCase) ||
              (path.Contains("/cameras/", StringComparison.OrdinalIgnoreCase) &&
               path.Contains("/ptz", StringComparison.OrdinalIgnoreCase))))
        {
            return null;
        }

        string? direction = null;
        bool? moving = null;
        if (HttpMethods.IsPost(context.Request.Method) &&
            context.Request.ContentLength is not 0)
        {
            try
            {
                context.Request.EnableBuffering();
                context.Request.Body.Position = 0;
                using var document = await JsonDocument.ParseAsync(context.Request.Body);
                var root = document.RootElement;
                // direction 可能是数字枚举或字符串，统一保留原始文本交由动作解析层翻译。
                if (root.TryGetProperty("direction", out var directionElement))
                {
                    direction = directionElement.ValueKind == JsonValueKind.String
                        ? directionElement.GetString()
                        : directionElement.GetRawText();
                }
                if (root.TryGetProperty("moving", out var movingElement) &&
                    movingElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    moving = movingElement.GetBoolean();
                }
                context.Request.Body.Position = 0;
            }
            catch (JsonException)
            {
                // 请求体非法 JSON 时仍复位流，让后续处理给出原本的 400 响应。
                context.Request.Body.Position = 0;
            }
        }

        int? presetId = null;
        if (context.Request.RouteValues.TryGetValue("presetId", out var rawPresetId) &&
            int.TryParse(rawPresetId?.ToString(), out var parsedPresetId))
        {
            presetId = parsedPresetId;
        }
        return AuditLogActions.ResolvePtz(route, direction, moving, presetId);
    }
}
