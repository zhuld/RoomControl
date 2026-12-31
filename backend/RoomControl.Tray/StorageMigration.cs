using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace RoomControl.Tray
{
    /// <summary>在修改数据目录或录像目录前执行文件复制、数据库迁移和路径重写，并支持失败回滚与完成清理。</summary>
    /// <remarks>调用前必须先停止平台；流程分为 <see cref="Prepare"/>（校验并写入目标）、<see cref="Rollback"/>（恢复或删除已写入内容）和 <see cref="Complete"/>（清理迁移前旧文件）。迁移期间不会覆盖任何已存在的目标文件。</remarks>
    internal sealed class StorageMigration
    {
        /// <summary>待迁移的文件对（源路径, 目标路径），仅在 <see cref="Complete"/> 成功后删除源文件。</summary>
        private readonly List<(string Source, string Destination)> _copies = new List<(string, string)>();
        /// <summary>本次迁移新建的文件，回滚时逐一删除。</summary>
        private readonly List<string> _createdFiles = new List<string>();
        /// <summary>同目录内改写数据库时 <see cref="File.Replace"/> 生成的旧库备份，回滚时用于还原、完成时删除。</summary>
        private string? _databaseBackup;
        /// <summary>被同目录替换的核心数据库路径。</summary>
        private string? _installedDatabase;
        /// <summary>媒体数据库迁移前备份路径。</summary>
        private string? _mediaDatabaseBackup;
        /// <summary>已被替换的媒体数据库路径。</summary>
        private string? _installedMediaDatabase;

        /// <summary>判断新旧配置是否涉及数据目录或有效录像目录变化，从而需要执行存储迁移。</summary>
        /// <param name="before">修改前配置。</param>
        /// <param name="after">修改后配置。</param>
        public static bool IsRequired(TraySettings before, TraySettings after) =>
            !SamePath(before.DataDir, after.DataDir) || !SamePath(RecordingRoot(before), RecordingRoot(after));

        /// <summary>校验迁移条件、复制文件、一致性备份数据库并重写录像路径；全部成功后才可保存新配置。</summary>
        /// <remarks>
        /// 操作顺序：参数与路径校验 → 数据库通过 SQLite 在线备份生成临时副本并更新 <c>StorageRoot</c> → 复制目录文件（拒绝符号链接/重解析点）→ 安装临时数据库。
        /// 若任一步抛出异常，调用方应调用 <see cref="Rollback"/>；同目录仅改录像路径时使用 <see cref="File.Replace"/> 保留旧库备份。
        /// </remarks>
        /// <param name="before">当前生效配置（其目录与数据库必须可用）。</param>
        /// <param name="after">目标配置。</param>
        /// <exception cref="FileNotFoundException">原核心数据库不存在。</exception>
        /// <exception cref="IOException">目标已存在文件、目录互相包含、存在链接文件或数据库仍被占用。</exception>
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
                // 目标数据库及其 WAL/SHM 附属文件任一存在都拒绝迁移，避免覆盖可能仍在使用的数据。
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    if (File.Exists(after.DatabasePath + suffix))
                        throw new IOException("新数据目录中已存在数据库文件，无法覆盖：" + after.DatabasePath + suffix);
                    if (File.Exists(after.MediaDatabasePath + suffix))
                        throw new IOException("新数据目录中已存在媒体数据库文件，无法覆盖：" + after.MediaDatabasePath + suffix);
                }
            // 新旧目录互相包含会导致递归复制或清理时误删源文件，必须拒绝。
            if (dataChanged && (ContainsPath(before.DataDir, after.DataDir) || ContainsPath(after.DataDir, before.DataDir)))
                throw new IOException("新旧数据目录不能互相包含。");
            if (recordingChanged && (ContainsPath(oldRecording, newRecording) || ContainsPath(newRecording, oldRecording)))
                throw new IOException("新旧录像目录不能互相包含。");
            // 录像目录与数据目录重叠（相同或包含）会使数据库/密钥与媒体文件混在一起迁移，必须拒绝。
            if (recordingChanged && (SamePath(oldRecording, before.DataDir) || ContainsPath(oldRecording, before.DataDir)
                || SamePath(oldRecording, after.DataDir) || ContainsPath(oldRecording, after.DataDir)
                || SamePath(newRecording, before.DataDir) || ContainsPath(newRecording, before.DataDir)
                || SamePath(newRecording, after.DataDir) || ContainsPath(newRecording, after.DataDir)))
                throw new IOException("录像目录不能与数据目录相同或包含数据目录。");

            if (dataChanged)
            {
                // 数据目录迁移仅包含密钥环、备份、日志与 MediaMTX 配置；数据库通过 SQLite 备份与路径重写单独处理。
                foreach (var name in new[] { "keys", "backups", "logs" })
                    AddDirectory(Path.Combine(before.DataDir, name), Path.Combine(after.DataDir, name));
                AddFileIfExists(Path.Combine(before.DataDir, "mediamtx.yml"), Path.Combine(after.DataDir, "mediamtx.yml"));
            }
            if (recordingChanged)
                AddDirectory(oldRecording, newRecording);

            // 去重目标路径并确认目标不存在，避免多个源文件映射到同一目标或覆盖已有录像。
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var copy in _copies)
            {
                if (!destinations.Add(Path.GetFullPath(copy.Destination)))
                    throw new IOException("多个源文件对应同一目标：" + copy.Destination);
                if (File.Exists(copy.Destination) || Directory.Exists(copy.Destination))
                    throw new IOException("目标文件已存在，无法覆盖：" + copy.Destination);
            }

            Directory.CreateDirectory(after.DataDir);
            // 先在目标数据目录生成临时数据库副本，完成路径重写后再原子移动到最终位置。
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

            // 逐文件复制并立即登记到 _createdFiles；FileMode.CreateNew 保证目标已存在时直接失败而不是覆盖。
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
                // 跨目录迁移：临时库直接改名为目标数据库，回滚时按新增文件删除。
                File.Move(stagingDatabase, after.DatabasePath);
                _createdFiles.Remove(stagingDatabase);
                _createdFiles.Add(after.DatabasePath);
            }
            else
            {
                // 同目录仅改录像路径：用替换并保留备份，回滚时可还原原库。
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

        /// <summary>回滚迁移阶段已进行的文件或数据库变更，恢复同目录数据库原文件并删除新创建的文件。</summary>
        /// <remarks>应在捕获到 <see cref="Prepare"/> 异常后立即调用；不处理已由 <see cref="Complete"/> 删除的源文件。</remarks>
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
            foreach (var file in _createdFiles)
                if (File.Exists(file)) File.Delete(file);
        }

        /// <summary>迁移完成后的清理：删除数据库备份和已复制的源文件，并删除跨数据目录迁移后的旧数据库及其 WAL/SHM 文件。</summary>
        /// <remarks>此步骤失败不改变迁移已成功的事实，调用方应提示用户手动清理残留的原目录文件。</remarks>
        public void Complete(TraySettings before, TraySettings after)
        {
            if (_databaseBackup != null) File.Delete(_databaseBackup);
            if (_mediaDatabaseBackup != null) File.Delete(_mediaDatabaseBackup);
            foreach (var copy in _copies)
                File.Delete(copy.Source);
            if (!SamePath(before.DataDir, after.DataDir))
            {
                // 旧数据目录的数据库已迁移或由新位置取代；连同 SQLite 附属文件一并清理。
                File.Delete(before.DatabasePath);
                foreach (var suffix in new[] { "-wal", "-shm" })
                    if (File.Exists(before.DatabasePath + suffix)) File.Delete(before.DatabasePath + suffix);
                if (File.Exists(before.MediaDatabasePath))
                    File.Delete(before.MediaDatabasePath);
                foreach (var suffix in new[] { "-wal", "-shm" })
                    if (File.Exists(before.MediaDatabasePath + suffix)) File.Delete(before.MediaDatabasePath + suffix);
            }
        }

        /// <summary>递归登记目录下所有普通文件为待复制项，保持相对目录结构。</summary>
        /// <remarks>目录或文件为符号链接/重解析点（ReparsePoint）时抛出异常，防止迁移越界读取或链接攻击。</remarks>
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

        /// <summary>文件存在时加入待复制列表（用于可选的 mediamtx.yml）。</summary>
        private void AddFileIfExists(string source, string destination)
        {
            if (File.Exists(source)) _copies.Add((source, destination));
        }

        /// <summary>使用 SQLite 在线备份 API 生成一致性副本，并截断源库 WAL 以确认没有其他进程占用。</summary>
        /// <remarks>迁移要求平台已停止；若 <c>PRAGMA wal_checkpoint(TRUNCATE)</c> 返回非 0（被其他连接阻塞）则抛出异常放弃迁移。</remarks>
        private static void BackupDatabase(string sourcePath, string destinationPath)
        {
            using var source = OpenDatabase(sourcePath);
            using var target = OpenDatabase(destinationPath, true);
            source.BackupDatabase(target);
            using var checkpoint = source.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var reader = checkpoint.ExecuteReader();
            if (reader.Read() && reader.GetInt32(0) != 0)
                throw new IOException("数据库仍被其他进程使用，无法迁移。");
        }

        /// <summary>打开非池化 SQLite 连接；<paramref name="create"/> 为 true 时允许创建目标库。</summary>
        /// <remarks>禁用连接池以确保 Close/Dispose 后文件锁立即释放，便于后续替换或删除数据库文件。</remarks>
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

        /// <summary>重写核心库或媒体库中 <c>CameraRecordings</c> 与 <c>TrashedRecordingSegments</c> 表的 <c>StorageRoot</c> 路径。</summary>
        /// <remarks>
        /// 位于旧录像根目录（或其子目录）的记录按相对路径映射到新根目录；<c>StorageRoot</c> 为空的旧记录按 <c>legacyRoot</c> 解析，
        /// 若旧记录被判定为 legacy 且安装目录发生变化则写回解析后的绝对路径。表不存在时跳过，所有更新在同一事务内提交。
        /// </remarks>
        private static void UpdateRecordingPaths(string database, string oldRoot, string newRoot, string legacyRoot, bool installChanged)
        {
            using var connection = OpenDatabase(database);
            using var transaction = connection.BeginTransaction();
            foreach (var table in new[] { "CameraRecordings", "TrashedRecordingSegments" })
            {
                // 媒体库与旧核心库的表结构可能不含目标表，先确认表存在再查询。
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
                        // StorageRoot 为 NULL 的记录属于旧版本数据，按 Camera 部署配置或安装目录 data/recordings 解析。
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

        /// <summary>解析录像根目录的有效位置。</summary>
        private static string RecordingRoot(TraySettings settings) => settings.EffectiveRecordingRoot();

        /// <summary>判断两个路径在规范化后是否相同（忽略大小写和末尾分隔符）。</summary>
        private static bool SamePath(string first, string second) =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

        /// <summary>判断 <paramref name="child"/> 是否位于 <paramref name="parent"/> 内部（不含相等路径）。</summary>
        private static bool ContainsPath(string parent, string child)
        {
            // 通过相对路径判断包含关系，可正确处理盘符大小写、分隔符和不同根目录（此时相对路径以盘符开头）。
            var relative = Path.GetRelativePath(parent, child);
            return relative != "." && relative != ".." && !Path.IsPathRooted(relative)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }
}
