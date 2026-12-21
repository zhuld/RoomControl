using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace RoomControl.Tray
{
    internal sealed class StorageMigration
    {
        private readonly List<(string Source, string Destination)> _copies = new List<(string, string)>();
        private readonly List<string> _createdFiles = new List<string>();
        private string? _databaseBackup;
        private string? _installedDatabase;

        public static bool IsRequired(TraySettings before, TraySettings after) =>
            !SamePath(before.DataDir, after.DataDir) || !SamePath(RecordingRoot(before), RecordingRoot(after));

        public void Prepare(TraySettings before, TraySettings after)
        {
            var oldRecording = RecordingRoot(before);
            var newRecording = RecordingRoot(after);
            var dataChanged = !SamePath(before.DataDir, after.DataDir);
            var recordingChanged = !SamePath(oldRecording, newRecording);
            if (!dataChanged && !recordingChanged) return;

            if (!File.Exists(before.DatabasePath))
                throw new FileNotFoundException("原数据库不存在，无法迁移。", before.DatabasePath);
            if (dataChanged)
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                    if (File.Exists(after.DatabasePath + suffix))
                        throw new IOException("新数据目录中已存在数据库文件，无法覆盖：" + after.DatabasePath + suffix);
            if (dataChanged && (ContainsPath(before.DataDir, after.DataDir) || ContainsPath(after.DataDir, before.DataDir)))
                throw new IOException("新旧数据目录不能互相包含。");
            if (recordingChanged && (ContainsPath(oldRecording, newRecording) || ContainsPath(newRecording, oldRecording)))
                throw new IOException("新旧录像目录不能互相包含。");
            if (recordingChanged && (SamePath(oldRecording, before.DataDir) || ContainsPath(oldRecording, before.DataDir)
                || SamePath(oldRecording, after.DataDir) || ContainsPath(oldRecording, after.DataDir)
                || SamePath(newRecording, before.DataDir) || ContainsPath(newRecording, before.DataDir)
                || SamePath(newRecording, after.DataDir) || ContainsPath(newRecording, after.DataDir)))
                throw new IOException("录像目录不能与数据目录相同或包含数据目录。");

            if (dataChanged)
            {
                foreach (var name in new[] { "keys", "backups", "logs" })
                    AddDirectory(Path.Combine(before.DataDir, name), Path.Combine(after.DataDir, name));
                AddFileIfExists(Path.Combine(before.DataDir, "mediamtx.yml"), Path.Combine(after.DataDir, "mediamtx.yml"));
            }
            if (recordingChanged)
                AddDirectory(oldRecording, newRecording);

            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var copy in _copies)
            {
                if (!destinations.Add(Path.GetFullPath(copy.Destination)))
                    throw new IOException("多个源文件对应同一目标：" + copy.Destination);
                if (File.Exists(copy.Destination) || Directory.Exists(copy.Destination))
                    throw new IOException("目标文件已存在，无法覆盖：" + copy.Destination);
            }

            Directory.CreateDirectory(after.DataDir);
            var stagingDatabase = Path.Combine(after.DataDir, ".roomcontrol-migration-" + Guid.NewGuid().ToString("N") + ".db");
            _createdFiles.Add(stagingDatabase);
            using (var source = OpenDatabase(before.DatabasePath))
            using (var target = OpenDatabase(stagingDatabase, true))
            {
                source.BackupDatabase(target);
                using var checkpoint = source.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                using var reader = checkpoint.ExecuteReader();
                if (reader.Read() && reader.GetInt32(0) != 0)
                    throw new IOException("数据库仍被其他进程使用，无法迁移。");
            }

            if (recordingChanged || !SamePath(before.InstallDir, after.InstallDir))
                UpdateRecordingPaths(stagingDatabase, oldRecording, newRecording, before.LegacyRecordingRoot(),
                    !SamePath(before.InstallDir, after.InstallDir));

            foreach (var copy in _copies)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy.Destination)!);
                using var source = new FileStream(copy.Source, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var destination = new FileStream(copy.Destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                _createdFiles.Add(copy.Destination);
                source.CopyTo(destination);
            }

            if (dataChanged)
            {
                File.Move(stagingDatabase, after.DatabasePath);
                _createdFiles.Remove(stagingDatabase);
                _createdFiles.Add(after.DatabasePath);
            }
            else
            {
                _databaseBackup = Path.Combine(before.DataDir, ".roomcontrol-before-migration-" + Guid.NewGuid().ToString("N") + ".db");
                File.Replace(stagingDatabase, before.DatabasePath, _databaseBackup);
                _createdFiles.Remove(stagingDatabase);
                _installedDatabase = before.DatabasePath;
            }
        }

        public void Rollback()
        {
            if (_databaseBackup != null && _installedDatabase != null)
            {
                File.Replace(_databaseBackup, _installedDatabase, null);
                _databaseBackup = null;
            }
            foreach (var file in _createdFiles)
                if (File.Exists(file)) File.Delete(file);
        }

        public void Complete(TraySettings before, TraySettings after)
        {
            if (_databaseBackup != null) File.Delete(_databaseBackup);
            foreach (var copy in _copies)
                File.Delete(copy.Source);
            if (!SamePath(before.DataDir, after.DataDir))
            {
                File.Delete(before.DatabasePath);
                foreach (var suffix in new[] { "-wal", "-shm" })
                    if (File.Exists(before.DatabasePath + suffix)) File.Delete(before.DatabasePath + suffix);
            }
        }

        private void AddDirectory(string source, string destination)
        {
            if (!Directory.Exists(source)) return;
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不能迁移链接目录：" + source);
            foreach (var file in Directory.GetFiles(source))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("不能迁移链接文件：" + file);
                _copies.Add((file, Path.Combine(destination, Path.GetFileName(file))));
            }
            foreach (var directory in Directory.GetDirectories(source))
                AddDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        private void AddFileIfExists(string source, string destination)
        {
            if (File.Exists(source)) _copies.Add((source, destination));
        }

        private static SqliteConnection OpenDatabase(string path, bool create = false)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            connection.Open();
            return connection;
        }

        private static void UpdateRecordingPaths(string database, string oldRoot, string newRoot, string legacyRoot, bool installChanged)
        {
            using var connection = OpenDatabase(database);
            using var transaction = connection.BeginTransaction();
            foreach (var table in new[] { "CameraRecordings", "TrashedRecordingSegments" })
            {
                using var exists = connection.CreateCommand();
                exists.Transaction = transaction;
                exists.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
                exists.Parameters.AddWithValue("$name", table);
                if ((long)exists.ExecuteScalar()! == 0) continue;
                using var query = connection.CreateCommand();
                query.Transaction = transaction;
                query.CommandText = "SELECT rowid, StorageRoot FROM \"" + table + "\"";
                var updates = new List<(long Id, string Root)>();
                using (var reader = query.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var isLegacy = reader.IsDBNull(1);
                        var root = isLegacy ? legacyRoot : reader.GetString(1);
                        if (SamePath(root, oldRoot) || ContainsPath(oldRoot, root))
                            updates.Add((reader.GetInt64(0), Path.GetFullPath(Path.Combine(newRoot, Path.GetRelativePath(oldRoot, root)))));
                        else if (isLegacy && installChanged)
                            updates.Add((reader.GetInt64(0), root));
                    }
                }
                foreach (var update in updates)
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "UPDATE \"" + table + "\" SET StorageRoot = $root WHERE rowid = $id";
                    command.Parameters.AddWithValue("$root", update.Root);
                    command.Parameters.AddWithValue("$id", update.Id);
                    command.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }

        private static string RecordingRoot(TraySettings settings) => settings.EffectiveRecordingRoot();

        private static bool SamePath(string first, string second) =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

        private static bool ContainsPath(string parent, string child)
        {
            var relative = Path.GetRelativePath(parent, child);
            return relative != "." && relative != ".." && !Path.IsPathRooted(relative)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }
}
