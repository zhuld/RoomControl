using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace RoomControl.Tray
{
    /// <summary>表示Storage Migration相关的数据和职责。</summary>
    internal sealed class StorageMigration
    {
        private readonly List<(string Source, string Destination)> _copies = new List<(string, string)>();
        /// <summary>保存所属实例的created Files状态。</summary>
        private readonly List<string> _createdFiles = new List<string>();
        /// <summary>保存所属实例的database Backup状态。</summary>
        private string? _databaseBackup;
        /// <summary>保存所属实例的installed Database状态。</summary>
        private string? _installedDatabase;
        /// <summary>保存媒体数据库迁移前备份路径。</summary>
        private string? _mediaDatabaseBackup;
        /// <summary>保存已替换的媒体数据库路径。</summary>
        private string? _installedMediaDatabase;

        /// <summary>判断是否满足Is Required条件。</summary>
        public static bool IsRequired(TraySettings before, TraySettings after) =>
            !SamePath(before.DataDir, after.DataDir) || !SamePath(RecordingRoot(before), RecordingRoot(after));

        /// <summary>准备迁移所需的源目录、目标目录和数据库状态。</summary>
        public void Prepare(TraySettings before, TraySettings after)
        {
            // oldRecording：保存old Recording值。
            var oldRecording = RecordingRoot(before);
            // newRecording：保存new Recording值。
            var newRecording = RecordingRoot(after);
            // dataChanged：本次迁移是否写入了数据。
            var dataChanged = !SamePath(before.DataDir, after.DataDir);
            // recordingChanged：保存recording Changed值。
            var recordingChanged = !SamePath(oldRecording, newRecording);
            if (!dataChanged && !recordingChanged) return;

            if (!File.Exists(before.DatabasePath))
                throw new FileNotFoundException("原数据库不存在，无法迁移。", before.DatabasePath);
            if (dataChanged)
                // suffix：当前循环迭代出的元素。
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    if (File.Exists(after.DatabasePath + suffix))
                        throw new IOException("新数据目录中已存在数据库文件，无法覆盖：" + after.DatabasePath + suffix);
                    if (File.Exists(after.MediaDatabasePath + suffix))
                        throw new IOException("新数据目录中已存在媒体数据库文件，无法覆盖：" + after.MediaDatabasePath + suffix);
                }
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
                // name：当前循环迭代出的元素。
                foreach (var name in new[] { "keys", "backups", "logs" })
                    AddDirectory(Path.Combine(before.DataDir, name), Path.Combine(after.DataDir, name));
                AddFileIfExists(Path.Combine(before.DataDir, "mediamtx.yml"), Path.Combine(after.DataDir, "mediamtx.yml"));
            }
            if (recordingChanged)
                AddDirectory(oldRecording, newRecording);

            // destinations：保存destinations值。
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // copy：当前循环迭代出的元素。
            foreach (var copy in _copies)
            {
                if (!destinations.Add(Path.GetFullPath(copy.Destination)))
                    throw new IOException("多个源文件对应同一目标：" + copy.Destination);
                if (File.Exists(copy.Destination) || Directory.Exists(copy.Destination))
                    throw new IOException("目标文件已存在，无法覆盖：" + copy.Destination);
            }

            Directory.CreateDirectory(after.DataDir);
            // stagingDatabase：保存staging Database值。
            var stagingDatabase = Path.Combine(after.DataDir, ".roomcontrol-migration-" + Guid.NewGuid().ToString("N") + ".db");
            _createdFiles.Add(stagingDatabase);
            BackupDatabase(before.DatabasePath, stagingDatabase);

            if (recordingChanged || !SamePath(before.InstallDir, after.InstallDir))
                UpdateRecordingPaths(stagingDatabase, oldRecording, newRecording, before.LegacyRecordingRoot(),
                    !SamePath(before.InstallDir, after.InstallDir));

            // 媒体数据库与核心数据库分开存放，移动数据目录或录像目录时需要同步迁移。
            string? stagingMediaDatabase = null;
            if (File.Exists(before.MediaDatabasePath))
            {
                stagingMediaDatabase = Path.Combine(
                    after.DataDir, ".roomcontrol-media-migration-" + Guid.NewGuid().ToString("N") + ".db");
                _createdFiles.Add(stagingMediaDatabase);
                BackupDatabase(before.MediaDatabasePath, stagingMediaDatabase);
                if (recordingChanged || !SamePath(before.InstallDir, after.InstallDir))
                    UpdateRecordingPaths(stagingMediaDatabase, oldRecording, newRecording, before.LegacyRecordingRoot(),
                        !SamePath(before.InstallDir, after.InstallDir));
            }

            // copy：当前循环迭代出的元素。
            foreach (var copy in _copies)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy.Destination)!);
                // source：保存source值。
                using var source = new FileStream(copy.Source, FileMode.Open, FileAccess.Read, FileShare.Read);
                // destination：保存destination值。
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

            if (stagingMediaDatabase != null)
            {
                if (dataChanged)
                {
                    File.Move(stagingMediaDatabase, after.MediaDatabasePath);
                    _createdFiles.Remove(stagingMediaDatabase);
                    _createdFiles.Add(after.MediaDatabasePath);
                }
                else
                {
                    _mediaDatabaseBackup = Path.Combine(
                        before.DataDir, ".roomcontrol-media-before-migration-" + Guid.NewGuid().ToString("N") + ".db");
                    File.Replace(stagingMediaDatabase, before.MediaDatabasePath, _mediaDatabaseBackup);
                    _createdFiles.Remove(stagingMediaDatabase);
                    _installedMediaDatabase = before.MediaDatabasePath;
                }
            }
        }

        /// <summary>回滚迁移阶段已进行的文件或数据库变更。</summary>
        public void Rollback()
        {
            if (_databaseBackup != null && _installedDatabase != null)
            {
                File.Replace(_databaseBackup, _installedDatabase, null);
                _databaseBackup = null;
            }
            if (_mediaDatabaseBackup != null && _installedMediaDatabase != null)
            {
                File.Replace(_mediaDatabaseBackup, _installedMediaDatabase, null);
                _mediaDatabaseBackup = null;
            }
            // file：当前循环迭代出的元素。
            foreach (var file in _createdFiles)
                if (File.Exists(file)) File.Delete(file);
        }

        /// <summary>完成迁移并清理临时状态。</summary>
        public void Complete(TraySettings before, TraySettings after)
        {
            if (_databaseBackup != null) File.Delete(_databaseBackup);
            if (_mediaDatabaseBackup != null) File.Delete(_mediaDatabaseBackup);
            // copy：当前循环迭代出的元素。
            foreach (var copy in _copies)
                File.Delete(copy.Source);
            if (!SamePath(before.DataDir, after.DataDir))
            {
                File.Delete(before.DatabasePath);
                // suffix：当前循环迭代出的元素。
                foreach (var suffix in new[] { "-wal", "-shm" })
                    if (File.Exists(before.DatabasePath + suffix)) File.Delete(before.DatabasePath + suffix);
                if (File.Exists(before.MediaDatabasePath))
                    File.Delete(before.MediaDatabasePath);
                foreach (var suffix in new[] { "-wal", "-shm" })
                    if (File.Exists(before.MediaDatabasePath + suffix)) File.Delete(before.MediaDatabasePath + suffix);
            }
        }

        /// <summary>执行添加Directory处理。</summary>
        private void AddDirectory(string source, string destination)
        {
            if (!Directory.Exists(source)) return;
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不能迁移链接目录：" + source);
            // file：当前循环迭代出的元素。
            foreach (var file in Directory.GetFiles(source))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("不能迁移链接文件：" + file);
                _copies.Add((file, Path.Combine(destination, Path.GetFileName(file))));
            }
            // directory：当前循环迭代出的元素。
            foreach (var directory in Directory.GetDirectories(source))
                AddDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        /// <summary>执行添加File If Exists处理。</summary>
        private void AddFileIfExists(string source, string destination)
        {
            if (File.Exists(source)) _copies.Add((source, destination));
        }

        /// <summary>将数据库一致性备份到目标文件。</summary>
        private static void BackupDatabase(string sourcePath, string destinationPath)
        {
            using var source = OpenDatabase(sourcePath);
            using var target = OpenDatabase(destinationPath, true);
            source.BackupDatabase(target);
            // checkpoint：保存checkpoint值。
            using var checkpoint = source.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            // reader：保存reader值。
            using var reader = checkpoint.ExecuteReader();
            if (reader.Read() && reader.GetInt32(0) != 0)
                throw new IOException("数据库仍被其他进程使用，无法迁移。");
        }

        /// <summary>打开Database。</summary>
        private static SqliteConnection OpenDatabase(string path, bool create = false)
        {
            // connection：新创建的 已建立或待关闭的连接。
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            connection.Open();
            // connection：已建立或待关闭的连接。
            return connection;
        }

        /// <summary>更新Recording Paths。</summary>
        private static void UpdateRecordingPaths(string database, string oldRoot, string newRoot, string legacyRoot, bool installChanged)
        {
            // connection：已建立或待关闭的连接。
            using var connection = OpenDatabase(database);
            // transaction：保存transaction值。
            using var transaction = connection.BeginTransaction();
            // table：当前循环迭代出的元素。
            foreach (var table in new[] { "CameraRecordings", "TrashedRecordingSegments" })
            {
                // exists：保存exists值。
                using var exists = connection.CreateCommand();
                exists.Transaction = transaction;
                exists.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
                exists.Parameters.AddWithValue("$name", table);
                if ((long)exists.ExecuteScalar()! == 0) continue;
                // query：组合后的查询或筛选条件。
                using var query = connection.CreateCommand();
                query.Transaction = transaction;
                query.CommandText = "SELECT rowid, StorageRoot FROM \"" + table + "\"";
                // updates：新创建的 待批量执行的数据库更新列表。
                var updates = new List<(long Id, string Root)>();
                using (var reader = query.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        // isLegacy：保存is Legacy值。
                        var isLegacy = reader.IsDBNull(1);
                        // root：目录或查找范围的根路径。
                        var root = isLegacy ? legacyRoot : reader.GetString(1);
                        if (SamePath(root, oldRoot) || ContainsPath(oldRoot, root))
                            updates.Add((reader.GetInt64(0), Path.GetFullPath(Path.Combine(newRoot, Path.GetRelativePath(oldRoot, root)))));
                        else if (isLegacy && installChanged)
                            updates.Add((reader.GetInt64(0), root));
                    }
                }
                // update：当前循环迭代出的元素。
                foreach (var update in updates)
                {
                    // command：待执行的命令或数据库命令。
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

        /// <summary>解析录像根目录的有效位置。</summary>
        private static string RecordingRoot(TraySettings settings) => settings.EffectiveRecordingRoot();

        /// <summary>判断两个路径在规范化后是否相同。</summary>
        private static bool SamePath(string first, string second) =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

        /// <summary>判断指定路径是否位于给定根目录内。</summary>
        private static bool ContainsPath(string parent, string child)
        {
            // relative：相对于迁移根目录的相对路径。
            var relative = Path.GetRelativePath(parent, child);
            return relative != "." && relative != ".." && !Path.IsPathRooted(relative)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }
}
