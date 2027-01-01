using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>端点共用的请求校验与字段规范化规则。</summary>
internal static class EndpointValidation
{
    /// <summary>校验定时任务定义并规范化名称；一次性任务会把站点本地时间转换为 UTC。</summary>
    /// <param name="request">任务定义表单。</param>
    /// <param name="siteTimeZone">站点时区，用于把 <see cref="ScheduleDefinitionRequest.RunAtLocal"/> 转为 UTC。</param>
    /// <returns>去除首尾空白后的任务名称，以及一次性任务的 UTC 执行时间（每周任务为 <c>null</c>）。</returns>
    /// <exception cref="ArgumentException">名称为空/过长、任务类型无效、未选择控制点、一次性任务时间缺失或已过期，或每周任务掩码/时间非法。</exception>
    internal static (string Name, DateTimeOffset? RunAtUtc) ValidateScheduleDefinition(
        ScheduleDefinitionRequest request,
        SiteTimeZone siteTimeZone)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > Limits.MaxNameLength)
        {
            throw new ArgumentException($"任务名称必填且不能超过 {Limits.MaxNameLength} 个字符。");
        }
        if (!Enum.IsDefined(request.Kind))
        {
            throw new ArgumentException("不支持的任务类型。");
        }
        if (request.JoinMappingIds is null || request.JoinMappingIds.Count == 0)
        {
            throw new ArgumentException("至少需要选择一个控制点。");
        }

        DateTimeOffset? runAtUtc = null;
        if (request.Kind == ScheduleKind.Once)
        {
            if (request.RunAtLocal is null)
            {
                throw new ArgumentException("一次性任务需要填写执行时间。");
            }

            // 界面上填写的是站点本地墙上时间，按 Site:TimeZoneId 转换为 UTC 后存储与调度。
            runAtUtc = siteTimeZone.ToUtc(request.RunAtLocal.Value);
            if (runAtUtc <= DateTimeOffset.UtcNow)
            {
                throw new ArgumentException("一次性任务的执行时间必须晚于当前时间。");
            }
        }
        // WeekdayMask 使用 7 位掩码（bit0 周一 … bit6 周日），LocalTime 限定在一天内。
        if (request.Kind == ScheduleKind.Weekly &&
            (request.WeekdayMask is < 1 or > 127 ||
             request.LocalTime < TimeSpan.Zero ||
             request.LocalTime >= TimeSpan.FromDays(1)))
        {
            throw new ArgumentException("每周任务需要选择重复日与执行时间。");
        }

        return (request.Name.Trim(), runAtUtc);
    }

    /// <summary>乐观并发校验：客户端携带的版本必须等于当前版本，否则拒绝覆盖并抛出冲突异常。</summary>
    /// <param name="requestedVersion">客户端提交的版本；为 <c>null</c> 表示旧客户端未携带版本，保持兼容不做校验。</param>
    /// <exception cref="ConflictException">携带的版本与当前版本不一致，对应 HTTP 409。</exception>
    internal static void EnsureVersion(int currentVersion, int? requestedVersion)
    {
        // 未携带版本视为旧客户端，保持兼容；携带旧版本时拒绝覆盖他人修改。
        if (requestedVersion is { } version && version != currentVersion)
        {
            throw new ConflictException("数据已被其他用户修改，请刷新后重试。");
        }
    }

    /// <summary>规范化创建/更新教室请求中的名称、楼栋与楼层，缺少楼栋或楼层时保留为空串。</summary>
    /// <exception cref="ArgumentException">教室名称为空/过长，或楼栋/楼层名称超过长度限制。</exception>
    internal static (string Name, string Building, string Floor) NormalizeRoom(CreateRoomRequest request)
    {
        var name = DefinitionValidation.RequiredName(request.Name, Limits.MaxNameLength, "教室");
        var building = request.Building?.Trim() ?? string.Empty;
        var floor = request.Floor?.Trim() ?? string.Empty;
        if (building.Length > Limits.MaxLocationNameLength || floor.Length > Limits.MaxLocationNameLength)
        {
            throw new ArgumentException($"楼栋与楼层名称不能超过 {Limits.MaxLocationNameLength} 个字符。");
        }

        return (name, building, floor);
    }

    /// <summary>校验教室所选的楼栋与楼层已存在于位置配置中，否则拒绝保存。</summary>
    /// <exception cref="ArgumentException">楼栋或楼层为空，或在配置页中找不到对应组合。</exception>
    internal static async Task EnsureLocationAsync(
        ControlDbContext db,
        string building,
        string floor,
        CancellationToken cancellationToken)
    {
        if (building.Length == 0 || floor.Length == 0)
        {
            throw new ArgumentException("请先在配置页选择楼栋与楼层。");
        }

        // 楼栋与楼层按名称关联教室，因此同时按二者名称校验存在性。
        var exists = await db.Floors.AnyAsync(
            item => item.Name == floor && item.Building.Name == building,
            cancellationToken);
        if (!exists)
        {
            throw new ArgumentException("所选楼栋或楼层未在配置页中定义，请重新选择。");
        }
    }

    /// <summary>校验并规范化楼栋或楼层名称（必填、去除首尾空白、限制最大长度）。</summary>
    internal static string NormalizeLocationName(string? name, string label) =>
        DefinitionValidation.RequiredName(name, Limits.MaxLocationNameLength, label);
}
