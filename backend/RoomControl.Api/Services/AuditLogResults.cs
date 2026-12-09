using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace RoomControl.Api.Services;

/// <summary>后台与批量下发没有 HTTP 响应，用与接口一致的结果码写入操作记录。</summary>
public static class AuditLogResults
{
    /// <summary>命令已被接受，映射为 202。</summary>
    public const int CommandAccepted = StatusCodes.Status202Accepted;
    /// <summary>目标缺失，映射为 409。</summary>
    public const int TargetMissing = StatusCodes.Status409Conflict;
    /// <summary>意外失败，映射为 500。</summary>
    public const int UnexpectedFailure = StatusCodes.Status500InternalServerError;

    /// <summary>根据异常类型映射为对应的 HTTP 状态码。</summary>
    /// <param name="exception">捕获到的异常。</param>
    /// <returns>HTTP 状态码。</returns>
    public static int FromException(Exception exception) => exception switch
    {
        KeyNotFoundException => StatusCodes.Status404NotFound,
        ArgumentException => StatusCodes.Status400BadRequest,
        ConflictException => StatusCodes.Status409Conflict,
        DbUpdateException dbUpdate when DatabaseErrorClassifier.IsUniqueConstraintViolation(dbUpdate)
            => StatusCodes.Status409Conflict,
        ControllerUnavailableException => StatusCodes.Status503ServiceUnavailable,
        _ => UnexpectedFailure,
    };
}
