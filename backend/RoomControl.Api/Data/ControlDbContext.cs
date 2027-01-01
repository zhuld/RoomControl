using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Models;

namespace RoomControl.Api.Data;

/// <summary>定义 RoomControl 的 EF Core 数据集、关系、索引和数据库类型映射。</summary>
public sealed class ControlDbContext(
    /// <summary>EF Core 上下文选项。</summary>
    DbContextOptions<ControlDbContext> options) : DbContext(options)
{
    /// <summary>教室及其摄像头配置。</summary>
    public DbSet<Room> Rooms => Set<Room>();
    /// <summary>教室接入的网络摄像头。</summary>
    public DbSet<RoomCamera> RoomCameras => Set<RoomCamera>();
    /// <summary>中控设备及其网络连接配置。</summary>
    public DbSet<Controller> Controllers => Set<Controller>();
    /// <summary>中控下的控制点 Join 映射。</summary>
    public DbSet<JoinMapping> JoinMappings => Set<JoinMapping>();
    /// <summary>各中控最近一次上报的 Join 状态快照。</summary>
    public DbSet<JoinSnapshot> JoinSnapshots => Set<JoinSnapshot>();
    /// <summary>定时控制任务。</summary>
    public DbSet<ControlSchedule> Schedules => Set<ControlSchedule>();
    /// <summary>定时任务的执行历史。</summary>
    public DbSet<ScheduleExecution> ScheduleExecutions => Set<ScheduleExecution>();
    /// <summary>手动任务定义。</summary>
    public DbSet<ManualTask> ManualTasks => Set<ManualTask>();
    /// <summary>手动任务覆盖的教室与控制点目标。</summary>
    public DbSet<ManualTaskTarget> ManualTaskTargets => Set<ManualTaskTarget>();
    /// <summary>手动任务的执行汇总记录。</summary>
    public DbSet<ManualTaskExecution> ManualTaskExecutions => Set<ManualTaskExecution>();
    /// <summary>站点单例设置。</summary>
    public DbSet<SiteSettings> SiteSettings => Set<SiteSettings>();
    /// <summary>站点楼栋。</summary>
    public DbSet<Building> Buildings => Set<Building>();
    /// <summary>楼栋下的楼层。</summary>
    public DbSet<Floor> Floors => Set<Floor>();
    /// <summary>登录账号、密码哈希与角色。</summary>
    public DbSet<User> Users => Set<User>();
    /// <summary>按用户名持久化的登录失败与锁定记录。</summary>
    public DbSet<LoginAttempt> LoginAttempts => Set<LoginAttempt>();
    /// <summary>操作审计日志。</summary>
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    /// <summary>摄像头录像会话。</summary>
    public DbSet<CameraRecording> CameraRecordings => Set<CameraRecording>();
    /// <summary>录像会话切分出的文件分段。</summary>
    public DbSet<CameraRecordingSegment> CameraRecordingSegments => Set<CameraRecordingSegment>();
    /// <summary>已移入回收站的录像分段快照。</summary>
    public DbSet<TrashedRecordingSegment> TrashedRecordingSegments => Set<TrashedRecordingSegment>();

    /// <summary>保存更改前先递增带并发令牌实体的版本号。</summary>
    /// <param name="acceptAllChangesOnSuccess">保存成功后是否接受所有跟踪更改。</param>
    /// <returns>写入数据库的实体数量。</returns>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        BumpVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <summary>异步保存更改前先递增带并发令牌实体的版本号。</summary>
    /// <param name="acceptAllChangesOnSuccess">保存成功后是否接受所有跟踪更改。</param>
    /// <param name="cancellationToken">用于取消保存操作的令牌。</param>
    /// <returns>写入数据库的实体数量。</returns>
    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        BumpVersions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>为所有已修改的 Room、JoinMapping 与 ManualTask 递增乐观并发版本；须在保存前调用。</summary>
    private void BumpVersions()
    {
        foreach (var entry in ChangeTracker.Entries<Room>()
                     .Where(entry => entry.State == EntityState.Modified))
        {
            entry.Entity.Version++;
        }

        foreach (var entry in ChangeTracker.Entries<JoinMapping>()
                     .Where(entry => entry.State == EntityState.Modified))
        {
            entry.Entity.Version++;
        }

        foreach (var entry in ChangeTracker.Entries<ManualTask>()
                     .Where(entry => entry.State == EntityState.Modified))
        {
            entry.Entity.Version++;
        }
    }

    /// <summary>配置实体关系、唯一索引、并发令牌、列宽上限与 SQLite 类型映射。</summary>
    /// <param name="modelBuilder">EF Core 模型构建器。</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // SQLite 不原生支持 DateTimeOffset；统一转换为 UTC ticks 存储。
        UtcTicksValueConverter.Apply(modelBuilder);

        // 删除教室时级联删除中控；删除映射时任务脱离映射但执行记录继续保留。
        modelBuilder.Entity<Room>()
            .HasOne(room => room.Controller)
            .WithOne(controller => controller.Room)
            .HasForeignKey<Controller>(controller => controller.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        // 删除教室时级联删除其全部摄像头；同一教室内摄像头名称唯一。
        modelBuilder.Entity<RoomCamera>()
            .HasOne(camera => camera.Room)
            .WithMany(room => room.Cameras)
            .HasForeignKey(camera => camera.RoomId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<RoomCamera>()
            .HasIndex(camera => new { camera.RoomId, camera.Name })
            .IsUnique();
        modelBuilder.Entity<RoomCamera>()
            .HasIndex(camera => new { camera.RoomId, camera.SortOrder });
        modelBuilder.Entity<RoomCamera>().Property(camera => camera.Name).HasMaxLength(Limits.MaxNameLength);
        modelBuilder.Entity<RoomCamera>().Property(camera => camera.Host).HasMaxLength(Limits.MaxHostLength);
        modelBuilder.Entity<RoomCamera>().Property(camera => camera.Username).HasMaxLength(Limits.MaxCameraUsernameLength);
        modelBuilder.Entity<RoomCamera>().Property(camera => camera.Password).HasMaxLength(Limits.MaxCameraPasswordCipherLength);
        modelBuilder.Entity<RoomCamera>().Property(camera => camera.RtspUrl).HasMaxLength(Limits.MaxCameraRtspUrlLength);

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

        // 同一中控下同类型、同发送 Join 号的控制点只能存在一个。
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

        // 每个中控、每种 Join 类型和 Join 号只保留一条最新状态快照。
        modelBuilder.Entity<JoinSnapshot>()
            .HasKey(snapshot => new { snapshot.ControllerId, snapshot.Kind, snapshot.JoinNumber });

        // 调度查询索引与执行记录唯一索引：同一任务目标同一计划时刻只允许一条执行记录。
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
