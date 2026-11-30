using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证唯一约束冲突识别，确保并发写入返回 409 而不是 500。</summary>
public sealed class DatabaseErrorClassifierTests
{
    [Fact]
    public void UniqueConstraintViolationsAreRecognized()
    {
        var uniqueIndex = new DbUpdateException(
            "duplicate",
            new SqliteException("UNIQUE constraint failed: Rooms.Building, Rooms.Floor, Rooms.Name", 19, 2067));
        Assert.True(DatabaseErrorClassifier.IsUniqueConstraintViolation(uniqueIndex));

        var primaryKey = new DbUpdateException(
            "duplicate key",
            new SqliteException("UNIQUE constraint failed: ScheduleExecutions.Id", 19, 1555));
        Assert.True(DatabaseErrorClassifier.IsUniqueConstraintViolation(primaryKey));
    }

    [Fact]
    public void OtherDatabaseFailuresAreNotReportedAsConflicts()
    {
        var foreignKey = new DbUpdateException(
            "foreign key",
            new SqliteException("FOREIGN KEY constraint failed", 19, 787));
        Assert.False(DatabaseErrorClassifier.IsUniqueConstraintViolation(foreignKey));

        var unexpected = new DbUpdateException("boom", new InvalidOperationException("boom"));
        Assert.False(DatabaseErrorClassifier.IsUniqueConstraintViolation(unexpected));
    }

    [Fact]
    public void BusinessConflictsMapTo409ResultCode()
    {
        Assert.Equal(StatusCodes.Status409Conflict, AuditLogResults.FromException(new ConflictException("冲突")));

        var duplicate = new DbUpdateException(
            "duplicate",
            new SqliteException("UNIQUE constraint failed: ManualTasks.Name", 19, 2067));
        Assert.Equal(StatusCodes.Status409Conflict, AuditLogResults.FromException(duplicate));
    }
}
