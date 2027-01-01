using System.Text;
using System.Text.RegularExpressions;

namespace RoomControl.Api.Services;

/// <summary>把接口映射为可读操作名，并把 Join 编号等细节拼接到操作描述中。</summary>
public static partial class AuditLogActions
{
    /// <summary>HTTP 接口路由到可读操作标签的映射表。</summary>
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["POST /api/auth/login"] = "登录",
        ["POST /api/auth/logout"] = "退出登录",
        ["POST /api/auth/change-password"] = "修改密码",
        // 界面偏好自早期版本起不再写入审计，这里保留映射用于翻译历史记录。
        ["PUT /api/auth/ui-preferences"] = "更新界面偏好设置",
        ["POST /api/users"] = "创建账号",
        ["PUT /api/users/{id}"] = "更新账号",
        ["DELETE /api/users/{id}"] = "删除账号",
        ["PUT /api/branding"] = "更新站点信息",
        ["PUT /api/logs/settings"] = "更新日志保留设置",
        ["POST /api/backups"] = "创建数据库备份",
        ["GET /api/camera/recordings/trash/settings"] = "查看录像回收站设置",
        ["PUT /api/camera/recordings/trash/settings"] = "更新录像回收站设置",
        ["POST /api/camera/recordings/trash/{trashId}/restore"] = "恢复录像",
        ["DELETE /api/camera/recordings/trash"] = "清空录像回收站",
        ["DELETE /api/camera/recordings/trash/{trashId}"] = "永久删除录像",
        ["POST /api/buildings"] = "创建楼栋",
        ["PUT /api/buildings/{buildingId}"] = "重命名楼栋",
        ["DELETE /api/buildings/{buildingId}"] = "删除楼栋",
        ["PUT /api/buildings/order"] = "调整楼栋顺序",
        ["POST /api/buildings/{buildingId}/floors"] = "创建楼层",
        ["PUT /api/floors/{floorId}"] = "重命名楼层",
        ["DELETE /api/floors/{floorId}"] = "删除楼层",
        ["POST /api/rooms"] = "创建教室",
        ["PUT /api/rooms/{roomId}"] = "更新教室",
        ["DELETE /api/rooms/{roomId}"] = "删除教室",
        ["PUT /api/rooms/{roomId}/camera"] = "配置网络摄像头",
        ["POST /api/rooms/{roomId}/cameras"] = "添加网络摄像头",
        ["PUT /api/rooms/{roomId}/cameras/{cameraId}"] = "配置网络摄像头",
        ["DELETE /api/rooms/{roomId}/cameras/{cameraId}"] = "删除网络摄像头",
        ["POST /api/rooms/{roomId}/camera/ptz"] = "操作摄像头云台",
        ["POST /api/rooms/{roomId}/cameras/{cameraId}/ptz"] = "操作摄像头云台",
        ["POST /api/rooms/{roomId}/camera/whep"] = "打开摄像头预览",
        ["POST /api/rooms/{roomId}/cameras/{cameraId}/whep"] = "打开摄像头预览",
        ["DELETE /api/rooms/{roomId}/camera/whep/{sessionId}"] = "关闭摄像头预览",
        ["DELETE /api/rooms/{roomId}/cameras/{cameraId}/whep/{sessionId}"] = "关闭摄像头预览",
        ["POST /api/rooms/{roomId}/camera/recordings/start"] = "开始摄像头录像",
        ["POST /api/rooms/{roomId}/cameras/{cameraId}/recordings/start"] = "开始摄像头录像",
        ["POST /api/rooms/{roomId}/camera/recordings/stop"] = "停止摄像头录像",
        ["DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}"] = "删除摄像头录像",
        ["DELETE /api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}"] = "删除摄像头录像片段",
        ["PUT /api/rooms/{roomId}/camera/ptz/presets/{presetId}"] = "保存摄像头预置位",
        ["POST /api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall"] = "调用摄像头预置位",
        ["PUT /api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}"] = "保存摄像头预置位",
        ["POST /api/rooms/{roomId}/cameras/{cameraId}/ptz/presets/{presetId}/recall"] = "调用摄像头预置位",
        ["POST /api/rooms/{roomId}/controller"] = "配置中控",
        ["PUT /api/controllers/{controllerId}"] = "更新中控",
        ["DELETE /api/controllers/{controllerId}"] = "删除中控",
        ["DELETE /api/controllers/{controllerId}/traffic"] = "清空通讯报文",
        ["POST /api/controllers/{controllerId}/joins"] = "创建控制点",
        ["PUT /api/controllers/{controllerId}/joins/order"] = "调整控制点顺序",
        ["POST /api/controllers/{controllerId}/joins/copy-all"] = "复制全部控制点到教室",
        ["PUT /api/joins/{mappingId}"] = "更新控制点",
        ["DELETE /api/joins/{mappingId}"] = "删除控制点",
        ["POST /api/joins/{mappingId}/copy"] = "复制控制点到教室",
        ["POST /api/joins/{mappingId}/pulse"] = "发送",
        ["POST /api/joins/{mappingId}/analog"] = "发送模拟量",
        ["POST /api/joins/{mappingId}/serial"] = "发送串口指令",
        ["POST /api/schedules"] = "创建定时任务",
        ["PUT /api/schedules/groups/{groupId}"] = "更新定时任务",
        ["DELETE /api/schedules/groups/{groupId}"] = "删除定时任务",
        ["DELETE /api/schedules/{scheduleId}"] = "删除定时任务",
        ["POST /api/schedules/groups/{groupId}/pause"] = "暂停定时任务",
        ["POST /api/schedules/groups/{groupId}/resume"] = "恢复定时任务",
        ["POST /api/schedules/groups/{groupId}/run"] = "立即执行定时任务",
        ["POST /api/manual-tasks"] = "创建手动任务",
        ["PUT /api/manual-tasks/{taskId}"] = "更新手动任务",
        ["DELETE /api/manual-tasks/{taskId}"] = "删除手动任务",
        ["PUT /api/manual-tasks/order"] = "调整手动任务顺序",
        ["POST /api/manual-tasks/{taskId}/run"] = "执行手动任务",
        ["GET /api/config/export"] = "导出配置",
        ["GET /api/backups"] = "查看备份列表",
        ["GET /api/logs"] = "查询操作日志",
        ["GET /api/rooms/{roomId}/camera/recordings/{recordingId}/{segmentId}"] = "下载或预览录像片段",
        ["GET /api/camera/recordings/trash/{trashId}"] = "下载回收站录像",
        ["POST /api/config/import"] = "导入配置",
        ["POST /api/system/modules/{moduleId}/control"] = "控制服务模块",
    };

    /// <summary>按方法匹配历史记录中的具体请求路径与路由模板，生成可读操作名。</summary>
    private static readonly IReadOnlyList<RouteLabelMatcher> Matchers = BuildMatchers();

    /// <summary>将路由中的参数占位符规范化为 <c>{参数名}</c> 形式。</summary>
    /// <param name="route">原始路由字符串。</param>
    /// <returns>规范化后的路由。</returns>
    private static string NormalizeRoute(string route) => RouteConstraint().Replace(route, "{$1}");

    /// <summary>构造旧记录路由模板匹配器，兼容历史记录中保存的具体 ID 与附加明细。</summary>
    private static IReadOnlyList<RouteLabelMatcher> BuildMatchers()
    {
        var matchers = new List<RouteLabelMatcher>(Labels.Count);
        foreach (var (key, label) in Labels)
        {
            var separator = key.IndexOf(' ');
            if (separator <= 0)
            {
                continue;
            }
            var method = key[..separator];
            var template = key[(separator + 1)..];
            // 通配回退模板由 FindLabel 单独识别，不参与逐段匹配。
            if (template.Contains("{**", StringComparison.Ordinal))
            {
                continue;
            }

            var pattern = new StringBuilder("^");
            var index = 0;
            while (index < template.Length)
            {
                var open = template.IndexOf('{', index);
                if (open < 0)
                {
                    pattern.Append(Regex.Escape(template[index..]));
                    break;
                }
                if (open > index)
                {
                    pattern.Append(Regex.Escape(template[index..open]));
                }
                var close = template.IndexOf('}', open + 1);
                if (close < 0)
                {
                    pattern.Append(Regex.Escape(template[open..]));
                    break;
                }
                // 单个路由参数匹配一个路径段，具体 GUID、数字等均可命中模板。
                pattern.Append("[^/]+");
                index = close + 1;
            }
            pattern.Append('$');
            matchers.Add(new RouteLabelMatcher(
                method,
                new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                label));
        }
        return matchers;
    }

    /// <summary>按方法与规范化路由查找可读操作名；兼容模板占位符与具体 ID。</summary>
    /// <param name="method">HTTP 方法。</param>
    /// <param name="route">规范化后的请求路由。</param>
    /// <returns>命中的可读操作名；无法识别时返回 null。</returns>
    private static string? FindLabel(string method, string route)
    {
        if (route.Contains("{**", StringComparison.Ordinal))
        {
            return "访问未知接口";
        }
        if (Labels.TryGetValue($"{method} {route}", out var exact))
        {
            return exact;
        }
        foreach (var matcher in Matchers)
        {
            if (matcher.Method.Equals(method, StringComparison.OrdinalIgnoreCase) &&
                matcher.Pattern.IsMatch(route))
            {
                return matcher.Label;
            }
        }
        return null;
    }

    /// <summary>将 HTTP 接口调用解析为可读操作名。</summary>
    /// <param name="method">HTTP 方法。</param>
    /// <param name="route">请求路由。</param>
    /// <param name="detail">补充明细，可为空。</param>
    /// <returns>可读的操作描述。</returns>
    public static string Resolve(string method, string route, string? detail)
    {
        // 以“HTTP 方法 + 规范化路由”作为查表键，去掉约束后缀后才能命中映射表。
        var normalizedRoute = NormalizeRoute(route);
        // 路由回退模板表示未匹配到任何业务接口，直接返回可读说明。
        if (normalizedRoute.Contains("{**", StringComparison.Ordinal))
        {
            return "访问未知接口";
        }
        var key = $"{method} {normalizedRoute}";
        // 未登记的接口回退为原始方法与路由模板，保持可追溯。
        var label = Labels.TryGetValue(key, out var found) ? found : key;
        return string.IsNullOrWhiteSpace(detail) ? label : $"{label} {detail}";
    }

    /// <summary>把摄像头云台连续移动和预置位操作解析为具体、可读的审计动作。</summary>
    /// <param name="route">匹配到的接口路由。</param>
    /// <param name="direction">移动方向（枚举数字或英文字符串）。</param>
    /// <param name="moving">true 开始移动，false 停止移动；null 表示请求未携带。</param>
    /// <param name="presetId">预置位编号，非预置位操作为 null。</param>
    /// <returns>包含预置位编号或方向的中文动作描述。</returns>
    public static string ResolvePtz(string route, string? direction, bool? moving, int? presetId)
    {
        if (route.EndsWith("/recall", StringComparison.OrdinalIgnoreCase) && presetId.HasValue)
        {
            return $"调用摄像头预置位 {presetId.Value}";
        }
        if (route.Contains("/presets/", StringComparison.OrdinalIgnoreCase) && presetId.HasValue)
        {
            return $"保存摄像头预置位 {presetId.Value}";
        }

        // 方向可能以数字枚举或英文名上报，统一转换为中文方向名。
        var directionName = NormalizePtzDirection(direction);
        if (!moving.HasValue || directionName.Length == 0)
        {
            return "操作摄像头云台";
        }
        return moving.Value
            ? $"开始摄像头{directionName}"
            : $"停止摄像头{directionName}";
    }

    /// <summary>把云台方向（数字枚举或英文名）转换为中文方向描述。</summary>
    /// <param name="direction">原始方向值。</param>
    /// <returns>中文方向名；无法识别时返回空字符串。</returns>
    private static string NormalizePtzDirection(string? direction)
    {
        if (int.TryParse(direction, out var numericDirection))
        {
            direction = numericDirection switch
            {
                0 => "Up",
                1 => "Down",
                2 => "Left",
                3 => "Right",
                4 => "ZoomIn",
                5 => "ZoomOut",
                _ => string.Empty,
            };
        }
        return direction?.Trim() switch
        {
            "Up" => "向上移动",
            "Down" => "向下移动",
            "Left" => "向左移动",
            "Right" => "向右移动",
            "ZoomIn" => "放大",
            "ZoomOut" => "缩小",
            _ => string.Empty,
        };
    }

    /// <summary>旧记录保存的是「方法 + 路由」模板；读取时翻译为可读动作，新记录已直接保存为可读文案。</summary>
    public static string Localize(string action)
    {
        // 以第一个空格拆分“方法 路由”形式的历史记录。
        var separator = action.IndexOf(' ');
        if (separator <= 0)
        {
            // 没有空格说明已经是中文文案，原样返回。
            return action;
        }

        var method = action[..separator];
        var remainder = action[(separator + 1)..];
        // 旧记录可能在路由模板后附带 Join 编号等明细，路径本身不含空格，按首个空格拆分。
        var detailSeparator = remainder.IndexOf(' ');
        var route = detailSeparator < 0 ? remainder : remainder[..detailSeparator];
        var detail = detailSeparator < 0 ? null : remainder[(detailSeparator + 1)..];
        if (!route.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            // 非 API 路由模板的历史文本保持不变。
            return action;
        }

        var label = FindLabel(method, NormalizeRoute(route)) ?? "未知操作";
        return string.IsNullOrWhiteSpace(detail) ? label : $"{label} {detail}";
    }

    /// <summary>匹配路由参数约束后缀（如 <c>{mappingId:guid}</c>），用于规范化为 <c>{mappingId}</c>。</summary>
    [GeneratedRegex(@"\{(\w+):[^}]+\}")]
    private static partial Regex RouteConstraint();

    /// <summary>单个路由模板的匹配器：方法、正则表达式与对应的可读操作名。</summary>
    private sealed record RouteLabelMatcher(string Method, Regex Pattern, string Label);
}
