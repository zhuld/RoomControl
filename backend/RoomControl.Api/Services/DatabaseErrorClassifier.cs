using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace RoomControl.Api.Services;

/// <summary>识别数据库更新失败是否由唯一约束冲突引起，供全局异常映射与测试复用。</summary>
public static class DatabaseErrorClassifier
{
    /// <summary>判断是否满足Is Unique Constraint Violation条件。</summary>
    public static bool IsUniqueConstraintViolation(DbUpdateException exception) =>
        exception.InnerException switch
        {
            // 19 = SQLITE_CONSTRAINT；1555 主键、2067 唯一索引。
            SqliteException { SqliteErrorCode: 19, SqliteExtendedErrorCode: 1555 or 2067 } => true,
            _ => false
        };
}
