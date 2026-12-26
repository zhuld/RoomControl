using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using RoomControl.Api.Models;

namespace RoomControl.Api.Data;

/// <summary>定义 RoomControl 的 EF Core 数据集、关系、索引和数据库类型映射。</summary>
public sealed class ControlDbContext(
    /// <summary>EF Core 上下文选项。</summary>
    DbContextOptions<ControlDbContext> options) : DbContext(options)
{
    /// <summary>获取或设置 EF Core 的Rooms实体集。</summary>
    public DbSet<Room> Rooms => Set<Room>();
    /// <summary>获取或设置 EF Core 的Controllers实体集。</summary>
    public DbSet<Controller> Controllers => Set<Controller>();
    /// <summary>获取或设置 EF Core 的JoinMappings实体集。</summary>
    public DbSet<JoinMapping> JoinMappings => Set<JoinMapping>();
    /// <summary>获取或设置 EF Core 的JoinSnapshots实体集。</summary>
    public DbSet<JoinSnapshot> JoinSnapshots => Set<JoinSnapshot>();
    /// <summary>获取或设置 EF Core 的Schedules实体集。</summary>
    public DbSet<ControlSchedule> Schedules => Set<ControlSchedule>();
    /// <summary>获取或设置 EF Core 的ScheduleExecutions实体集。</summary>
    public DbSet<ScheduleExecution> ScheduleExecutions => Set<ScheduleExecution>();
    /// <summary>获取或设置 EF Core 的ManualTasks实体集。</summary>
    public DbSet<ManualTask> ManualTasks => Set<ManualTask>();
    /// <summary>获取或设置 EF Core 的ManualTaskTargets实体集。</summary>
    public DbSet<ManualTaskTarget> ManualTaskTargets => Set<ManualTaskTarget>();
    /// <summary>获取或设置 EF Core 的ManualTaskExecutions实体集。</summary>
    public DbSet<ManualTaskExecution> ManualTaskExecutions => Set<ManualTaskExecution>();
    /// <summary>获取或设置 EF Core 的SiteSettings实体集。</summary>
    public DbSet<SiteSettings> SiteSettings => Set<SiteSettings>();
    /// <summary>获取或设置 EF Core 的Buildings实体集。</summary>
    public DbSet<Building> Buildings => Set<Building>();
    /// <summary>获取或设置 EF Core 的Floors实体集。</summary>
    public DbSet<Floor> Floors => Set<Floor>();
    /// <summary>获取或设置 EF Core 的Users实体集。</summary>
    public DbSet<User> Users => Set<User>();
    /// <summary>获取或设置 EF Core 的LoginAttempts实体集。</summary>
    public DbSet<LoginAttempt> LoginAttempts => Set<LoginAttempt>();
    /// <summary>获取或设置 EF Core 的AuditLogs实体集。</summary>
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    /// <summary>获取或设置 EF Core 的CameraRecordings实体集。</summary>
    public DbSet<CameraRecording> CameraRecordings => Set<CameraRecording>();
    /// <summary>获取或设置 EF Core 的CameraRecordingSegments实体集。</summary>
    public DbSet<CameraRecordingSegment> CameraRecordingSegments => Set<CameraRecordingSegment>();
    /// <summary>获取或设置 EF Core 的TrashedRecordingSegments实体集。</summary>
    public DbSet<TrashedRecordingSegment> TrashedRecordingSegments => Set<TrashedRecordingSegment>();

    /// <summary>保存Changes。</summary>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        BumpVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <summary>保存Changes。</summary>
    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        // cancellationToken：用于取消异步操作的取消令牌。
        CancellationToken cancellationToken = default)
    {
        BumpVersions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>递增Versions。</summary>
    private void BumpVersions()
    {
        // entry：当前循环迭代出的元素。
        foreach (var entry in ChangeTracker.Entries<Room>()
                     .Where(entry => entry.State == EntityState.Modified))
        {
            entry.Entity.Version++;
        }

        // entry：当前循环迭代出的元素。
        foreach (var entry in ChangeTracker.Entries<JoinMapping>()
                     .Where(entry => entry.State == EntityState.Modified))
        {
            entry.Entity.Version++;
        }

        // entry：当前循环迭代出的元素。
        foreach (var entry in ChangeTracker.Entries<ManualTask>()
                     .Where(entry => entry.State == EntityState.Modified))
        {
            entry.Entity.Version++;
        }
    }

    /// <summary>处理On Model Creating事件并执行相应副作用。</summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // SQLite 不原生支持 DateTimeOffset；以 UTC ticks 存储可保持精度和时区语义。
        var utcTicksConverter = new ValueConverter<DateTimeOffset, long>(
            value => value.UtcDateTime.Ticks,
            ticks => new DateTimeOffset(ticks, TimeSpan.Zero));
        // property：当前循环迭代出的元素。
        foreach (var property in modelBuilder.Model.GetEntityTypes()
                     .SelectMany(entity => entity.GetProperties())
                     .Where(property =>
                         property.ClrType == typeof(DateTimeOffset) ||
                         property.ClrType == typeof(DateTimeOffset?)))
        {
            property.SetValueConverter(utcTicksConverter);
        }

        // 删除教室时级联删除中控；删除映射时任务脱离映射但执行记录继续保留。
        modelBuilder.Entity<Room>()
            .HasOne(room => room.Controller)
            .WithOne(controller => controller.Room)
            .HasForeignKey<Controller>(controller => controller.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Floor>()
            .HasOne(floor => floor.Building)
            .WithMany(building => building.Floors)
            .HasForeignKey(floor => floor.BuildingId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Building>().HasIndex(building => building.Name).IsUnique();
        modelBuilder.Entity<Floor>().HasIndex(floor => new { floor.BuildingId, floor.Name }).IsUnique();
        modelBuilder.Entity<User>().HasIndex(user => user.Username).IsUnique();
        modelBuilder.Entity<User>().Property(user => user.SecurityStamp).HasMaxLength(64);
        modelBuilder.Entity<LoginAttempt>().HasKey(attempt => attempt.Username);
        modelBuilder.Entity<LoginAttempt>().Property(attempt => attempt.Username)
            .HasMaxLength(Limits.MaxUsernameLength);
        // 名称唯一性除服务层预检外，再由唯一索引兜底并发写入。
        modelBuilder.Entity<Room>()
            .HasIndex(room => new { room.Building, room.Floor, room.Name })
            .IsUnique();
        // SQLite 没有 rowversion；应用层递增 Version，并把它作为更新条件防止最后写入覆盖他人修改。
        modelBuilder.Entity<Room>().Property(room => room.Version).IsConcurrencyToken();
        modelBuilder.Entity<JoinMapping>().Property(join => join.Version).IsConcurrencyToken();
        modelBuilder.Entity<ManualTask>().Property(task => task.Version).IsConcurrencyToken();
        modelBuilder.Entity<ManualTask>().HasIndex(task => task.Name).IsUnique();
        modelBuilder.Entity<AuditLog>().HasIndex(log => new { log.Category, log.OccurredAtUtc });
        // 保留策略与日期区间查询按时间过滤，单独索引避免扫全表。
        modelBuilder.Entity<AuditLog>().HasIndex(log => log.OccurredAtUtc);
        modelBuilder.Entity<CameraRecording>()
            .HasOne(recording => recording.Room)
            .WithMany()
            .HasForeignKey(recording => recording.RoomId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<CameraRecording>()
            .HasIndex(recording => new { recording.RoomId, recording.Status });
        modelBuilder.Entity<CameraRecordingSegment>()
            .HasOne(segment => segment.Recording)
            .WithMany(recording => recording.Segments)
            .HasForeignKey(segment => segment.RecordingId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<CameraRecording>().Property(recording => recording.Actor).HasMaxLength(Limits.MaxUsernameLength);
        modelBuilder.Entity<CameraRecording>().Property(recording => recording.DirectoryName).HasMaxLength(128);
        modelBuilder.Entity<CameraRecording>().Property(recording => recording.StorageRoot).HasMaxLength(2048);
        modelBuilder.Entity<CameraRecordingSegment>().Property(segment => segment.FileName).HasMaxLength(255);
        modelBuilder.Entity<TrashedRecordingSegment>().HasIndex(segment => segment.DeletedAtUtc);

        modelBuilder.Entity<JoinMapping>()
            .HasIndex(join => new { join.ControllerId, join.Kind, join.SendJoinNumber })
            .IsUnique();

        modelBuilder.Entity<ControlSchedule>()
            .HasOne(schedule => schedule.JoinMapping)
            .WithMany()
            .HasForeignKey(schedule => schedule.JoinMappingId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<ScheduleExecution>()
            .HasOne(execution => execution.Schedule)
            .WithMany()
            .HasForeignKey(execution => execution.ScheduleId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<ManualTask>()
            .HasMany(task => task.Targets)
            .WithOne(target => target.ManualTask)
            .HasForeignKey(target => target.ManualTaskId)
            .OnDelete(DeleteBehavior.Cascade);

        // 控制点被删除时目标保留快照但无法执行；接口会在删除前清理引用它的目标。
        modelBuilder.Entity<ManualTaskTarget>()
            .HasOne(target => target.JoinMapping)
            .WithMany()
            .HasForeignKey(target => target.JoinMappingId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<ManualTaskExecution>()
            .HasOne(execution => execution.ManualTask)
            .WithMany()
            .HasForeignKey(execution => execution.ManualTaskId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<JoinSnapshot>()
            .HasKey(snapshot => new { snapshot.ControllerId, snapshot.Kind, snapshot.JoinNumber });

        // 唯一约束防止并发创建重复名称、Join 发送点或同一任务时刻的执行记录。
        modelBuilder.Entity<ControlSchedule>()
            .HasIndex(schedule => new { schedule.Enabled, schedule.NextRunAtUtc });

        modelBuilder.Entity<ScheduleExecution>()
            .HasIndex(execution => new { execution.ScheduleId, execution.ScheduledAtUtc })
            .IsUnique();

        modelBuilder.Entity<ManualTaskTarget>()
            .HasIndex(target => target.ManualTaskId);
        modelBuilder.Entity<ManualTaskTarget>()
            .HasIndex(target => target.JoinMappingId);
        modelBuilder.Entity<ManualTaskExecution>()
            .HasIndex(execution => new { execution.ManualTaskId, execution.StartedAtUtc });

        modelBuilder.Entity<Room>().Property(room => room.Name).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<Room>().Property(room => room.Building).HasMaxLength(Limits.MaxLocationNameLength);
        modelBuilder.Entity<Room>().Property(room => room.Floor).HasMaxLength(Limits.MaxLocationNameLength);
        modelBuilder.Entity<Room>().Property(room => room.CameraHost).HasMaxLength(Limits.MaxHostLength);
        modelBuilder.Entity<Room>().Property(room => room.CameraUsername).HasMaxLength(Limits.MaxCameraUsernameLength);
        modelBuilder.Entity<Room>().Property(room => room.CameraPassword).HasMaxLength(Limits.MaxCameraPasswordCipherLength);
        modelBuilder.Entity<Room>().Property(room => room.CameraRtspUrl).HasMaxLength(Limits.MaxCameraRtspUrlLength);
        modelBuilder.Entity<Building>().Property(building => building.Name).HasMaxLength(Limits.MaxLocationNameLength);
        modelBuilder.Entity<Floor>().Property(floor => floor.Name).HasMaxLength(Limits.MaxLocationNameLength);
        modelBuilder.Entity<SiteSettings>().Property(settings => settings.DisplayName).HasMaxLength(Limits.MaxDisplayNameLength);
        modelBuilder.Entity<SiteSettings>().Property(settings => settings.Subtitle).HasMaxLength(Limits.MaxSubtitleLength);
        modelBuilder.Entity<SiteSettings>().Property(settings => settings.LogoDataUrl).HasMaxLength(Limits.MaxLogoLength);
        modelBuilder.Entity<SiteSettings>().Property(settings => settings.RecordingRoot).HasMaxLength(2048);
        modelBuilder.Entity<Controller>().Property(controller => controller.Name).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<Controller>().Property(controller => controller.Host).HasMaxLength(Limits.MaxHostLength);
        modelBuilder.Entity<JoinMapping>().Property(join => join.Name).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<JoinMapping>()
            .Property(join => join.SendJoinNumber)
            .HasColumnName("JoinNumber");
        modelBuilder.Entity<JoinMapping>().Property(join => join.StateJoinNumber).HasDefaultValue(1);
        modelBuilder.Entity<ControlSchedule>().Property(schedule => schedule.Name).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<ScheduleExecution>().Property(execution => execution.Error).HasMaxLength(2000);
        modelBuilder.Entity<ManualTask>().Property(task => task.Name).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<ManualTask>().Property(task => task.JoinName).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<ManualTaskTarget>().Property(target => target.RoomName).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<ManualTaskTarget>().Property(target => target.JoinName).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<ManualTaskExecution>().Property(execution => execution.Status).HasMaxLength(16);
        modelBuilder.Entity<ManualTaskExecution>().Property(execution => execution.Error).HasMaxLength(2000);
        modelBuilder.Entity<AuditLog>().Property(log => log.Category).HasMaxLength(AuditLog.CategoryMaxLength);
        modelBuilder.Entity<AuditLog>().Property(log => log.Action).HasMaxLength(AuditLog.ActionMaxLength);
        // 对象名称包含楼栋、楼层、教室与多个控制点名称，需为长名称留出空间。
        modelBuilder.Entity<AuditLog>().Property(log => log.Target).HasMaxLength(AuditLog.TargetMaxLength);
        modelBuilder.Entity<AuditLog>().Property(log => log.Actor).HasMaxLength(AuditLog.ActorMaxLength);
    }
}
