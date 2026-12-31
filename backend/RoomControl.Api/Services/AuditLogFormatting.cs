using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>统一日志中对象与电平的显示格式。</summary>
public static class AuditLogFormatting
{
    /// <summary>将教室格式化为可读路径，如「教室「主楼 · 101」」。</summary>
    /// <param name="room">教室对象。</param>
    /// <returns>格式化后的教室描述。</returns>
    public static string FormatRoom(Room room)
    {
        // 跳过未填写的楼栋/楼层，只拼接有值的部分。
        var parts = new[] { room.Building, room.Floor, room.Name }
            .Where(part => !string.IsNullOrWhiteSpace(part));
        return $"教室「{string.Join(" · ", parts)}」";
    }

    /// <summary>格式化控制点目标，包含教室路径与控制点名称。</summary>
    /// <param name="room">关联教室，可为空。</param>
    /// <param name="joinNames">控制点名称集合。</param>
    /// <param name="joinNumber">Join 号。</param>
    /// <returns>格式化后的控制点目标描述。</returns>
    public static string FormatJoinTarget(Room? room, IReadOnlyCollection<string> joinNames, int joinNumber)
    {
        // 控制点尚未关联映射时退化为 Join 号，保证日志仍可定位。
        var pointLabel = joinNames.Count > 0
            ? $"控制点「{string.Join("、", joinNames)}」"
            : $"Join {joinNumber}";
        return room is null ? pointLabel : $"{FormatRoom(room)}· {pointLabel}";
    }

    /// <summary>格式化电平值为中文描述。</summary>
    /// <param name="value">电平值，true 高电平 / false 低电平 / null 未上报。</param>
    /// <returns>中文电平描述。</returns>
    public static string FormatLevel(bool? value) => value switch
    {
        true => "高电平",
        false => "低电平",
        _ => "未上报",
    };
}
