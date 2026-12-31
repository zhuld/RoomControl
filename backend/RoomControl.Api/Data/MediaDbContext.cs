using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using RoomControl.Api.Models;

namespace RoomControl.Api.Data;

/// <summary>媒体库上下文：保存录像、回收站、媒体设置与迁移标记，可由独立媒体宿主或 API 进程共用。</summary>
public sealed class MediaDbContext(DbContextOptions<MediaDbContext> options) : DbContext(options)
{
    /// <summary>摄像头录像会话。</summary>
    public DbSet<CameraRecording> CameraRecordings => Set<CameraRecording>();
    /// <summary>录像会话切分出的文件分段。</summary>
    public DbSet<CameraRecordingSegment> CameraRecordingSegments => Set<CameraRecordingSegment>();
    /// <summary>已移入回收站的录像分段快照。</summary>
    public DbSet<TrashedRecordingSegment> TrashedRecordingSegments => Set<TrashedRecordingSegment>();
    /// <summary>媒体服务单例设置。</summary>
    public DbSet<MediaSettings> MediaSettings => Set<MediaSettings>();
    /// <summary>媒体存储迁移完成标记。</summary>
    public DbSet<MediaStorageMigration> Migrations => Set<MediaStorageMigration>();

    /// <summary>配置媒体库实体关系、索引、列宽上限与 SQLite 类型映射。</summary>
    /// <param name="modelBuilder">EF Core 模型构建器。</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // 与核心库保持一致，DateTimeOffset 统一以 UTC ticks 存储。
        var utcTicksConverter = new ValueConverter<DateTimeOffset, long>(
            value => value.UtcDateTime.Ticks,
            ticks => new DateTimeOffset(ticks, TimeSpan.Zero));
        foreach (var property in modelBuilder.Model.GetEntityTypes()
                     .SelectMany(entity => entity.GetProperties())
                     .Where(property =>
                         property.ClrType == typeof(DateTimeOffset) ||
                         property.ClrType == typeof(DateTimeOffset?)))
        {
            property.SetValueConverter(utcTicksConverter);
        }

        // 媒体库不包含教室表，忽略指向核心库实体 Room 的导航属性。
        modelBuilder.Entity<CameraRecording>().Ignore(recording => recording.Room);
        modelBuilder.Entity<CameraRecording>()
            .HasIndex(recording => new { recording.RoomId, recording.Status });
        modelBuilder.Entity<CameraRecording>()
            .Property(recording => recording.Actor).HasMaxLength(Limits.MaxUsernameLength);
        modelBuilder.Entity<CameraRecording>()
            .Property(recording => recording.DirectoryName).HasMaxLength(128);
        modelBuilder.Entity<CameraRecording>()
            .Property(recording => recording.StorageRoot).HasMaxLength(2048);
        modelBuilder.Entity<CameraRecordingSegment>()
            .HasOne(segment => segment.Recording)
            .WithMany(recording => recording.Segments)
            .HasForeignKey(segment => segment.RecordingId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<CameraRecordingSegment>()
            .Property(segment => segment.FileName).HasMaxLength(255);
        modelBuilder.Entity<TrashedRecordingSegment>()
            .HasIndex(segment => segment.DeletedAtUtc);
        modelBuilder.Entity<MediaSettings>()
            .HasKey(settings => settings.Id);
        modelBuilder.Entity<MediaStorageMigration>()
            .HasKey(migration => migration.Id);
    }
}

/// <summary>媒体服务单例设置；主键固定为单例 ID，保证媒体库只有一行设置。</summary>
public sealed class MediaSettings
{
    /// <summary>单例记录固定主键，与核心库站点设置使用同一 ID。</summary>
    public static readonly Guid SingletonId = SiteSettings.SingletonId;
    /// <summary>设置记录主键，固定为 <see cref="SingletonId"/>。</summary>
    public Guid Id { get; set; } = SingletonId;
    /// <summary>录像回收站保留天数。</summary>
    public int RecordingTrashRetentionDays { get; set; } = SiteSettings.DefaultRecordingTrashRetentionDays;
}

/// <summary>一次核心库到媒体库数据迁移的完成标记与数量校验摘要。</summary>
public sealed class MediaStorageMigration
{
    /// <summary>迁移标识，用于阻止重复导入同一批数据。</summary>
    public string Id { get; set; } = string.Empty;
    /// <summary>迁移完成时间（UTC）。</summary>
    public DateTimeOffset CompletedAtUtc { get; set; }
    /// <summary>迁移的录像会话数量。</summary>
    public int RecordingCount { get; set; }
    /// <summary>迁移的录像分段数量。</summary>
    public int SegmentCount { get; set; }
    /// <summary>迁移的回收站分段数量。</summary>
    public int TrashedSegmentCount { get; set; }
}
