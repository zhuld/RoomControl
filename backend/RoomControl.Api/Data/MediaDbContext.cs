using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using RoomControl.Api.Models;

namespace RoomControl.Api.Data;

public sealed class MediaDbContext(DbContextOptions<MediaDbContext> options) : DbContext(options)
{
    public DbSet<CameraRecording> CameraRecordings => Set<CameraRecording>();
    public DbSet<CameraRecordingSegment> CameraRecordingSegments => Set<CameraRecordingSegment>();
    public DbSet<TrashedRecordingSegment> TrashedRecordingSegments => Set<TrashedRecordingSegment>();
    public DbSet<MediaSettings> MediaSettings => Set<MediaSettings>();
    public DbSet<MediaStorageMigration> Migrations => Set<MediaStorageMigration>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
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

public sealed class MediaSettings
{
    public static readonly Guid SingletonId = SiteSettings.SingletonId;
    public Guid Id { get; set; } = SingletonId;
    public int RecordingTrashRetentionDays { get; set; } = SiteSettings.DefaultRecordingTrashRetentionDays;
}

public sealed class MediaStorageMigration
{
    public string Id { get; set; } = string.Empty;
    public DateTimeOffset CompletedAtUtc { get; set; }
    public int RecordingCount { get; set; }
    public int SegmentCount { get; set; }
    public int TrashedSegmentCount { get; set; }
}
