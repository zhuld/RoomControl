using Microsoft.Data.Sqlite;
using RoomControl.Tray;

namespace RoomControl.Api.Tests;

public sealed class StorageMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "roomcontrol-migration-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void MovesDatabaseKeysRecordingsAndUpdatesRecordedAndTrashedRoots()
    {
        var before = Settings("old-data", "old-recordings");
        var after = Settings("new-data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(Path.Combine(before.DataDir, "keys", "key.xml"), "key");
        Write(Path.Combine(before.DataDir, "mediamtx.yml"), "config");
        Write(Path.Combine(before.RecordingRoot!, "session", "video.mp4"), "video");
        var migration = new StorageMigration();

        migration.Prepare(before, after);

        Assert.True(File.Exists(before.DatabasePath));
        Assert.Equal("video", File.ReadAllText(Path.Combine(after.RecordingRoot!, "session", "video.mp4")));
        Assert.Equal("key", File.ReadAllText(Path.Combine(after.DataDir, "keys", "key.xml")));
        Assert.Equal(after.RecordingRoot, ReadRoot(after.DatabasePath, "CameraRecordings"));
        Assert.Equal(after.RecordingRoot, ReadRoot(after.DatabasePath, "TrashedRecordingSegments"));
        migration.Complete(before, after);
        Assert.False(File.Exists(before.DatabasePath));
        Assert.False(File.Exists(Path.Combine(before.RecordingRoot!, "session", "video.mp4")));
        Assert.Equal("config", File.ReadAllText(Path.Combine(after.DataDir, "mediamtx.yml")));
    }

    [Fact]
    public void RollbackRestoresDatabaseWhenOnlyRecordingDirectoryChanges()
    {
        var before = Settings("data", "old-recordings");
        var after = Settings("data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(Path.Combine(before.RecordingRoot!, "video.mp4"), "video");
        var migration = new StorageMigration();

        migration.Prepare(before, after);
        Assert.Equal(after.RecordingRoot, ReadRoot(before.DatabasePath, "CameraRecordings"));
        migration.Rollback();

        Assert.Equal(before.RecordingRoot, ReadRoot(before.DatabasePath, "CameraRecordings"));
        Assert.True(File.Exists(Path.Combine(before.RecordingRoot!, "video.mp4")));
        Assert.False(File.Exists(Path.Combine(after.RecordingRoot!, "video.mp4")));
    }

    [Fact]
    public void ExistingDestinationIsNotOverwritten()
    {
        var before = Settings("old-data", "old-recordings");
        var after = Settings("new-data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(Path.Combine(before.RecordingRoot!, "video.mp4"), "original");
        Write(Path.Combine(after.RecordingRoot!, "video.mp4"), "existing");
        var migration = new StorageMigration();

        Assert.Throws<IOException>(() => migration.Prepare(before, after));
        migration.Rollback();

        Assert.Equal("original", File.ReadAllText(Path.Combine(before.RecordingRoot!, "video.mp4")));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(after.RecordingRoot!, "video.mp4")));
        Assert.True(File.Exists(before.DatabasePath));
    }

    [Fact]
    public void DatabaseMigrationIncludesWalAndPreservesUnrelatedRecordingRoots()
    {
        var before = Settings("old-data", "recordings");
        var after = Settings("new-data", "recordings");
        var unrelated = Path.Combine(_root, "other-recordings");
        CreateDatabase(before, unrelated);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = before.DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; INSERT INTO CameraRecordings VALUES ($root);";
        command.Parameters.AddWithValue("$root", unrelated);
        command.ExecuteNonQuery();

        var migration = new StorageMigration();
        migration.Prepare(before, after);
        using (var result = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = after.DatabasePath,
            Pooling = false
        }.ToString()))
        {
            result.Open();
            using var query = result.CreateCommand();
            query.CommandText = "SELECT count(*) FROM CameraRecordings WHERE StorageRoot = $root";
            query.Parameters.AddWithValue("$root", unrelated);
            Assert.Equal(2L, query.ExecuteScalar());
        }
        migration.Rollback();
        Assert.True(File.Exists(before.DatabasePath));
        Assert.False(File.Exists(after.DatabasePath));
    }

    [Fact]
    public void RejectsExistingDatabaseSidecar()
    {
        var before = Settings("old-data", "recordings");
        var after = Settings("new-data", "recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(after.DatabasePath + "-wal", "existing");
        var migration = new StorageMigration();

        Assert.Throws<IOException>(() => migration.Prepare(before, after));
        migration.Rollback();
        Assert.Equal("existing", File.ReadAllText(after.DatabasePath + "-wal"));
    }

    private TraySettings Settings(string data, string recordings) => new()
    {
        InstallDir = _root,
        DataDir = Path.Combine(_root, data),
        RecordingRoot = Path.Combine(_root, recordings)
    };

    private static void CreateDatabase(TraySettings settings, string root)
    {
        Directory.CreateDirectory(settings.DataDir);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = settings.DatabasePath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE CameraRecordings (StorageRoot TEXT);
            CREATE TABLE TrashedRecordingSegments (StorageRoot TEXT);
            INSERT INTO CameraRecordings VALUES ($root);
            INSERT INTO TrashedRecordingSegments VALUES ($root);
            """;
        command.Parameters.AddWithValue("$root", root);
        command.ExecuteNonQuery();
    }

    private static string ReadRoot(string database, string table)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT StorageRoot FROM {table}";
        return (string)command.ExecuteScalar()!;
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
