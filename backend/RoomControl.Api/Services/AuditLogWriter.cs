using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>写入审计记录；HTTP 请求与设备状态变化共用同一入口。</summary>
public sealed class AuditLogWriter(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> dbContextFactory,
    /// <summary>时间提供器。</summary>
    TimeProvider timeProvider)
{
    /// <summary>写入一条审计记录；使用独立上下文且不随请求取消，避免响应已发出时丢失日志。</summary>
    /// <param name="category">审计类别。</param>
    /// <param name="action">操作动作。</param>
    /// <param name="target">操作目标。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="statusCode">HTTP 状态码。</param>
    public async Task WriteAsync(
        string category,
        string action,
        string target,
        string actor,
        int statusCode)
    {
        // 日志写入是旁路操作，使用独立 DbContext，避免影响业务请求的取消或事务。
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        db.AuditLogs.Add(new AuditLog
        {
            Category = category,
            Action = Truncate(action, AuditLog.ActionMaxLength),
            Target = Truncate(target, AuditLog.TargetMaxLength),
            Actor = Truncate(actor, AuditLog.ActorMaxLength),
            StatusCode = statusCode,
            OccurredAtUtc = timeProvider.GetUtcNow(),
        });
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return Sanitize(value);
        }

        var length = maxLength - 1;
        // 不要拆分代理项对，避免截断后产生无效的 UTF-16 文本。
        if (char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }
        return Sanitize(value[..length]) + "…";
    }

    /// <summary>移除控制字符（换行、回车、制表等），防止审计日志被跨行注入伪造。</summary>
    /// <param name="value">待净化的字符串。</param>
    /// <returns>移除控制字符后的字符串。</returns>
    private static string Sanitize(string value)
    {
        var result = value;
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                result = result.Replace(ch, ' ');
            }
        }
        return result;
    }
}
