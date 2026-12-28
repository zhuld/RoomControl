using Microsoft.Data.Sqlite;
using RoomControl.Tray;

namespace RoomControl.Api.Tests;

/// <summary>验证Storage Migration Tests相关行为及约束。</summary>
public sealed class StorageMigrationTests : IDisposable
{
    /// <summary>保存所属实例的root状态。</summary>
    private readonly string _root = Path.Combine(Path.GetTempPath(), "roomcontrol-migration-tests", Guid.NewGuid().ToString("N"));

    /// <summary>执行移动s Database Keys Recordings And Updates Recorded And Trashed Roots处理。</summary>
    [Fact]
    public void MovesDatabaseKeysRecordingsAndUpdatesRecordedAndTrashedRoots()
    {
        // before：保存before值。
        var before = Settings("old-data", "old-recordings");
        // after：保存after值。
        var after = Settings("new-data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(Path.Combine(before.DataDir, "keys", "key.xml"), "key");
        Write(Path.Combine(before.DataDir, "mediamtx.yml"), "config");
        Write(Path.Combine(before.RecordingRoot!, "session", "video.mp4"), "video");
        // migration：保存migration值。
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

    /// <summary>执行移动s Media Database And Updates Media Recording Roots处理。</summary>
    [Fact]
    public void MovesMediaDatabaseAndUpdatesMediaRecordingRoots()
    {
        var before = Settings("old-data", "old-recordings");
        var after = Settings("new-data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        CreateMediaDatabase(before, before.RecordingRoot!);
        var migration = new StorageMigration();

        migration.Prepare(before, after);

        Assert.True(File.Exists(after.MediaDatabasePath));
        Assert.Equal(after.RecordingRoot, ReadRoot(after.MediaDatabasePath, "CameraRecordings"));
        Assert.Equal(after.RecordingRoot, ReadRoot(after.MediaDatabasePath, "TrashedRecordingSegments"));
        migration.Rollback();
        Assert.True(File.Exists(before.MediaDatabasePath));
        Assert.False(File.Exists(after.MediaDatabasePath));

        migration = new StorageMigration();
        migration.Prepare(before, after);
        migration.Complete(before, after);
        Assert.True(File.Exists(after.MediaDatabasePath));
        Assert.False(File.Exists(before.MediaDatabasePath));
        Assert.Equal(after.RecordingRoot, ReadRoot(after.MediaDatabasePath, "CameraRecordings"));
    }

    /// <summary>执行回滚Restores Media Database When Only Recording Directory Changes处理。</summary>
    [Fact]
    public void RollbackRestoresMediaDatabaseWhenOnlyRecordingDirectoryChanges()
    {
        var before = Settings("data", "old-recordings");
        var after = Settings("data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        CreateMediaDatabase(before, before.RecordingRoot!);
        var migration = new StorageMigration();

        migration.Prepare(before, after);
        Assert.Equal(after.RecordingRoot, ReadRoot(before.MediaDatabasePath, "CameraRecordings"));
        migration.Rollback();

        Assert.Equal(before.RecordingRoot, ReadRoot(before.MediaDatabasePath, "CameraRecordings"));
    }

    /// <summary>回滚Restores Database When Only Recording Directory Changes。</summary>
    [Fact]
    public void RollbackRestoresDatabaseWhenOnlyRecordingDirectoryChanges()
    {
        // before：保存before值。
        var before = Settings("data", "old-recordings");
        // after：保存after值。
        var after = Settings("data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(Path.Combine(before.RecordingRoot!, "video.mp4"), "video");
        // migration：保存migration值。
        var migration = new StorageMigration();

        migration.Prepare(before, after);
        Assert.Equal(after.RecordingRoot, ReadRoot(before.DatabasePath, "CameraRecordings"));
        migration.Rollback();

        Assert.Equal(before.RecordingRoot, ReadRoot(before.DatabasePath, "CameraRecordings"));
        Assert.True(File.Exists(Path.Combine(before.RecordingRoot!, "video.mp4")));
        Assert.False(File.Exists(Path.Combine(after.RecordingRoot!, "video.mp4")));
    }

    /// <summary>执行Existing Destination Is Not Overwritten的具体处理。</summary>
    [Fact]
    public void ExistingDestinationIsNotOverwritten()
    {
        // before：保存before值。
        var before = Settings("old-data", "old-recordings");
        // after：保存after值。
        var after = Settings("new-data", "new-recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(Path.Combine(before.RecordingRoot!, "video.mp4"), "original");
        Write(Path.Combine(after.RecordingRoot!, "video.mp4"), "existing");
        // migration：保存migration值。
        var migration = new StorageMigration();

        Assert.Throws<IOException>(() => migration.Prepare(before, after));
        migration.Rollback();

        Assert.Equal("original", File.ReadAllText(Path.Combine(before.RecordingRoot!, "video.mp4")));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(after.RecordingRoot!, "video.mp4")));
        Assert.True(File.Exists(before.DatabasePath));
    }

    /// <summary>执行Database Migration Includes Wal And Preserves Unrelated Recording Roots的具体处理。</summary>
    [Fact]
    public void DatabaseMigrationIncludesWalAndPreservesUnrelatedRecordingRoots()
    {
        // before：保存before值。
        var before = Settings("old-data", "recordings");
        // after：保存after值。
        var after = Settings("new-data", "recordings");
        // unrelated：保存unrelated值。
        var unrelated = Path.Combine(_root, "other-recordings");
        CreateDatabase(before, unrelated);
        // connection：新创建的 已建立或待关闭的连接。
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = before.DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        // command：待执行的命令或数据库命令。
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; INSERT INTO CameraRecordings VALUES ($root);";
        command.Parameters.AddWithValue("$root", unrelated);
        command.ExecuteNonQuery();

        // migration：保存migration值。
        var migration = new StorageMigration();
        migration.Prepare(before, after);
        using (var result = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = after.DatabasePath,
            Pooling = false
        }.ToString()))
        {
            result.Open();
            // query：组合后的查询或筛选条件。
            using var query = result.CreateCommand();
            query.CommandText = "SELECT count(*) FROM CameraRecordings WHERE StorageRoot = $root";
            query.Parameters.AddWithValue("$root", unrelated);
            Assert.Equal(2L, query.ExecuteScalar());
        }
        migration.Rollback();
        Assert.True(File.Exists(before.DatabasePath));
        Assert.False(File.Exists(after.DatabasePath));
    }

    /// <summary>执行Rejects Existing Database Sidecar的具体处理。</summary>
    [Fact]
    public void RejectsExistingDatabaseSidecar()
    {
        // before：保存before值。
        var before = Settings("old-data", "recordings");
        // after：保存after值。
        var after = Settings("new-data", "recordings");
        CreateDatabase(before, before.RecordingRoot!);
        Write(after.DatabasePath + "-wal", "existing");
        // migration：保存migration值。
        var migration = new StorageMigration();

        Assert.Throws<IOException>(() => migration.Prepare(before, after));
        migration.Rollback();
        Assert.Equal("existing", File.ReadAllText(after.DatabasePath + "-wal"));
    }

    /// <summary>设置tings。</summary>
    private TraySettings Settings(string data, string recordings) => new()
    {
        InstallDir = _root,
        DataDir = Path.Combine(_root, data),
        RecordingRoot = Path.Combine(_root, recordings)
    };

    /// <summary>创建Database。</summary>
    private static void CreateDatabase(TraySettings settings, string root)
    {
        Directory.CreateDirectory(settings.DataDir);
        // db：新创建的 数据库上下文或当前数据库操作句柄。
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = settings.DatabasePath, Pooling = false }.ToString());
        db.Open();
        // command：待执行的命令或数据库命令。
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

    /// <summary>创建媒体数据库。</summary>
    private static void CreateMediaDatabase(TraySettings settings, string root)
    {
        Directory.CreateDirectory(settings.DataDir);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = settings.MediaDatabasePath, Pooling = false }.ToString());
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

    /// <summary>读取Root并返回结果。</summary>
    private static string ReadRoot(string database, string table)
    {
        // db：新创建的 数据库上下文或当前数据库操作句柄。
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        // command：待执行的命令或数据库命令。
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT StorageRoot FROM {table}";
        return (string)command.ExecuteScalar()!;
    }

    /// <summary>将Write写入目标。</summary>
    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>释放Dispose。</summary>
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
