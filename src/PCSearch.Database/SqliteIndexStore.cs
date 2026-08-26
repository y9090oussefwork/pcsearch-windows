using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using PCSearch.Core.Models;
using PCSearch.Core.Services;
using PCSearch.Core.Utilities;

namespace PCSearch.Database;

public sealed class SqliteIndexStore : IIndexStore, IFaceIndexStore, IIndexInitializationProgressSource
{
    private const int CurrentSchemaVersion = 14;
    private const int CheckpointBatchInterval = 64;
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly ILogger<SqliteIndexStore> _logger;
    private readonly SemaphoreSlim _writerGate = new(1, 1);
    private readonly Action<int>? _journalMutationHook;
    private int _writeBatchesSinceCheckpoint;

    public event EventHandler<IndexInitializationProgress>? InitializationProgressChanged;

    public SqliteIndexStore(string databasePath, ILogger<SqliteIndexStore> logger)
        : this(databasePath, logger, null)
    {
    }

    internal SqliteIndexStore(string databasePath, ILogger<SqliteIndexStore> logger, Action<int>? journalMutationHook)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _logger = logger;
        _journalMutationHook = journalMutationHook;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // WAL already provides snapshot isolation between independent
            // readers and the single writer. SQLite shared-cache introduces
            // table-level locks, which are especially costly for FTS5 under
            // sustained filesystem mutations.
            Cache = SqliteCacheMode.Private,
            Pooling = true,
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ReportInitializationProgress(IndexInitializationStage.OpeningDatabase, 0, 0);
        string? directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA wal_autocheckpoint=4096; PRAGMA journal_size_limit=268435456;", cancellationToken).ConfigureAwait(false);

            await using SqliteTransaction transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    applied_utc_ticks INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS index_roots (
                    id INTEGER PRIMARY KEY,
                    path TEXT NOT NULL,
                    normalized_path TEXT NOT NULL COLLATE BINARY UNIQUE,
                    scan_version INTEGER NOT NULL DEFAULT 0,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    created_utc_ticks INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS files (
                    id INTEGER PRIMARY KEY,
                    root_id INTEGER NOT NULL REFERENCES index_roots(id) ON DELETE CASCADE,
                    name TEXT NOT NULL,
                    full_path TEXT NOT NULL,
                    normalized_name TEXT NOT NULL COLLATE BINARY,
                    normalized_path TEXT NOT NULL COLLATE BINARY UNIQUE,
                    extension TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    created_utc_ticks INTEGER NOT NULL,
                    modified_utc_ticks INTEGER NOT NULL,
                    last_seen_utc_ticks INTEGER NOT NULL,
                    attributes INTEGER NOT NULL,
                    is_directory INTEGER NOT NULL,
                    scan_version INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_files_name ON files(normalized_name);
                CREATE INDEX IF NOT EXISTS ix_files_path ON files(normalized_path);
                CREATE INDEX IF NOT EXISTS ix_files_root_scan ON files(root_id, scan_version);

                INSERT OR IGNORE INTO schema_migrations(version, applied_utc_ticks)
                VALUES (1, @appliedUtcTicks);
                """;
            command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            int version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            if (version < 2)
            {
                await ApplySchemaVersion2Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 3)
            {
                await ApplySchemaVersion3Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 4)
            {
                await ApplySchemaVersion4Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 5)
            {
                await ApplySchemaVersion5Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 6)
            {
                await ApplySchemaVersion6Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 7)
            {
                await ApplySchemaVersion7Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 8)
            {
                await ApplySchemaVersion8Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 9)
            {
                await ApplySchemaVersion9Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 10)
            {
                await ApplySchemaVersion10Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 11)
            {
                await ApplySchemaVersion11Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 12)
            {
                await ApplySchemaVersion12Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 13)
            {
                await ApplySchemaVersion13Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version < 14)
            {
                await ApplySchemaVersion14Async(connection, cancellationToken).ConfigureAwait(false);
                version = await GetSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                ReportInitializationProgress(IndexInitializationStage.UpgradingDatabase, version, CurrentSchemaVersion, version);
            }

            if (version != CurrentSchemaVersion)
            {
                throw new InvalidOperationException($"Unsupported database schema version {version}.");
            }

            ReportInitializationProgress(IndexInitializationStage.LoadingIndex, 0, 0, version);
            _logger.LogInformation("SQLite index initialized at {DatabasePath} with schema {SchemaVersion}", _databasePath, version);
            ReportInitializationProgress(IndexInitializationStage.Ready, CurrentSchemaVersion, CurrentSchemaVersion, version);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IndexRoot> GetOrCreateRootAsync(string path, CancellationToken cancellationToken = default)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string normalizedPath = PathNormalizer.NormalizePath(fullPath);

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand upsert = connection.CreateCommand();
            upsert.CommandText = """
                INSERT INTO index_roots(path, normalized_path, scan_version, enabled, created_utc_ticks)
                VALUES (@path, @normalizedPath, 0, 1, @createdUtcTicks)
                ON CONFLICT(normalized_path) DO UPDATE SET
                    path = excluded.path,
                    enabled = 1,
                    created_utc_ticks = excluded.created_utc_ticks;
                """;
            upsert.Parameters.AddWithValue("@path", fullPath);
            upsert.Parameters.AddWithValue("@normalizedPath", normalizedPath);
            upsert.Parameters.AddWithValue("@createdUtcTicks", DateTime.UtcNow.Ticks);
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using SqliteCommand select = connection.CreateCommand();
            select.CommandText = "SELECT id, path, normalized_path, scan_version, enabled, volume_id FROM index_roots WHERE normalized_path = @normalizedPath;";
            select.Parameters.AddWithValue("@normalizedPath", normalizedPath);
            await using SqliteDataReader reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The index root could not be created.");
            }

            return new IndexRoot(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5));
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<string?> GetMostRecentEnabledRootPathAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT path FROM index_roots WHERE enabled = 1
            ORDER BY created_utc_ticks DESC, id DESC LIMIT 1;
            """;
        return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetEnabledRootPathsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT path FROM index_roots WHERE enabled = 1
            ORDER BY created_utc_ticks, id;
            """;
        var paths = new List<string>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    }

    public async Task<IReadOnlyList<IndexRoot>> GetIndexRootsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, normalized_path, scan_version, enabled, volume_id
            FROM index_roots
            WHERE enabled = 1
            ORDER BY created_utc_ticks, id;
            """;
        var roots = new List<IndexRoot>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            roots.Add(new IndexRoot(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5)));
        }

        return roots;
    }

    public Task EnsureIndexRootsAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default) =>
        WriteIndexRootsAsync(paths, removeUnlisted: false, cancellationToken);

    public Task ReplaceIndexRootsAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default) =>
        WriteIndexRootsAsync(paths, removeUnlisted: true, cancellationToken);

    public async Task RemoveRootsAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] normalizedPaths = NormalizeIndexRootPaths(paths)
            .Select(static root => root.NormalizedPath)
            .ToArray();
        if (normalizedPaths.Length == 0)
        {
            return;
        }

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction =
                (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            int removed = 0;
            foreach (string normalizedPath in normalizedPaths)
            {
                await using SqliteCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM index_roots WHERE normalized_path = @normalizedPath;";
                command.Parameters.AddWithValue("@normalizedPath", normalizedPath);
                removed += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (removed > 0)
            {
                await DeleteOrphanedDerivedDataAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await TryCheckpointAsync(connection, truncate: true, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Removed {RootCount} index locations and their local file records", removed);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    private async Task WriteIndexRootsAsync(
        IReadOnlyCollection<string> paths,
        bool removeUnlisted,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        NormalizedIndexRoot[] selectedRoots = NormalizeIndexRootPaths(paths);
        var selectedNormalizedPaths = selectedRoots
            .Select(static root => root.NormalizedPath)
            .ToHashSet(StringComparer.Ordinal);

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction =
                (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            long selectedUtcTicks = DateTime.UtcNow.Ticks;
            for (int index = 0; index < selectedRoots.Length; index++)
            {
                NormalizedIndexRoot root = selectedRoots[index];
                await using SqliteCommand upsert = connection.CreateCommand();
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO index_roots(path, normalized_path, scan_version, enabled, created_utc_ticks)
                    VALUES (@path, @normalizedPath, 0, 1, @createdUtcTicks)
                    ON CONFLICT(normalized_path) DO UPDATE SET
                        path = excluded.path,
                        enabled = 1;
                    """;
                upsert.Parameters.AddWithValue("@path", root.Path);
                upsert.Parameters.AddWithValue("@normalizedPath", root.NormalizedPath);
                upsert.Parameters.AddWithValue("@createdUtcTicks", selectedUtcTicks + index);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            int removed = 0;
            if (removeUnlisted)
            {
                var existing = new List<string>();
                await using (SqliteCommand select = connection.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText = "SELECT normalized_path FROM index_roots WHERE enabled = 1;";
                    await using SqliteDataReader reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        existing.Add(reader.GetString(0));
                    }
                }

                foreach (string normalizedPath in existing.Where(path => !selectedNormalizedPaths.Contains(path)))
                {
                    await using SqliteCommand delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM index_roots WHERE normalized_path = @normalizedPath;";
                    delete.Parameters.AddWithValue("@normalizedPath", normalizedPath);
                    removed += await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                if (removed > 0)
                {
                    await DeleteOrphanedDerivedDataAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                await TryCheckpointAsync(connection, truncate: true, cancellationToken).ConfigureAwait(false);
            }

            if (removeUnlisted)
            {
                _logger.LogInformation(
                    "Replaced the configured index locations with {RootCount} locations and removed {RemovedCount} old locations",
                    selectedRoots.Length,
                    removed);
            }
            else
            {
                _logger.LogInformation(
                    "Persisted {RootCount} configured index locations before scanning",
                    selectedRoots.Length);
            }
        }
        finally
        {
            _writerGate.Release();
        }
    }

    private static NormalizedIndexRoot[] NormalizeIndexRootPaths(IReadOnlyCollection<string> paths) =>
        paths
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Select(static path => new NormalizedIndexRoot(path, PathNormalizer.NormalizePath(path)))
            .DistinctBy(static root => root.NormalizedPath, StringComparer.Ordinal)
            .ToArray();

    private static async Task DeleteOrphanedDerivedDataAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM content_fts
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = content_fts.content_key);
            DELETE FROM content_documents
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = content_documents.content_key);
            DELETE FROM ocr_documents
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = ocr_documents.content_key);
            DELETE FROM semantic_documents
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = semantic_documents.content_key);
            DELETE FROM visual_documents
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = visual_documents.content_key);
            DELETE FROM face_documents
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = face_documents.content_key);
            DELETE FROM people_clusters
            WHERE NOT EXISTS (SELECT 1 FROM face_cluster_members m WHERE m.cluster_id = people_clusters.id);
            DELETE FROM media_fts
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = media_fts.content_key);
            DELETE FROM media_documents
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = media_documents.content_key);
            DELETE FROM duplicate_hashes
            WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = duplicate_hashes.content_key);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IndexedVolume> UpsertVolumeAsync(VolumeDescriptor volume, CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO volumes(
                    stable_volume_id, volume_guid, file_system, serial_number, current_mount_path,
                    label, is_removable, is_online, is_system, supports_usn, index_state, updated_utc_ticks)
                VALUES(
                    @stableId, @guid, @fileSystem, @serial, @mountPath,
                    @label, @removable, @online, @system, @supportsUsn, @indexState, @updatedUtc)
                ON CONFLICT(stable_volume_id) DO UPDATE SET
                    volume_guid = excluded.volume_guid,
                    file_system = excluded.file_system,
                    serial_number = excluded.serial_number,
                    current_mount_path = excluded.current_mount_path,
                    label = excluded.label,
                    is_removable = excluded.is_removable,
                    is_online = excluded.is_online,
                    is_system = excluded.is_system,
                    supports_usn = excluded.supports_usn,
                    updated_utc_ticks = excluded.updated_utc_ticks
                RETURNING id, is_online, index_state, journal_id, last_observed_usn, last_reconciliation_utc_ticks;
                """;
            command.Parameters.AddWithValue("@stableId", volume.StableVolumeId);
            command.Parameters.AddWithValue("@guid", volume.VolumeGuid);
            command.Parameters.AddWithValue("@fileSystem", volume.FileSystem);
            command.Parameters.AddWithValue("@serial", volume.SerialNumber);
            command.Parameters.AddWithValue("@mountPath", volume.CurrentMountPath);
            command.Parameters.AddWithValue("@label", volume.Label);
            command.Parameters.AddWithValue("@removable", volume.IsRemovable ? 1 : 0);
            command.Parameters.AddWithValue("@online", volume.IsReady ? 1 : 0);
            command.Parameters.AddWithValue("@system", volume.IsSystem ? 1 : 0);
            command.Parameters.AddWithValue("@supportsUsn", volume.SupportsUsn ? 1 : 0);
            command.Parameters.AddWithValue("@indexState", (int)(volume.IsReady ? VolumeIndexState.NotIndexed : VolumeIndexState.Offline));
            command.Parameters.AddWithValue("@updatedUtc", DateTime.UtcNow.Ticks);

            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The volume record could not be stored.");
            }

            return new IndexedVolume(
                reader.GetInt64(0),
                volume,
                reader.GetBoolean(1),
                (VolumeIndexState)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : ParseJournalId(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : new DateTime(reader.GetInt64(5), DateTimeKind.Utc));
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IndexRoot> GetOrCreateRootForVolumeAsync(
        string path,
        long volumeId,
        string mountPath,
        CancellationToken cancellationToken = default)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string normalizedPath = PathNormalizer.NormalizePath(fullPath);
        string relativePath = Path.GetRelativePath(mountPath, fullPath).Normalize(NormalizationForm.FormKC);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            long? rootId = null;
            string? previousPath = null;
            string? previousNormalizedPath = null;
            await using (SqliteCommand find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = """
                    SELECT id, path, normalized_path FROM index_roots
                    WHERE (volume_id = @volumeId AND volume_relative_path = @relativePath)
                       OR normalized_path = @normalizedPath
                    ORDER BY CASE WHEN volume_id = @volumeId AND volume_relative_path = @relativePath THEN 0 ELSE 1 END
                    LIMIT 1;
                    """;
                find.Parameters.AddWithValue("@volumeId", volumeId);
                find.Parameters.AddWithValue("@relativePath", relativePath);
                find.Parameters.AddWithValue("@normalizedPath", normalizedPath);
                await using SqliteDataReader reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rootId = reader.GetInt64(0);
                    previousPath = reader.GetString(1);
                    previousNormalizedPath = reader.GetString(2);
                }
            }

            if (rootId.HasValue)
            {
                if (!string.Equals(previousNormalizedPath, normalizedPath, StringComparison.Ordinal))
                {
                    await using SqliteCommand updatePaths = connection.CreateCommand();
                    updatePaths.Transaction = transaction;
                    updatePaths.CommandText = """
                        UPDATE files SET
                            full_path = @newPath || substr(full_path, @oldPathLength + 1),
                            normalized_path = @newNormalized || substr(normalized_path, @oldNormalizedLength + 1),
                            parent_normalized_path = CASE WHEN parent_normalized_path IS NULL THEN NULL
                                ELSE @newNormalized || substr(parent_normalized_path, @oldNormalizedLength + 1) END
                        WHERE root_id = @rootId;
                        """;
                    updatePaths.Parameters.AddWithValue("@newPath", fullPath);
                    updatePaths.Parameters.AddWithValue("@newNormalized", normalizedPath);
                    updatePaths.Parameters.AddWithValue("@oldPathLength", previousPath!.Length);
                    updatePaths.Parameters.AddWithValue("@oldNormalizedLength", previousNormalizedPath!.Length);
                    updatePaths.Parameters.AddWithValue("@rootId", rootId.Value);
                    await updatePaths.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using SqliteCommand update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE index_roots SET path = @path, normalized_path = @normalizedPath,
                        volume_id = @volumeId, volume_relative_path = @relativePath, enabled = 1,
                        created_utc_ticks = @selectedUtc
                    WHERE id = @rootId;
                    """;
                update.Parameters.AddWithValue("@path", fullPath);
                update.Parameters.AddWithValue("@normalizedPath", normalizedPath);
                update.Parameters.AddWithValue("@volumeId", volumeId);
                update.Parameters.AddWithValue("@relativePath", relativePath);
                update.Parameters.AddWithValue("@rootId", rootId.Value);
                update.Parameters.AddWithValue("@selectedUtc", DateTime.UtcNow.Ticks);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO index_roots(
                        path, normalized_path, scan_version, enabled, created_utc_ticks, volume_id, volume_relative_path)
                    VALUES(@path, @normalizedPath, 0, 1, @createdUtc, @volumeId, @relativePath)
                    RETURNING id;
                    """;
                insert.Parameters.AddWithValue("@path", fullPath);
                insert.Parameters.AddWithValue("@normalizedPath", normalizedPath);
                insert.Parameters.AddWithValue("@createdUtc", DateTime.UtcNow.Ticks);
                insert.Parameters.AddWithValue("@volumeId", volumeId);
                insert.Parameters.AddWithValue("@relativePath", relativePath);
                rootId = (long?)await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The volume root could not be created.");
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand select = connection.CreateCommand();
            select.CommandText = "SELECT path, normalized_path, scan_version, enabled FROM index_roots WHERE id = @rootId;";
            select.Parameters.AddWithValue("@rootId", rootId.Value);
            await using SqliteDataReader selected = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await selected.ReadAsync(cancellationToken).ConfigureAwait(false);
            return new IndexRoot(
                rootId.Value,
                selected.GetString(0),
                selected.GetString(1),
                selected.GetInt64(2),
                selected.GetBoolean(3),
                volumeId);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task MarkMissingVolumesOfflineAsync(
        IReadOnlyCollection<string> onlineStableVolumeIds,
        CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            if (onlineStableVolumeIds.Count == 0)
            {
                command.CommandText = "UPDATE volumes SET is_online = 0, index_state = @offline, updated_utc_ticks = @now;";
            }
            else
            {
                var names = new List<string>(onlineStableVolumeIds.Count);
                int index = 0;
                foreach (string stableId in onlineStableVolumeIds)
                {
                    string name = $"@volume{index++}";
                    names.Add(name);
                    command.Parameters.AddWithValue(name, stableId);
                }

                command.CommandText = $"UPDATE volumes SET is_online = 0, index_state = @offline, updated_utc_ticks = @now WHERE stable_volume_id NOT IN ({string.Join(",", names)});";
            }

            command.Parameters.AddWithValue("@offline", (int)VolumeIndexState.Offline);
            command.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetVolumeRelativeRootPathsAsync(
        long volumeId,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT volume_relative_path FROM index_roots
            WHERE volume_id = @volumeId AND enabled = 1 AND volume_relative_path IS NOT NULL
            ORDER BY created_utc_ticks DESC;
            """;
        command.Parameters.AddWithValue("@volumeId", volumeId);
        var paths = new List<string>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    }

    public async Task AssociateRootWithVolumeAsync(long rootId, long volumeId, CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE index_roots SET volume_id = @volumeId WHERE id = @rootId;";
            command.Parameters.AddWithValue("@rootId", rootId);
            command.Parameters.AddWithValue("@volumeId", volumeId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<RootSynchronizationState?> GetSynchronizationStateAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT root_id, volume_id, journal_id, last_processed_usn, last_checkpoint_utc_ticks,
                   state, last_session_clean, full_scan_count, journal_batch_count
            FROM root_sync_state WHERE root_id = @rootId;
            """;
        command.Parameters.AddWithValue("@rootId", rootId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new RootSynchronizationState(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : ParseJournalId(reader.GetString(2)),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : new DateTime(reader.GetInt64(4), DateTimeKind.Utc),
            (VolumeIndexState)reader.GetInt32(5),
            reader.GetBoolean(6),
            reader.GetInt64(7),
            reader.GetInt64(8));
    }

    public async Task MarkSynchronizationStateAsync(
        long rootId,
        long volumeId,
        VolumeIndexState state,
        bool? lastSessionClean = null,
        CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO root_sync_state(root_id, volume_id, state, last_session_clean)
                VALUES(@rootId, @volumeId, @state, COALESCE(@clean, 0))
                ON CONFLICT(root_id) DO UPDATE SET
                    volume_id = excluded.volume_id,
                    state = excluded.state,
                    last_session_clean = COALESCE(@clean, root_sync_state.last_session_clean);
                """;
            command.Parameters.AddWithValue("@rootId", rootId);
            command.Parameters.AddWithValue("@volumeId", volumeId);
            command.Parameters.AddWithValue("@state", (int)state);
            command.Parameters.AddWithValue("@clean", lastSessionClean.HasValue ? (lastSessionClean.Value ? 1 : 0) : DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IndexScanSession> BeginOrResumeScanAsync(
        long rootId,
        string rootPath,
        JournalSnapshot? baseline = null,
        CancellationToken cancellationToken = default)
    {
        string fullRootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        string normalizedRootPath = PathNormalizer.NormalizePath(fullRootPath);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            long currentScanVersion;
            await using (SqliteCommand current = connection.CreateCommand())
            {
                current.Transaction = transaction;
                current.CommandText = "SELECT scan_version FROM index_roots WHERE id = @rootId;";
                current.Parameters.AddWithValue("@rootId", rootId);
                object? value = await current.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                currentScanVersion = value is long version
                    ? version
                    : throw new InvalidOperationException("Unknown index root.");
            }

            IndexScanSession? existing = await ReadScanSessionAsync(
                connection,
                transaction,
                rootId,
                isResumed: true,
                cancellationToken).ConfigureAwait(false);
            if (existing is not null && existing.ScanVersion == currentScanVersion)
            {
                await using SqliteCommand resume = connection.CreateCommand();
                resume.Transaction = transaction;
                resume.CommandText = """
                    UPDATE scan_sessions SET state = @running, user_paused = 0, updated_utc_ticks = @now
                    WHERE root_id = @rootId;
                    """;
                resume.Parameters.AddWithValue("@running", (int)IndexScanSessionState.Running);
                resume.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
                resume.Parameters.AddWithValue("@rootId", rootId);
                await resume.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                IndexScanSession resumed = (await ReadScanSessionAsync(
                    connection,
                    transaction,
                    rootId,
                    isResumed: true,
                    cancellationToken).ConfigureAwait(false))!;
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return resumed;
            }

            if (existing is not null)
            {
                await using SqliteCommand discard = connection.CreateCommand();
                discard.Transaction = transaction;
                discard.CommandText = "DELETE FROM scan_sessions WHERE root_id = @rootId;";
                discard.Parameters.AddWithValue("@rootId", rootId);
                await discard.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            long scanVersion;
            await using (SqliteCommand begin = connection.CreateCommand())
            {
                begin.Transaction = transaction;
                begin.CommandText = "UPDATE index_roots SET scan_version = scan_version + 1 WHERE id = @rootId RETURNING scan_version;";
                begin.Parameters.AddWithValue("@rootId", rootId);
                object? value = await begin.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                scanVersion = value is long version
                    ? version
                    : throw new InvalidOperationException("Unknown index root.");
            }

            long knownItemCount;
            await using (SqliteCommand count = connection.CreateCommand())
            {
                count.Transaction = transaction;
                count.CommandText = "SELECT COUNT(*) FROM files WHERE root_id = @rootId;";
                count.Parameters.AddWithValue("@rootId", rootId);
                knownItemCount = Convert.ToInt64(
                    await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
            }

            DateTime now = DateTime.UtcNow;
            JournalSnapshot? durableBaseline = baseline?.IsAvailable == true ? baseline : null;
            await using (SqliteCommand create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = """
                    INSERT INTO scan_sessions(
                        root_id, scan_version, state, user_paused, discovered, indexed, skipped,
                        completed_directories, known_item_count, started_utc_ticks, updated_utc_ticks,
                        baseline_journal_id, baseline_first_usn, baseline_next_usn,
                        baseline_lowest_valid_usn, baseline_diagnostic)
                    VALUES(
                        @rootId, @scanVersion, @state, 0, 0, 0, 0,
                        0, @knownItemCount, @now, @now,
                        @journalId, @firstUsn, @nextUsn, @lowestUsn, @diagnostic);
                    """;
                create.Parameters.AddWithValue("@rootId", rootId);
                create.Parameters.AddWithValue("@scanVersion", scanVersion);
                create.Parameters.AddWithValue("@state", (int)IndexScanSessionState.Running);
                create.Parameters.AddWithValue("@knownItemCount", knownItemCount);
                create.Parameters.AddWithValue("@now", now.Ticks);
                create.Parameters.AddWithValue("@journalId", durableBaseline is null ? DBNull.Value : FormatJournalId(durableBaseline.JournalId));
                create.Parameters.AddWithValue("@firstUsn", durableBaseline is null ? DBNull.Value : durableBaseline.FirstUsn);
                create.Parameters.AddWithValue("@nextUsn", durableBaseline is null ? DBNull.Value : durableBaseline.NextUsn);
                create.Parameters.AddWithValue("@lowestUsn", durableBaseline is null ? DBNull.Value : durableBaseline.LowestValidUsn);
                create.Parameters.AddWithValue("@diagnostic", (object?)durableBaseline?.Diagnostic ?? DBNull.Value);
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand queueRoot = connection.CreateCommand())
            {
                queueRoot.Transaction = transaction;
                queueRoot.CommandText = """
                    INSERT INTO scan_pending_directories(root_id, scan_version, path, normalized_path)
                    VALUES(@rootId, @scanVersion, @path, @normalizedPath);
                    """;
                queueRoot.Parameters.AddWithValue("@rootId", rootId);
                queueRoot.Parameters.AddWithValue("@scanVersion", scanVersion);
                queueRoot.Parameters.AddWithValue("@path", fullRootPath);
                queueRoot.Parameters.AddWithValue("@normalizedPath", normalizedRootPath);
                await queueRoot.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            IndexScanSession created = (await ReadScanSessionAsync(
                connection,
                transaction,
                rootId,
                isResumed: false,
                cancellationToken).ConfigureAwait(false))!;
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return created;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetPendingScanDirectoriesAsync(
        long rootId,
        long scanVersion,
        int limit = 1,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 128);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT path FROM scan_pending_directories
            WHERE root_id = @rootId AND scan_version = @scanVersion
            ORDER BY id DESC
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@rootId", rootId);
        command.Parameters.AddWithValue("@scanVersion", scanVersion);
        command.Parameters.AddWithValue("@limit", limit);
        var directories = new List<string>(limit);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            directories.Add(reader.GetString(0));
        }

        return directories;
    }

    public async Task<IndexScanSession> CheckpointScanDirectoryAsync(
        long rootId,
        long scanVersion,
        string completedDirectory,
        IReadOnlyCollection<string> discoveredDirectories,
        long discovered,
        long indexed,
        long skipped,
        CancellationToken cancellationToken = default)
    {
        string normalizedCompleted = PathNormalizer.NormalizePath(completedDirectory);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand remove = connection.CreateCommand())
            {
                remove.Transaction = transaction;
                remove.CommandText = """
                    DELETE FROM scan_pending_directories
                    WHERE root_id = @rootId AND scan_version = @scanVersion AND normalized_path = @path;
                    """;
                remove.Parameters.AddWithValue("@rootId", rootId);
                remove.Parameters.AddWithValue("@scanVersion", scanVersion);
                remove.Parameters.AddWithValue("@path", normalizedCompleted);
                int removed = await remove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (removed == 0)
                {
                    throw new InvalidOperationException("The scan directory checkpoint is stale.");
                }
            }

            await using (SqliteCommand enqueue = connection.CreateCommand())
            {
                enqueue.Transaction = transaction;
                enqueue.CommandText = """
                    INSERT OR IGNORE INTO scan_pending_directories(root_id, scan_version, path, normalized_path)
                    VALUES(@rootId, @scanVersion, @path, @normalizedPath);
                    """;
                enqueue.Parameters.Add("@rootId", SqliteType.Integer);
                enqueue.Parameters.Add("@scanVersion", SqliteType.Integer);
                enqueue.Parameters.Add("@path", SqliteType.Text);
                enqueue.Parameters.Add("@normalizedPath", SqliteType.Text);
                foreach (string directory in discoveredDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    enqueue.Parameters["@rootId"].Value = rootId;
                    enqueue.Parameters["@scanVersion"].Value = scanVersion;
                    enqueue.Parameters["@path"].Value = Path.GetFullPath(directory);
                    enqueue.Parameters["@normalizedPath"].Value = PathNormalizer.NormalizePath(directory);
                    await enqueue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await using (SqliteCommand update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE scan_sessions SET
                        discovered = discovered + @discovered,
                        indexed = indexed + @indexed,
                        skipped = skipped + @skipped,
                        completed_directories = completed_directories + 1,
                        updated_utc_ticks = @now
                    WHERE root_id = @rootId AND scan_version = @scanVersion;
                    """;
                update.Parameters.AddWithValue("@discovered", discovered);
                update.Parameters.AddWithValue("@indexed", indexed);
                update.Parameters.AddWithValue("@skipped", skipped);
                update.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
                update.Parameters.AddWithValue("@rootId", rootId);
                update.Parameters.AddWithValue("@scanVersion", scanVersion);
                if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                {
                    throw new InvalidOperationException("The active scan session no longer exists.");
                }
            }

            IndexScanSession session = (await ReadScanSessionAsync(
                connection,
                transaction,
                rootId,
                isResumed: true,
                cancellationToken).ConfigureAwait(false))!;
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task PauseActiveScanAsync(
        long rootId,
        bool userInitiated,
        CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                UPDATE scan_sessions SET state = @state, user_paused = @userPaused, updated_utc_ticks = @now
                WHERE root_id = @rootId;
                """;
            command.Parameters.AddWithValue("@state", (int)IndexScanSessionState.Paused);
            command.Parameters.AddWithValue("@userPaused", userInitiated ? 1 : 0);
            command.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
            command.Parameters.AddWithValue("@rootId", rootId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<bool> HasUserPausedScanAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM scan_sessions WHERE user_paused = 1);";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) != 0;
    }

    public async Task<bool> HasActiveScanAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM scan_sessions WHERE root_id = @rootId);";
        command.Parameters.AddWithValue("@rootId", rootId);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) != 0;
    }

    public async Task PreserveSubtreeForScanAsync(
        long rootId,
        long scanVersion,
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        string normalized = PathNormalizer.NormalizePath(directoryPath);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                UPDATE files SET scan_version = @scanVersion
                WHERE root_id = @rootId
                  AND (normalized_path = @path OR normalized_path LIKE @descendants ESCAPE '!');
                """;
            command.Parameters.AddWithValue("@scanVersion", scanVersion);
            command.Parameters.AddWithValue("@rootId", rootId);
            command.Parameters.AddWithValue("@path", normalized);
            command.Parameters.AddWithValue("@descendants", EscapeLike(normalized + Path.DirectorySeparatorChar) + "%");
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task CheckpointAsync(bool truncate = false, CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await TryCheckpointAsync(connection, truncate, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<long> BeginScanAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE index_roots SET scan_version = scan_version + 1 WHERE id = @rootId RETURNING scan_version;";
            command.Parameters.AddWithValue("@rootId", rootId);
            object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return value is long version ? version : throw new InvalidOperationException("Unknown index root.");
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task UpsertBatchAsync(long rootId, long scanVersion, IReadOnlyCollection<FileMetadata> entries, CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            long? rootVolumeId;
            await using (SqliteCommand currentScan = connection.CreateCommand())
            {
                currentScan.Transaction = transaction;
                currentScan.CommandText = "SELECT scan_version, volume_id FROM index_roots WHERE id = @rootId;";
                currentScan.Parameters.AddWithValue("@rootId", rootId);
                await using SqliteDataReader reader = await currentScan.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Unknown index root.");
                }

                long currentScanVersion = reader.GetInt64(0);
                rootVolumeId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                scanVersion = Math.Max(scanVersion, currentScanVersion);
            }

            await using SqliteCommand command = CreateUpsertCommand(connection, transaction);
            command.Prepare();
            foreach (FileMetadata entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BindUpsert(command, rootId, rootVolumeId, scanVersion, entry);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (Interlocked.Increment(ref _writeBatchesSinceCheckpoint) >= CheckpointBatchInterval)
            {
                await TryCheckpointAsync(connection, truncate: false, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public Task UpsertAsync(long rootId, long scanVersion, FileMetadata entry, CancellationToken cancellationToken = default) =>
        UpsertBatchAsync(rootId, scanVersion, [entry], cancellationToken);

    public async Task CompleteScanAsync(long rootId, long scanVersion, CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM files WHERE root_id = @rootId AND scan_version <> @scanVersion;";
            command.Parameters.AddWithValue("@rootId", rootId);
            command.Parameters.AddWithValue("@scanVersion", scanVersion);
            int removed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await TryCheckpointAsync(connection, truncate: true, cancellationToken).ConfigureAwait(false);
            await DeleteScanSessionAsync(connection, rootId, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Reconciliation completed for root {RootId}; removed {RemovedCount} stale entries", rootId, removed);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task CompleteScanWithCheckpointAsync(
        long rootId,
        long scanVersion,
        long volumeId,
        JournalSnapshot? checkpoint,
        VolumeIndexState state,
        CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand sweep = connection.CreateCommand())
            {
                sweep.Transaction = transaction;
                sweep.CommandText = "DELETE FROM files WHERE root_id = @rootId AND scan_version <> @scanVersion;";
                sweep.Parameters.AddWithValue("@rootId", rootId);
                sweep.Parameters.AddWithValue("@scanVersion", scanVersion);
                await sweep.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand sync = connection.CreateCommand())
            {
                sync.Transaction = transaction;
                sync.CommandText = """
                    INSERT INTO root_sync_state(
                        root_id, volume_id, journal_id, last_processed_usn, last_checkpoint_utc_ticks,
                        state, last_session_clean, full_scan_count, journal_batch_count)
                    VALUES(
                        @rootId, @volumeId, @journalId, @lastUsn, @now,
                        @state, 0, 1, 0)
                    ON CONFLICT(root_id) DO UPDATE SET
                        volume_id = excluded.volume_id,
                        journal_id = excluded.journal_id,
                        last_processed_usn = excluded.last_processed_usn,
                        last_checkpoint_utc_ticks = excluded.last_checkpoint_utc_ticks,
                        state = excluded.state,
                        last_session_clean = 0,
                        full_scan_count = root_sync_state.full_scan_count + 1;
                    """;
                sync.Parameters.AddWithValue("@rootId", rootId);
                sync.Parameters.AddWithValue("@volumeId", volumeId);
                sync.Parameters.AddWithValue("@journalId", checkpoint is null ? DBNull.Value : FormatJournalId(checkpoint.JournalId));
                sync.Parameters.AddWithValue("@lastUsn", checkpoint is null ? DBNull.Value : checkpoint.NextUsn);
                sync.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
                sync.Parameters.AddWithValue("@state", (int)state);
                await sync.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand volume = connection.CreateCommand())
            {
                volume.Transaction = transaction;
                volume.CommandText = """
                    UPDATE volumes SET
                        journal_id = @journalId,
                        last_observed_usn = @lastUsn,
                        last_reconciliation_utc_ticks = @now,
                        index_state = @state,
                        updated_utc_ticks = @now
                    WHERE id = @volumeId;
                    """;
                volume.Parameters.AddWithValue("@volumeId", volumeId);
                volume.Parameters.AddWithValue("@journalId", checkpoint is null ? DBNull.Value : FormatJournalId(checkpoint.JournalId));
                volume.Parameters.AddWithValue("@lastUsn", checkpoint is null ? DBNull.Value : checkpoint.NextUsn);
                volume.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
                volume.Parameters.AddWithValue("@state", (int)state);
                await volume.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            await TryCheckpointAsync(connection, truncate: true, cancellationToken).ConfigureAwait(false);
            await DeleteScanSessionAsync(connection, rootId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task ApplyJournalBatchAsync(
        long rootId,
        long volumeId,
        ulong journalId,
        long nextUsn,
        IReadOnlyCollection<IndexMutation> mutations,
        CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            int appliedMutationCount = 0;
            foreach (IndexMutation mutation in mutations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mutation.Kind == IndexMutationKind.DeleteIdentity)
                {
                    await DeleteIdentityAsync(connection, transaction, rootId, volumeId, mutation.FileReference, cancellationToken).ConfigureAwait(false);
                }
                else if (mutation.Metadata is not null)
                {
                    await UpsertIdentityAsync(connection, transaction, rootId, volumeId, mutation.Metadata, cancellationToken).ConfigureAwait(false);
                }

                _journalMutationHook?.Invoke(++appliedMutationCount);
            }

            await using (SqliteCommand checkpoint = connection.CreateCommand())
            {
                checkpoint.Transaction = transaction;
                checkpoint.CommandText = """
                    INSERT INTO root_sync_state(
                        root_id, volume_id, journal_id, last_processed_usn, last_checkpoint_utc_ticks,
                        state, last_session_clean, full_scan_count, journal_batch_count)
                    VALUES(@rootId, @volumeId, @journalId, @nextUsn, @now, @state, 0, 0, 1)
                    ON CONFLICT(root_id) DO UPDATE SET
                        volume_id = excluded.volume_id,
                        journal_id = excluded.journal_id,
                        last_processed_usn = excluded.last_processed_usn,
                        last_checkpoint_utc_ticks = excluded.last_checkpoint_utc_ticks,
                        state = excluded.state,
                        last_session_clean = 0,
                        journal_batch_count = root_sync_state.journal_batch_count + 1;
                    """;
                checkpoint.Parameters.AddWithValue("@rootId", rootId);
                checkpoint.Parameters.AddWithValue("@volumeId", volumeId);
                checkpoint.Parameters.AddWithValue("@journalId", FormatJournalId(journalId));
                checkpoint.Parameters.AddWithValue("@nextUsn", nextUsn);
                checkpoint.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
                checkpoint.Parameters.AddWithValue("@state", (int)VolumeIndexState.Ready);
                await checkpoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand volume = connection.CreateCommand())
            {
                volume.Transaction = transaction;
                volume.CommandText = """
                    UPDATE volumes SET journal_id = @journalId, last_observed_usn = @nextUsn,
                        index_state = @state, updated_utc_ticks = @now
                    WHERE id = @volumeId;
                    """;
                volume.Parameters.AddWithValue("@journalId", FormatJournalId(journalId));
                volume.Parameters.AddWithValue("@nextUsn", nextUsn);
                volume.Parameters.AddWithValue("@state", (int)VolumeIndexState.Ready);
                volume.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
                volume.Parameters.AddWithValue("@volumeId", volumeId);
                await volume.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<bool> HasMultiplePathsForIdentityAsync(
        long rootId,
        long volumeId,
        string fileReference,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM files
            WHERE root_id = @rootId AND volume_id = @volumeId AND file_reference = @fileReference;
            """;
        command.Parameters.AddWithValue("@rootId", rootId);
        command.Parameters.AddWithValue("@volumeId", volumeId);
        command.Parameters.AddWithValue("@fileReference", fileReference);
        long count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return count > 1;
    }

    public async Task DeletePathAsync(long rootId, string path, bool includeDescendants, CancellationToken cancellationToken = default)
    {
        string normalizedPath = PathNormalizer.NormalizePath(path);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = includeDescendants
                ? "DELETE FROM files WHERE root_id = @rootId AND (normalized_path = @path OR normalized_path LIKE @descendants ESCAPE '!');"
                : "DELETE FROM files WHERE root_id = @rootId AND normalized_path = @path;";
            command.Parameters.AddWithValue("@rootId", rootId);
            command.Parameters.AddWithValue("@path", normalizedPath);
            if (includeDescendants)
            {
                command.Parameters.AddWithValue("@descendants", EscapeLike(normalizedPath + Path.DirectorySeparatorChar) + "%");
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IReadOnlyList<ContentIndexCandidate>> GetPendingContentAsync(
        IReadOnlyCollection<string> supportedExtensions,
        string extractorVersion,
        int limit = 32,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supportedExtensions);
        ArgumentException.ThrowIfNullOrWhiteSpace(extractorVersion);
        if (supportedExtensions.Count == 0)
        {
            return [];
        }

        limit = Math.Clamp(limit, 1, 256);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var extensionParameters = new List<string>(supportedExtensions.Count);
        int parameterIndex = 0;
        foreach (string extension in supportedExtensions.Order(StringComparer.Ordinal))
        {
            string parameterName = $"@extension{parameterIndex++}";
            extensionParameters.Add(parameterName);
            command.Parameters.AddWithValue(parameterName, extension.ToUpperInvariant());
        }

        command.CommandText = $"""
            SELECT MIN(f.id), f.content_key, MIN(f.full_path), MIN(f.extension), MIN(f.size),
                MIN(f.modified_utc_ticks),
                CASE WHEN d.content_key IS NULL OR d.status <> 1
                    OR d.source_size <> MIN(f.size)
                    OR d.source_modified_utc_ticks <> MIN(f.modified_utc_ticks)
                    OR d.extractor_version <> @extractorVersion
                    THEN 1 ELSE 0 END AS requires_extraction
            FROM derived_index_candidates f
            LEFT JOIN content_documents d ON d.content_key = f.content_key
            WHERE f.is_directory = 0 AND f.content_needs_reindex = 1
              AND UPPER(f.extension) IN ({string.Join(",", extensionParameters)})
            GROUP BY f.content_key
            ORDER BY MIN(f.modified_utc_ticks) DESC, MIN(f.id)
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@extractorVersion", extractorVersion);
        command.Parameters.AddWithValue("@limit", limit);

        var candidates = new List<ContentIndexCandidate>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            candidates.Add(new ContentIndexCandidate(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                new DateTime(reader.GetInt64(5), DateTimeKind.Utc),
                reader.GetBoolean(6)));
        }

        return candidates;
    }

    public async Task<bool> StoreExtractedContentAsync(ExtractedContent content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(connection, transaction, content.ContentKey, content.SourceSize, content.SourceModifiedUtc, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await ReplaceFtsBodiesAsync(
                connection,
                transaction,
                content.ContentKey,
                contentBody: content.Text,
                replaceContent: true,
                ocrBody: null,
                replaceOcr: false,
                cancellationToken).ConfigureAwait(false);
            await MarkEmbeddingDirtyAsync(connection, transaction, content.ContentKey, cancellationToken).ConfigureAwait(false);

            await UpsertContentDocumentAsync(
                connection,
                transaction,
                content.ContentKey,
                content.SourceSize,
                content.SourceModifiedUtc,
                content.ExtractorVersion,
                1,
                null,
                cancellationToken).ConfigureAwait(false);
            await ClearContentDirtyAsync(connection, transaction, content.ContentKey, content.SourceSize, content.SourceModifiedUtc, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<bool> MarkContentCurrentAsync(ContentIndexCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                UPDATE files SET content_needs_reindex = 0
                WHERE content_key = @key AND size = @size AND modified_utc_ticks = @modified;
                """;
            command.Parameters.AddWithValue("@key", candidate.ContentKey);
            command.Parameters.AddWithValue("@size", candidate.Size);
            command.Parameters.AddWithValue("@modified", candidate.ModifiedUtc.ToUniversalTime().Ticks);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<bool> RecordContentFailureAsync(
        ContentIndexCandidate candidate,
        string extractorVersion,
        string errorCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(connection, transaction, candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await ReplaceFtsBodiesAsync(
                connection,
                transaction,
                candidate.ContentKey,
                contentBody: string.Empty,
                replaceContent: true,
                ocrBody: null,
                replaceOcr: false,
                cancellationToken).ConfigureAwait(false);
            await MarkEmbeddingDirtyAsync(connection, transaction, candidate.ContentKey, cancellationToken).ConfigureAwait(false);
            await UpsertContentDocumentAsync(
                connection,
                transaction,
                candidate.ContentKey,
                candidate.Size,
                candidate.ModifiedUtc,
                extractorVersion,
                2,
                errorCode,
                cancellationToken).ConfigureAwait(false);
            await ClearContentDirtyAsync(connection, transaction, candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<int> CleanupOrphanedContentAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (SqliteCommand fts = connection.CreateCommand())
            {
                fts.Transaction = transaction;
                fts.CommandText = "DELETE FROM content_fts WHERE content_key NOT IN (SELECT content_key FROM files);";
                await fts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using SqliteCommand documents = connection.CreateCommand();
            documents.Transaction = transaction;
            documents.CommandText = "DELETE FROM content_documents WHERE content_key NOT IN (SELECT content_key FROM files);";
            int removed = await documents.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return removed;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IReadOnlyList<OcrIndexCandidate>> GetPendingOcrAsync(
        IReadOnlyCollection<string> supportedExtensions,
        string ocrVersion,
        int limit = 8,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supportedExtensions);
        ArgumentException.ThrowIfNullOrWhiteSpace(ocrVersion);
        if (supportedExtensions.Count == 0)
        {
            return [];
        }

        limit = Math.Clamp(limit, 1, 32);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var extensionParameters = new List<string>(supportedExtensions.Count);
        int parameterIndex = 0;
        foreach (string extension in supportedExtensions.Order(StringComparer.Ordinal))
        {
            string parameterName = $"@ocrExtension{parameterIndex++}";
            extensionParameters.Add(parameterName);
            command.Parameters.AddWithValue(parameterName, extension.ToUpperInvariant());
        }

        command.CommandText = $"""
            SELECT MIN(f.id), f.content_key, MIN(f.full_path), MIN(f.extension), MIN(f.size),
                MIN(f.modified_utc_ticks),
                CASE WHEN o.content_key IS NULL OR o.status <> 1
                    OR o.source_size <> MIN(f.size)
                    OR o.source_modified_utc_ticks <> MIN(f.modified_utc_ticks)
                    OR o.ocr_version <> @ocrVersion
                    THEN 1 ELSE 0 END AS requires_extraction
            FROM derived_index_candidates f
            LEFT JOIN ocr_documents o ON o.content_key = f.content_key
            LEFT JOIN content_documents d ON d.content_key = f.content_key
            LEFT JOIN content_fts x ON x.content_key = f.content_key
            WHERE f.is_directory = 0 AND f.ocr_needs_reindex = 1
              AND UPPER(f.extension) IN ({string.Join(",", extensionParameters)})
              AND (UPPER(f.extension) <> '.PDF'
                   OR (d.status = 1 AND length(trim(COALESCE(x.content_body, ''))) < 32))
            GROUP BY f.content_key
            ORDER BY MIN(f.modified_utc_ticks) DESC, MIN(f.id)
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@ocrVersion", ocrVersion);
        command.Parameters.AddWithValue("@limit", limit);

        var candidates = new List<OcrIndexCandidate>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            candidates.Add(new OcrIndexCandidate(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                new DateTime(reader.GetInt64(5), DateTimeKind.Utc),
                reader.GetBoolean(6)));
        }

        return candidates;
    }

    public async Task<bool> StoreExtractedOcrAsync(ExtractedOcrContent content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(connection, transaction, content.ContentKey, content.SourceSize, content.SourceModifiedUtc, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await ReplaceFtsBodiesAsync(
                connection,
                transaction,
                content.ContentKey,
                contentBody: null,
                replaceContent: false,
                ocrBody: content.Text,
                replaceOcr: true,
                cancellationToken).ConfigureAwait(false);
            await MarkEmbeddingDirtyAsync(connection, transaction, content.ContentKey, cancellationToken).ConfigureAwait(false);
            await UpsertOcrDocumentAsync(
                connection,
                transaction,
                content.ContentKey,
                content.SourceSize,
                content.SourceModifiedUtc,
                content.OcrVersion,
                status: 1,
                errorCode: null,
                content.PagesProcessed,
                cancellationToken).ConfigureAwait(false);
            await ClearOcrDirtyAsync(connection, transaction, content.ContentKey, content.SourceSize, content.SourceModifiedUtc, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<bool> MarkOcrCurrentAsync(OcrIndexCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                UPDATE files SET ocr_needs_reindex = 0
                WHERE content_key = @key AND size = @size AND modified_utc_ticks = @modified;
                """;
            command.Parameters.AddWithValue("@key", candidate.ContentKey);
            command.Parameters.AddWithValue("@size", candidate.Size);
            command.Parameters.AddWithValue("@modified", candidate.ModifiedUtc.ToUniversalTime().Ticks);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<bool> RecordOcrResultAsync(
        OcrIndexCandidate candidate,
        string ocrVersion,
        int status,
        string? errorCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(ocrVersion);
        if (status is < 2 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(status), "OCR terminal status must be failed (2) or skipped (3).");
        }

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(connection, transaction, candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await ReplaceFtsBodiesAsync(
                connection,
                transaction,
                candidate.ContentKey,
                contentBody: null,
                replaceContent: false,
                ocrBody: string.Empty,
                replaceOcr: true,
                cancellationToken).ConfigureAwait(false);
            await MarkEmbeddingDirtyAsync(connection, transaction, candidate.ContentKey, cancellationToken).ConfigureAwait(false);
            await UpsertOcrDocumentAsync(
                connection,
                transaction,
                candidate.ContentKey,
                candidate.Size,
                candidate.ModifiedUtc,
                ocrVersion,
                status,
                errorCode,
                pagesProcessed: 0,
                cancellationToken).ConfigureAwait(false);
            await ClearOcrDirtyAsync(connection, transaction, candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<int> CleanupOrphanedOcrAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (SqliteCommand fts = connection.CreateCommand())
            {
                fts.Transaction = transaction;
                fts.CommandText = "DELETE FROM content_fts WHERE content_key NOT IN (SELECT content_key FROM files);";
                await fts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using SqliteCommand documents = connection.CreateCommand();
            documents.Transaction = transaction;
            documents.CommandText = "DELETE FROM ocr_documents WHERE content_key NOT IN (SELECT content_key FROM files);";
            int removed = await documents.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return removed;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IReadOnlyList<SemanticIndexCandidate>> GetPendingSemanticAsync(
        string modelVersion,
        int limit = 8,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        limit = Math.Clamp(limit, 1, 32);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT MIN(f.id), f.content_key, MIN(f.full_path), MIN(f.size), MIN(f.modified_utc_ticks),
                trim(COALESCE(MAX(x.content_body), '') || char(10) || COALESCE(MAX(x.ocr_body), '')) AS source_text,
                MAX(s.source_text_hash),
                CASE WHEN s.content_key IS NULL OR s.status <> 1
                    OR s.source_size <> MIN(f.size)
                    OR s.source_modified_utc_ticks <> MIN(f.modified_utc_ticks)
                    OR s.model_version <> @modelVersion
                    THEN 1 ELSE 0 END AS requires_embedding
            FROM derived_index_candidates f
            LEFT JOIN content_fts x ON x.content_key = f.content_key
            LEFT JOIN semantic_documents s ON s.content_key = f.content_key
            WHERE f.is_directory = 0
              AND (f.embedding_needs_reindex = 1 OR s.model_version <> @modelVersion)
            GROUP BY f.content_key
            ORDER BY MIN(f.modified_utc_ticks) DESC, MIN(f.id)
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@modelVersion", modelVersion);
        command.Parameters.AddWithValue("@limit", limit);

        var candidates = new List<SemanticIndexCandidate>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            candidates.Add(new SemanticIndexCandidate(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                new DateTime(reader.GetInt64(4), DateTimeKind.Utc),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetBoolean(7)));
        }

        return candidates;
    }

    public async Task<SemanticStoreResult> StoreSemanticEmbeddingsAsync(
        SemanticEmbeddingDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(
                    connection,
                    transaction,
                    document.ContentKey,
                    document.SourceSize,
                    document.SourceModifiedUtc,
                    cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new SemanticStoreResult(false, [], []);
            }

            IReadOnlyList<long> removed = await ReadSemanticChunkIdsAsync(
                connection,
                transaction,
                document.ContentKey,
                cancellationToken).ConfigureAwait(false);
            await DeleteSemanticDocumentAsync(connection, transaction, document.ContentKey, cancellationToken).ConfigureAwait(false);
            await UpsertSemanticDocumentAsync(
                connection,
                transaction,
                document.ContentKey,
                document.SourceSize,
                document.SourceModifiedUtc,
                document.SourceTextHash,
                document.ModelVersion,
                status: 1,
                errorCode: null,
                cancellationToken).ConfigureAwait(false);

            var added = new List<StoredSemanticChunk>(document.Chunks.Count);
            foreach (SemanticChunkInput chunk in document.Chunks.OrderBy(static item => item.Ordinal))
            {
                await using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO semantic_chunks(
                        content_key, ordinal, start_character, end_character, chunk_text, embedding)
                    VALUES(@key, @ordinal, @start, @end, @text, @embedding)
                    RETURNING id;
                    """;
                insert.Parameters.AddWithValue("@key", document.ContentKey);
                insert.Parameters.AddWithValue("@ordinal", chunk.Ordinal);
                insert.Parameters.AddWithValue("@start", chunk.StartCharacter);
                insert.Parameters.AddWithValue("@end", chunk.EndCharacter);
                insert.Parameters.AddWithValue("@text", chunk.Text);
                insert.Parameters.Add("@embedding", SqliteType.Blob).Value = SerializeEmbedding(chunk.Embedding);
                long id = (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The semantic chunk id was not returned."));
                added.Add(new StoredSemanticChunk(id, document.ContentKey, chunk.Ordinal, chunk.Text, chunk.Embedding));
            }

            await ClearEmbeddingDirtyAsync(
                connection,
                transaction,
                document.ContentKey,
                document.SourceSize,
                document.SourceModifiedUtc,
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new SemanticStoreResult(true, removed, added);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<SemanticStoreResult> MarkSemanticCurrentAsync(
        SemanticIndexCandidate candidate,
        string modelVersion,
        string sourceTextHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(
                    connection,
                    transaction,
                    candidate.ContentKey,
                    candidate.Size,
                    candidate.ModifiedUtc,
                    cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new SemanticStoreResult(false, [], []);
            }

            IReadOnlyList<long> removed = [];
            if (string.IsNullOrWhiteSpace(candidate.SourceText))
            {
                removed = await ReadSemanticChunkIdsAsync(connection, transaction, candidate.ContentKey, cancellationToken).ConfigureAwait(false);
                await DeleteSemanticDocumentAsync(connection, transaction, candidate.ContentKey, cancellationToken).ConfigureAwait(false);
                await UpsertSemanticDocumentAsync(
                    connection,
                    transaction,
                    candidate.ContentKey,
                    candidate.Size,
                    candidate.ModifiedUtc,
                    sourceTextHash,
                    modelVersion,
                    status: 1,
                    errorCode: null,
                    cancellationToken).ConfigureAwait(false);
            }

            await ClearEmbeddingDirtyAsync(connection, transaction, candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new SemanticStoreResult(true, removed, []);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<SemanticStoreResult> RecordSemanticFailureAsync(
        SemanticIndexCandidate candidate,
        string modelVersion,
        string sourceTextHash,
        string errorCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(
                    connection,
                    transaction,
                    candidate.ContentKey,
                    candidate.Size,
                    candidate.ModifiedUtc,
                    cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new SemanticStoreResult(false, [], []);
            }

            IReadOnlyList<long> removed = await ReadSemanticChunkIdsAsync(connection, transaction, candidate.ContentKey, cancellationToken).ConfigureAwait(false);
            await DeleteSemanticDocumentAsync(connection, transaction, candidate.ContentKey, cancellationToken).ConfigureAwait(false);
            await UpsertSemanticDocumentAsync(
                connection,
                transaction,
                candidate.ContentKey,
                candidate.Size,
                candidate.ModifiedUtc,
                sourceTextHash,
                modelVersion,
                status: 2,
                errorCode,
                cancellationToken).ConfigureAwait(false);
            await ClearEmbeddingDirtyAsync(connection, transaction, candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new SemanticStoreResult(true, removed, []);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<int> CleanupOrphanedSemanticAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DELETE FROM semantic_documents WHERE content_key NOT IN (SELECT content_key FROM files);";
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IReadOnlyList<StoredSemanticChunk>> ReadSemanticChunksAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id, c.content_key, c.ordinal, c.chunk_text, c.embedding
            FROM semantic_chunks c
            JOIN semantic_documents d ON d.content_key = c.content_key
            WHERE d.status = 1
            ORDER BY c.id;
            """;
        var chunks = new List<StoredSemanticChunk>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            chunks.Add(new StoredSemanticChunk(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                DeserializeEmbedding((byte[])reader[4])));
        }

        return chunks;
    }

    public async Task<IReadOnlyList<SearchResult>> GetSemanticResultsAsync(
        IReadOnlyList<SemanticChunkMatch> matches,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Count == 0)
        {
            return [];
        }

        limit = Math.Clamp(limit, 1, 200);
        Dictionary<long, float> similarityByChunk = matches
            .GroupBy(static match => match.ChunkId)
            .ToDictionary(static group => group.Key, static group => group.Max(static match => match.Similarity));
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var parameters = new List<string>(similarityByChunk.Count);
        int index = 0;
        foreach (long chunkId in similarityByChunk.Keys)
        {
            string parameter = $"@chunk{index++}";
            parameters.Add(parameter);
            command.Parameters.AddWithValue(parameter, chunkId);
        }

        command.CommandText = $"""
            SELECT c.id, f.id, f.name, f.full_path, f.extension, f.size, f.modified_utc_ticks,
                f.is_directory, COALESCE(v.is_online, 1), c.chunk_text
            FROM semantic_chunks c
            JOIN semantic_documents d ON d.content_key = c.content_key AND d.status = 1
            JOIN files f ON f.content_key = c.content_key
            LEFT JOIN volumes v ON v.id = f.volume_id
            WHERE c.id IN ({string.Join(",", parameters)});
            """;

        var bestByFile = new Dictionary<long, (float Similarity, SearchResult Result)>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            long chunkId = reader.GetInt64(0);
            long fileId = reader.GetInt64(1);
            float similarity = similarityByChunk[chunkId];
            if (bestByFile.TryGetValue(fileId, out var existing) && existing.Similarity >= similarity)
            {
                continue;
            }

            bestByFile[fileId] = (similarity, new SearchResult(
                fileId,
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5),
                new DateTime(reader.GetInt64(6), DateTimeKind.Utc),
                reader.GetBoolean(7),
                20,
                !reader.GetBoolean(8),
                reader.GetString(9),
                SearchMatchKind.Semantic));
        }

        return bestByFile.Values
            .OrderByDescending(static item => item.Similarity)
            .ThenByDescending(static item => item.Result.ModifiedUtc)
            .Take(limit)
            .Select(static item => item.Result)
            .ToArray();
    }

    public async Task<IReadOnlyList<VisualIndexCandidate>> GetPendingVisualAsync(
        IReadOnlyCollection<string> supportedExtensions,
        string modelVersion,
        int limit = 8,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supportedExtensions);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        if (supportedExtensions.Count == 0) return [];
        limit = Math.Clamp(limit, 1, 32);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var extensionParameters = new List<string>(supportedExtensions.Count);
        int extensionIndex = 0;
        foreach (string extension in supportedExtensions.Select(static value => value.ToUpperInvariant()).Distinct(StringComparer.Ordinal))
        {
            string parameter = $"@visualExtension{extensionIndex++}";
            extensionParameters.Add(parameter);
            command.Parameters.AddWithValue(parameter, extension);
        }
        command.CommandText = $"""
            WITH candidates AS (
                SELECT f.id, f.content_key, f.full_path, f.size, f.modified_utc_ticks,
                    ROW_NUMBER() OVER (PARTITION BY f.content_key ORDER BY f.id) AS ordinal
                FROM derived_index_candidates f
                WHERE f.is_directory = 0 AND UPPER(f.extension) IN ({string.Join(",", extensionParameters)})
            )
            SELECT f.id, f.content_key, f.full_path, f.size, f.modified_utc_ticks
            FROM candidates f
            LEFT JOIN visual_documents v ON v.content_key = f.content_key
            WHERE f.ordinal = 1 AND (
                v.content_key IS NULL OR v.source_size <> f.size
                OR v.source_modified_utc_ticks <> f.modified_utc_ticks
                OR v.model_version <> @modelVersion)
            ORDER BY f.modified_utc_ticks DESC, f.id
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@modelVersion", modelVersion);
        command.Parameters.AddWithValue("@limit", limit);
        var candidates = new List<VisualIndexCandidate>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            candidates.Add(new VisualIndexCandidate(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), new DateTime(reader.GetInt64(4), DateTimeKind.Utc)));
        }
        return candidates;
    }

    public async Task<VisualStoreResult> StoreVisualEmbeddingAsync(VisualEmbeddingDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Embedding.Length != 768) throw new ArgumentException("Visual embedding has an invalid dimension.", nameof(document));
        return await StoreVisualResultAsync(document.ContentKey, document.SourceSize, document.SourceModifiedUtc,
            document.ModelVersion, document.Embedding, status: 1, errorCode: null, cancellationToken).ConfigureAwait(false);
    }

    public Task<VisualStoreResult> RecordVisualFailureAsync(
        VisualIndexCandidate candidate,
        string modelVersion,
        string errorCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        return StoreVisualResultAsync(candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, modelVersion,
            embedding: null, status: 2, errorCode, cancellationToken);
    }

    public async Task<int> CleanupOrphanedVisualAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DELETE FROM visual_documents WHERE content_key NOT IN (SELECT content_key FROM files);";
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writerGate.Release(); }
    }

    public async Task<IReadOnlyList<StoredVisualEmbedding>> ReadVisualEmbeddingsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id, content_key, embedding FROM visual_documents WHERE status = 1 ORDER BY id;";
        var embeddings = new List<StoredVisualEmbedding>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            embeddings.Add(new StoredVisualEmbedding(reader.GetInt64(0), reader.GetString(1), DeserializeEmbedding((byte[])reader[2])));
        return embeddings;
    }

    public async Task<IReadOnlyList<SearchResult>> GetVisualResultsAsync(
        IReadOnlyList<VisualEmbeddingMatch> matches,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Count == 0) return [];
        limit = Math.Clamp(limit, 1, 200);
        Dictionary<long, float> similarityById = matches.GroupBy(static item => item.EmbeddingId)
            .ToDictionary(static group => group.Key, static group => group.Max(static item => item.Similarity));
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var parameters = new List<string>(similarityById.Count);
        int index = 0;
        foreach (long id in similarityById.Keys)
        {
            string parameter = $"@visual{index++}"; parameters.Add(parameter); command.Parameters.AddWithValue(parameter, id);
        }
        command.CommandText = $"""
            SELECT d.id, f.id, f.name, f.full_path, f.extension, f.size, f.modified_utc_ticks,
                f.is_directory, COALESCE(v.is_online, 1)
            FROM visual_documents d
            JOIN files f ON f.content_key = d.content_key
            LEFT JOIN volumes v ON v.id = f.volume_id
            WHERE d.status = 1 AND d.id IN ({string.Join(",", parameters)});
            """;
        var results = new List<(float Similarity, SearchResult Result)>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            float similarity = similarityById[reader.GetInt64(0)];
            results.Add((similarity, new SearchResult(reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt64(5), new DateTime(reader.GetInt64(6), DateTimeKind.Utc),
                reader.GetBoolean(7), 30, !reader.GetBoolean(8), "Visual match", SearchMatchKind.Visual)));
        }
        return results.OrderByDescending(static item => item.Similarity).ThenByDescending(static item => item.Result.ModifiedUtc)
            .Take(limit).Select(static item => item.Result).ToArray();
    }

    public async Task<IReadOnlyList<FaceIndexCandidate>> GetPendingFacesAsync(
        IReadOnlyCollection<string> supportedExtensions,
        string modelVersion,
        IReadOnlyCollection<string> includedFolders,
        IReadOnlyCollection<string> excludedFolders,
        int limit = 8,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supportedExtensions);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        if (supportedExtensions.Count == 0) return [];
        limit = Math.Clamp(limit, 1, 32);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var parameters = new List<string>();
        int index = 0;
        foreach (string extension in supportedExtensions.Select(static item => item.ToUpperInvariant()).Distinct(StringComparer.Ordinal))
        {
            string parameter = $"@faceExtension{index++}";
            parameters.Add(parameter);
            command.Parameters.AddWithValue(parameter, extension);
        }
        command.CommandText = $"""
            WITH candidates AS (
                SELECT f.id, f.content_key, f.full_path, f.size, f.modified_utc_ticks,
                    ROW_NUMBER() OVER (PARTITION BY f.content_key ORDER BY f.id) AS ordinal
                FROM derived_index_candidates f
                WHERE f.is_directory = 0 AND UPPER(f.extension) IN ({string.Join(",", parameters)})
            )
            SELECT f.id, f.content_key, f.full_path, f.size, f.modified_utc_ticks
            FROM candidates f
            LEFT JOIN face_documents d ON d.content_key = f.content_key
            WHERE f.ordinal = 1 AND (
                d.content_key IS NULL OR d.source_size <> f.size
                OR d.source_modified_utc_ticks <> f.modified_utc_ticks
                OR d.model_version <> @modelVersion)
            ORDER BY f.modified_utc_ticks DESC, f.id
            LIMIT @candidateLimit;
            """;
        command.Parameters.AddWithValue("@modelVersion", modelVersion);
        command.Parameters.AddWithValue("@candidateLimit", Math.Clamp(limit * 20, limit, 640));
        string[] includes = includedFolders.Select(Path.GetFullPath).ToArray();
        string[] excludes = excludedFolders.Select(Path.GetFullPath).ToArray();
        var results = new List<FaceIndexCandidate>(limit);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (results.Count < limit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string path = reader.GetString(2);
            if (includes.Length > 0 && !includes.Any(folder => IsPathWithin(path, folder))) continue;
            if (excludes.Any(folder => IsPathWithin(path, folder))) continue;
            results.Add(new FaceIndexCandidate(reader.GetInt64(0), reader.GetString(1), path, reader.GetInt64(3),
                new DateTime(reader.GetInt64(4), DateTimeKind.Utc)));
        }
        return results;
    }

    public Task<FaceStoreResult> StoreFaceEmbeddingsAsync(FaceEmbeddingDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Faces.Count > 256) throw new ArgumentException("An image contains too many detected faces.", nameof(document));
        foreach (DetectedFaceEmbedding face in document.Faces)
        {
            if (face.Embedding.Length != 256 || face.Embedding.Any(static value => !float.IsFinite(value)))
                throw new ArgumentException("A face embedding is invalid.", nameof(document));
        }
        return StoreFaceResultAsync(document.ContentKey, document.SourceSize, document.SourceModifiedUtc,
            document.ModelVersion, document.Faces, status: 1, errorCode: null, cancellationToken);
    }

    public Task<FaceStoreResult> RecordFaceFailureAsync(FaceIndexCandidate candidate, string modelVersion, string errorCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        return StoreFaceResultAsync(candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, modelVersion, [], 2,
            LimitErrorCode(errorCode), cancellationToken);
    }

    public async Task<int> CleanupOrphanedFacesAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DELETE FROM face_documents WHERE content_key NOT IN (SELECT content_key FROM files);";
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writerGate.Release(); }
    }

    public async Task<IReadOnlyList<StoredFaceEmbedding>> ReadFaceEmbeddingsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.document_id, d.content_key, f.ordinal, f.bound_x, f.bound_y,
                f.bound_width, f.bound_height, f.confidence, f.embedding
            FROM face_embeddings f JOIN face_documents d ON d.id = f.document_id
            WHERE d.status = 1 ORDER BY f.id;
            """;
        var results = new List<StoredFaceEmbedding>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) results.Add(ReadStoredFace(reader));
        return results;
    }

    public async Task<IReadOnlyList<StoredFaceEmbedding>> GetFacesForFileAsync(long fileId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.id, e.document_id, d.content_key, e.ordinal, e.bound_x, e.bound_y,
                e.bound_width, e.bound_height, e.confidence, e.embedding
            FROM files f JOIN face_documents d ON d.content_key = f.content_key AND d.status = 1
            JOIN face_embeddings e ON e.document_id = d.id WHERE f.id = @fileId ORDER BY e.ordinal;
            """;
        command.Parameters.AddWithValue("@fileId", fileId);
        var results = new List<StoredFaceEmbedding>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) results.Add(ReadStoredFace(reader));
        return results;
    }

    public async Task<IReadOnlyList<FaceSearchResult>> GetFaceResultsAsync(IReadOnlyList<FaceEmbeddingMatch> matches,
        int limit = 100, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Count == 0) return [];
        limit = Math.Clamp(limit, 1, 200);
        Dictionary<long, float> scores = matches.GroupBy(static item => item.FaceId)
            .ToDictionary(static group => group.Key, static group => group.Max(static item => item.Similarity));
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var ids = new List<string>();
        int parameterIndex = 0;
        foreach (long id in scores.Keys)
        {
            string parameter = $"@face{parameterIndex++}";
            ids.Add(parameter); command.Parameters.AddWithValue(parameter, id);
        }
        command.CommandText = $"""
            SELECT e.id, e.bound_x, e.bound_y, e.bound_width, e.bound_height,
                f.id, f.name, f.full_path, f.extension, f.size, f.modified_utc_ticks,
                f.is_directory, COALESCE(v.is_online, 1)
            FROM face_embeddings e JOIN face_documents d ON d.id = e.document_id AND d.status = 1
            JOIN files f ON f.content_key = d.content_key
            LEFT JOIN volumes v ON v.id = f.volume_id
            WHERE e.id IN ({string.Join(",", ids)});
            """;
        var best = new Dictionary<long, FaceSearchResult>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            long faceId = reader.GetInt64(0); long fileId = reader.GetInt64(5); float score = scores[faceId];
            if (best.TryGetValue(fileId, out FaceSearchResult? existing) && existing.Similarity >= score) continue;
            var bounds = new FaceBounds(reader.GetFloat(1), reader.GetFloat(2), reader.GetFloat(3), reader.GetFloat(4));
            var file = new SearchResult(fileId, reader.GetString(6), reader.GetString(7), reader.GetString(8),
                reader.GetInt64(9), new DateTime(reader.GetInt64(10), DateTimeKind.Utc), reader.GetBoolean(11), 35,
                !reader.GetBoolean(12), "Possible face match", SearchMatchKind.Visual);
            best[fileId] = new FaceSearchResult(file, faceId, bounds, score);
        }
        return best.Values.OrderByDescending(static item => item.Similarity).ThenByDescending(static item => item.File.ModifiedUtc)
            .Take(limit).ToArray();
    }

    public async Task DeleteAllFaceDataAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, "DELETE FROM people_clusters; DELETE FROM face_documents;", cancellationToken).ConfigureAwait(false);
        }
        finally { _writerGate.Release(); }
    }

    public async Task<IReadOnlyList<PeopleCluster>> GetPeopleClustersAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id, c.user_label, COUNT(m.face_id), COUNT(DISTINCT e.document_id), GROUP_CONCAT(m.face_id)
            FROM people_clusters c JOIN face_cluster_members m ON m.cluster_id = c.id
            JOIN face_embeddings e ON e.id = m.face_id
            GROUP BY c.id, c.user_label ORDER BY COUNT(DISTINCT e.document_id) DESC, c.id;
            """;
        var clusters = new List<PeopleCluster>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        int ordinal = 1;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            long id = reader.GetInt64(0);
            long[] faceIds = reader.GetString(4).Split(',').Select(static value => long.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            clusters.Add(new PeopleCluster(id, $"Person {ordinal++}", reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetInt32(2), reader.GetInt32(3), faceIds));
        }
        return clusters;
    }

    public async Task ReplacePeopleClustersAsync(IReadOnlyList<PeopleClusterUpdate> clusters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clusters);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var labels = new Dictionary<long, string?>();
            await using (SqliteCommand read = connection.CreateCommand())
            {
                read.CommandText = "SELECT id, user_label FROM people_clusters;";
                await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) labels[reader.GetInt64(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (SqliteCommand clear = connection.CreateCommand())
            { clear.Transaction = transaction; clear.CommandText = "DELETE FROM people_clusters;"; await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false); }
            foreach (PeopleClusterUpdate cluster in clusters.Where(static item => item.FaceIds.Count > 0))
            {
                long clusterId;
                await using (SqliteCommand insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = "INSERT INTO people_clusters(user_label, created_utc_ticks) VALUES(@label, @created) RETURNING id;";
                    string? label = cluster.PreviousClusterId is long oldId ? labels.GetValueOrDefault(oldId) : null;
                    insert.Parameters.AddWithValue("@label", (object?)label ?? DBNull.Value);
                    insert.Parameters.AddWithValue("@created", DateTime.UtcNow.Ticks);
                    clusterId = (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                }
                foreach (long faceId in cluster.FaceIds.Distinct())
                {
                    await using SqliteCommand member = connection.CreateCommand();
                    member.Transaction = transaction;
                    member.CommandText = "INSERT OR IGNORE INTO face_cluster_members(face_id, cluster_id) VALUES(@face, @cluster);";
                    member.Parameters.AddWithValue("@face", faceId); member.Parameters.AddWithValue("@cluster", clusterId);
                    await member.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writerGate.Release(); }
    }

    public async Task SetPeopleClusterLabelAsync(long clusterId, string? label, CancellationToken cancellationToken = default)
    {
        string? normalized = string.IsNullOrWhiteSpace(label) ? null : label.Trim()[..Math.Min(label.Trim().Length, 100)];
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE people_clusters SET user_label = @label WHERE id = @id;";
            command.Parameters.AddWithValue("@label", (object?)normalized ?? DBNull.Value); command.Parameters.AddWithValue("@id", clusterId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writerGate.Release(); }
    }

    public async Task ClearPeopleClusterLabelsAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false); await ExecuteAsync(connection, "UPDATE people_clusters SET user_label = NULL;", cancellationToken).ConfigureAwait(false); }
        finally { _writerGate.Release(); }
    }

    public async Task<IReadOnlyList<MediaIndexCandidate>> GetPendingMediaAsync(
        IReadOnlyCollection<string> supportedExtensions,
        string modelVersion,
        int limit = 4,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supportedExtensions);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        if (supportedExtensions.Count == 0) return [];
        limit = Math.Clamp(limit, 1, 16);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        var parameters = new List<string>(supportedExtensions.Count);
        int index = 0;
        foreach (string extension in supportedExtensions.Select(static value => value.ToUpperInvariant()).Distinct(StringComparer.Ordinal))
        {
            string parameter = $"@mediaExtension{index++}";
            parameters.Add(parameter);
            command.Parameters.AddWithValue(parameter, extension);
        }
        command.CommandText = $"""
            WITH candidates AS (
                SELECT f.id, f.content_key, f.full_path, f.size, f.modified_utc_ticks,
                    ROW_NUMBER() OVER (PARTITION BY f.content_key ORDER BY f.id) AS ordinal
                FROM derived_index_candidates f
                WHERE f.is_directory = 0 AND UPPER(f.extension) IN ({string.Join(",", parameters)})
            )
            SELECT f.id, f.content_key, f.full_path, f.size, f.modified_utc_ticks
            FROM candidates f
            LEFT JOIN media_documents m ON m.content_key = f.content_key
            WHERE f.ordinal = 1 AND (
                m.content_key IS NULL OR m.source_size <> f.size
                OR m.source_modified_utc_ticks <> f.modified_utc_ticks
                OR m.model_version <> @modelVersion)
            ORDER BY f.modified_utc_ticks DESC, f.id
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@modelVersion", modelVersion);
        command.Parameters.AddWithValue("@limit", limit);
        var candidates = new List<MediaIndexCandidate>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            candidates.Add(new MediaIndexCandidate(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), new DateTime(reader.GetInt64(4), DateTimeKind.Utc)));
        return candidates;
    }

    public Task<bool> StoreMediaTranscriptAsync(MediaTranscriptDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Segments.Count > 20_000) throw new ArgumentException("Media transcript has too many segments.", nameof(document));
        return StoreMediaResultAsync(document.ContentKey, document.SourceSize, document.SourceModifiedUtc,
            document.ModelVersion, document.Duration, document.Segments, status: 1, errorCode: null, cancellationToken);
    }

    public Task<bool> RecordMediaFailureAsync(MediaIndexCandidate candidate, string modelVersion, string errorCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        return StoreMediaResultAsync(candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, modelVersion,
            TimeSpan.Zero, [], status: 2, errorCode, cancellationToken);
    }

    public async Task<int> CleanupOrphanedMediaAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (SqliteCommand fts = connection.CreateCommand())
            {
                fts.Transaction = transaction;
                fts.CommandText = "DELETE FROM media_fts WHERE content_key NOT IN (SELECT content_key FROM files);";
                await fts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            int deleted;
            await using (SqliteCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM media_documents WHERE content_key NOT IN (SELECT content_key FROM files);";
                deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }
        finally { _writerGate.Release(); }
    }

    public async Task<IReadOnlyList<SearchResult>> SearchMediaAsync(string query, int limit = 100,
        CancellationToken cancellationToken = default)
    {
        string ftsQuery = BuildFtsQuery(query);
        if (ftsQuery.Length == 0) return [];
        limit = Math.Clamp(limit, 1, 200);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.name, f.full_path, f.extension, f.size, f.modified_utc_ticks,
                f.is_directory, COALESCE(v.is_online, 1), media_fts.start_ms,
                snippet(media_fts, 4, @matchStart, @matchEnd, ' … ', 18)
            FROM media_fts
            JOIN media_documents d ON d.content_key = media_fts.content_key AND d.status = 1
            JOIN files f ON f.content_key = media_fts.content_key
            LEFT JOIN volumes v ON v.id = f.volume_id
            WHERE media_fts MATCH @ftsQuery
            ORDER BY bm25(media_fts), CAST(media_fts.start_ms AS INTEGER), f.modified_utc_ticks DESC
            LIMIT @candidateLimit;
            """;
        command.Parameters.AddWithValue("@ftsQuery", ftsQuery);
        command.Parameters.AddWithValue("@candidateLimit", Math.Clamp(limit * 4, limit, 800));
        command.Parameters.AddWithValue("@matchStart", SearchSnippetMarkers.MatchStart.ToString());
        command.Parameters.AddWithValue("@matchEnd", SearchSnippetMarkers.MatchEnd.ToString());
        var results = new List<SearchResult>(limit);
        var seen = new HashSet<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (results.Count < limit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            long id = reader.GetInt64(0);
            if (!seen.Add(id)) continue;
            long startMilliseconds = reader.GetInt64(8);
            string snippet = $"{FormatMediaTimestamp(startMilliseconds)} · {reader.GetString(9)}";
            results.Add(new SearchResult(id, reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), new DateTime(reader.GetInt64(5), DateTimeKind.Utc), reader.GetBoolean(6), 12,
                !reader.GetBoolean(7), snippet, SearchMatchKind.Media, TimeSpan.FromMilliseconds(startMilliseconds)));
        }
        return results;
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 200, CancellationToken cancellationToken = default)
    {
        string normalizedQuery = PathNormalizer.NormalizeSearchText(query);
        if (normalizedQuery.Length == 0)
        {
            return [];
        }

        limit = Math.Clamp(limit, 1, 500);
        string escaped = EscapeLike(normalizedQuery);
        string prefixEnd = normalizedQuery + char.ConvertFromUtf32(0x10FFFF);
        bool includeContains = normalizedQuery.Length >= 3;
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            WITH candidate_ids AS (
                SELECT id
                FROM files
                WHERE normalized_name >= @query AND normalized_name < @prefixEnd
                UNION
                SELECT rowid
                FROM file_fts
                WHERE @includeContains = 1 AND file_fts MATCH @fileFtsQuery
                LIMIT @candidateLimit
            )
            SELECT f.id, f.name, f.full_path, f.extension, f.size, f.modified_utc_ticks, f.is_directory,
                COALESCE(v.is_online, 1) AS volume_online,
                CASE
                    WHEN normalized_name = @query THEN 0
                    WHEN normalized_name LIKE @prefix ESCAPE '!' THEN 1
                    WHEN normalized_name LIKE @contains ESCAPE '!' THEN 2
                    ELSE 3
                END AS match_rank
            FROM files f
            JOIN candidate_ids c ON c.id = f.id
            LEFT JOIN volumes v ON v.id = f.volume_id
            ORDER BY match_rank, f.is_directory, length(f.name), f.modified_utc_ticks DESC
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@query", normalizedQuery);
        command.Parameters.AddWithValue("@prefixEnd", prefixEnd);
        command.Parameters.AddWithValue("@prefix", escaped + "%");
        command.Parameters.AddWithValue("@contains", "%" + escaped + "%");
        command.Parameters.AddWithValue("@includeContains", includeContains ? 1 : 0);
        command.Parameters.AddWithValue("@fileFtsQuery", includeContains ? QuoteFtsPhrase(normalizedQuery) : "__disabled__");
        command.Parameters.AddWithValue("@candidateLimit", Math.Clamp(limit * 10, limit, 5_000));
        command.Parameters.AddWithValue("@limit", limit);

        var results = new List<SearchResult>();
        var seen = new HashSet<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var result = new SearchResult(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                new DateTime(reader.GetInt64(5), DateTimeKind.Utc),
                reader.GetBoolean(6),
                reader.GetInt32(8),
                !reader.GetBoolean(7));
            results.Add(result);
            seen.Add(result.Id);
        }

        await reader.DisposeAsync().ConfigureAwait(false);

        string ftsQuery = BuildFtsQuery(query);
        if (results.Count < limit && ftsQuery.Length > 0)
        {
            await using SqliteCommand contentCommand = connection.CreateCommand();
            contentCommand.CommandText = """
                SELECT f.id, f.name, f.full_path, f.extension, f.size, f.modified_utc_ticks, f.is_directory,
                    COALESCE(v.is_online, 1) AS volume_online,
                    snippet(content_fts, -1, @matchStart, @matchEnd, ' … ', 18) AS content_snippet,
                    CASE WHEN instr(highlight(content_fts, 2, @matchStart, @matchEnd), @matchStart) > 0
                        THEN 1 ELSE 0 END AS is_ocr_match
                FROM content_fts
                JOIN files f ON f.content_key = content_fts.content_key
                LEFT JOIN volumes v ON v.id = f.volume_id
                WHERE content_fts MATCH @ftsQuery
                ORDER BY bm25(content_fts),
                    CASE WHEN f.extension IN ('.TXT', '.MD', '.MARKDOWN') THEN 0
                         WHEN f.extension IN ('.DOCX', '.XLSX', '.PPTX') THEN 1
                         WHEN f.extension = '.PDF' THEN 2 ELSE 3 END,
                    f.modified_utc_ticks DESC
                LIMIT @contentLimit;
                """;
            contentCommand.Parameters.AddWithValue("@ftsQuery", ftsQuery);
            contentCommand.Parameters.AddWithValue("@contentLimit", limit);
            contentCommand.Parameters.AddWithValue("@matchStart", SearchSnippetMarkers.MatchStart.ToString());
            contentCommand.Parameters.AddWithValue("@matchEnd", SearchSnippetMarkers.MatchEnd.ToString());
            await using SqliteDataReader contentReader = await contentCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (results.Count < limit && await contentReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = contentReader.GetInt64(0);
                if (!seen.Add(id))
                {
                    continue;
                }

                results.Add(new SearchResult(
                    id,
                    contentReader.GetString(1),
                    contentReader.GetString(2),
                    contentReader.GetString(3),
                    contentReader.GetInt64(4),
                    new DateTime(contentReader.GetInt64(5), DateTimeKind.Utc),
                    contentReader.GetBoolean(6),
                    10,
                    !contentReader.GetBoolean(7),
                    contentReader.GetString(8),
                    contentReader.GetBoolean(9) ? SearchMatchKind.Ocr : SearchMatchKind.Content));
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<SmartCollectionSummary>> GetSmartCollectionSummariesAsync(
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        var summaries = new List<SmartCollectionSummary>();
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (SmartCollectionKind kind in Enum.GetValues<SmartCollectionKind>())
        {
            if (kind == SmartCollectionKind.Duplicates)
            {
                await using SqliteCommand duplicates = connection.CreateCommand();
                duplicates.CommandText = """
                    WITH current_physical AS (
                        SELECT f.content_key, f.size, f.modified_utc_ticks
                        FROM files f
                        JOIN duplicate_hashes h ON h.content_key = f.content_key
                            AND h.source_size = f.size
                            AND h.source_modified_utc_ticks = f.modified_utc_ticks
                            AND h.status = 2 AND h.full_hash IS NOT NULL
                        WHERE f.is_directory = 0
                        GROUP BY f.content_key, f.size, f.modified_utc_ticks
                    ), exact_groups AS (
                        SELECT h.source_size, COUNT(*) AS physical_count
                        FROM duplicate_hashes h
                        JOIN current_physical p ON p.content_key = h.content_key
                        GROUP BY h.full_hash, h.source_size
                        HAVING COUNT(*) > 1
                    )
                    SELECT COALESCE(SUM(physical_count), 0),
                        COALESCE(SUM(source_size * physical_count), 0),
                        COALESCE(SUM(source_size * (physical_count - 1)), 0)
                    FROM exact_groups;
                    """;
                await using SqliteDataReader duplicateReader = await duplicates.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await duplicateReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                summaries.Add(new SmartCollectionSummary(
                    kind,
                    duplicateReader.GetInt64(0),
                    duplicateReader.GetInt64(1),
                    duplicateReader.GetInt64(2)));
                continue;
            }

            if (kind is SmartCollectionKind.LargeFiles or SmartCollectionKind.OldLargeFiles)
            {
                await using SqliteCommand storage = connection.CreateCommand();
                storage.CommandText = $"""
                    {BuildFolderRollupCte()}
                    SELECT COUNT(*), COALESCE(SUM(item_size), 0)
                    FROM storage_items
                    WHERE item_size >= @minimumBytes
                      AND (@oldTicks = 0 OR modified_utc_ticks < @oldTicks);
                    """;
                storage.Parameters.AddWithValue(
                    "@minimumBytes",
                    kind == SmartCollectionKind.LargeFiles ? 1L * 1024 * 1024 * 1024 : 500L * 1024 * 1024);
                storage.Parameters.AddWithValue(
                    "@oldTicks",
                    kind == SmartCollectionKind.OldLargeFiles ? utcNow.ToUniversalTime().AddDays(-365).Ticks : 0L);
                await using SqliteDataReader storageReader = await storage.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await storageReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                summaries.Add(new SmartCollectionSummary(kind, storageReader.GetInt64(0), storageReader.GetInt64(1)));
                continue;
            }

            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT COUNT(*), COALESCE(SUM(CASE WHEN f.is_directory = 0 THEN f.size ELSE 0 END), 0)
                FROM files f
                LEFT JOIN volumes v ON v.id = f.volume_id
                WHERE {BuildCollectionPredicate(kind)};
                """;
            AddCollectionParameters(command, utcNow);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            summaries.Add(new SmartCollectionSummary(kind, reader.GetInt64(0), reader.GetInt64(1)));
        }

        return summaries;
    }

    public async Task<IReadOnlyList<SearchResult>> GetSmartCollectionResultsAsync(
        SmartCollectionKind kind,
        string? query = null,
        int limit = 500,
        DateTime? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        if (kind == SmartCollectionKind.Duplicates)
        {
            string normalizedDuplicateQuery = PathNormalizer.NormalizeSearchText(query ?? string.Empty);
            IReadOnlyList<DuplicateGroup> groups = await GetDuplicateGroupsAsync(limit, cancellationToken).ConfigureAwait(false);
            return groups
                .SelectMany(group => group.Locations.Select(location => location with
                {
                    Snippet = $"Exact duplicate · {group.PhysicalCopyCount:N0} physical copies · {FormatByteCount(group.ReclaimableBytes)} reclaimable",
                    MatchKind = SearchMatchKind.Metadata,
                }))
                .Where(result => normalizedDuplicateQuery.Length == 0
                    || PathNormalizer.NormalizeSearchText(result.Name).Contains(normalizedDuplicateQuery, StringComparison.Ordinal)
                    || PathNormalizer.NormalizeSearchText(result.FullPath).Contains(normalizedDuplicateQuery, StringComparison.Ordinal))
                .Take(Math.Clamp(limit, 1, 2_000))
                .ToArray();
        }

        if (kind is SmartCollectionKind.LargeFiles or SmartCollectionKind.OldLargeFiles)
        {
            return await GetLargeStorageResultsAsync(
                kind,
                query,
                limit,
                utcNow ?? DateTime.UtcNow,
                cancellationToken).ConfigureAwait(false);
        }

        string normalizedQuery = PathNormalizer.NormalizeSearchText(query ?? string.Empty);
        string escapedQuery = EscapeLike(normalizedQuery);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT f.id, f.name, f.full_path, f.extension, f.size, f.modified_utc_ticks, f.is_directory,
                COALESCE(v.is_online, 1) AS volume_online
            FROM files f
            LEFT JOIN volumes v ON v.id = f.volume_id
            WHERE {BuildCollectionPredicate(kind)}
              AND (@query = '' OR f.normalized_name LIKE @contains ESCAPE '!' OR f.normalized_path LIKE @contains ESCAPE '!')
            ORDER BY
                CASE WHEN @query <> '' AND f.normalized_name = @query THEN 0
                     WHEN @query <> '' AND f.normalized_name LIKE @prefix ESCAPE '!' THEN 1 ELSE 2 END,
                CASE WHEN @kind IN (@largeKind, @oldLargeKind) THEN -f.size ELSE -f.modified_utc_ticks END,
                f.normalized_path
            LIMIT @limit;
            """;
        AddCollectionParameters(command, utcNow ?? DateTime.UtcNow);
        command.Parameters.AddWithValue("@query", normalizedQuery);
        command.Parameters.AddWithValue("@contains", "%" + escapedQuery + "%");
        command.Parameters.AddWithValue("@prefix", escapedQuery + "%");
        command.Parameters.AddWithValue("@kind", (int)kind);
        command.Parameters.AddWithValue("@largeKind", (int)SmartCollectionKind.LargeFiles);
        command.Parameters.AddWithValue("@oldLargeKind", (int)SmartCollectionKind.OldLargeFiles);
        command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 2_000));

        var results = new List<SearchResult>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new SearchResult(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                new DateTime(reader.GetInt64(5), DateTimeKind.Utc),
                reader.GetBoolean(6),
                0,
                !reader.GetBoolean(7)));
        }

        return results;
    }

    public async Task<IReadOnlyList<DuplicateHashCandidate>> GetPendingDuplicateHashesAsync(
        DuplicateHashKind hashKind,
        int limit = 8,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = hashKind == DuplicateHashKind.Quick
            ? """
                WITH physical AS (
                    SELECT f.content_key, MIN(f.full_path) AS full_path, f.size, f.modified_utc_ticks
                    FROM derived_index_candidates f
                    LEFT JOIN volumes v ON v.id = f.volume_id
                    WHERE f.is_directory = 0 AND f.size > 0 AND f.content_key IS NOT NULL
                      AND COALESCE(v.is_online, 1) = 1
                    GROUP BY f.content_key, f.size, f.modified_utc_ticks
                ), candidate_sizes AS (
                    SELECT size FROM physical GROUP BY size HAVING COUNT(*) > 1
                )
                SELECT p.content_key, p.full_path, p.size, p.modified_utc_ticks
                FROM physical p
                JOIN candidate_sizes s ON s.size = p.size
                LEFT JOIN duplicate_hashes h ON h.content_key = p.content_key
                WHERE h.content_key IS NULL
                   OR h.source_size <> p.size
                   OR h.source_modified_utc_ticks <> p.modified_utc_ticks
                ORDER BY p.size, p.content_key
                LIMIT @limit;
                """
            : """
                WITH physical AS (
                    SELECT f.content_key, MIN(f.full_path) AS full_path, f.size, f.modified_utc_ticks
                    FROM derived_index_candidates f
                    LEFT JOIN volumes v ON v.id = f.volume_id
                    WHERE f.is_directory = 0 AND f.size > 0 AND f.content_key IS NOT NULL
                      AND COALESCE(v.is_online, 1) = 1
                    GROUP BY f.content_key, f.size, f.modified_utc_ticks
                ), quick_groups AS (
                    SELECT h.source_size, h.quick_hash
                    FROM duplicate_hashes h
                    JOIN physical p ON p.content_key = h.content_key
                        AND p.size = h.source_size
                        AND p.modified_utc_ticks = h.source_modified_utc_ticks
                    WHERE h.status IN (1, 2) AND h.quick_hash IS NOT NULL
                    GROUP BY h.source_size, h.quick_hash
                    HAVING COUNT(*) > 1
                )
                SELECT p.content_key, p.full_path, p.size, p.modified_utc_ticks
                FROM physical p
                JOIN duplicate_hashes h ON h.content_key = p.content_key
                    AND h.source_size = p.size
                    AND h.source_modified_utc_ticks = p.modified_utc_ticks
                JOIN quick_groups q ON q.source_size = h.source_size AND q.quick_hash = h.quick_hash
                WHERE h.status = 1 AND h.full_hash IS NULL
                ORDER BY p.size, h.quick_hash, p.content_key
                LIMIT @limit;
                """;
        command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 128));
        var candidates = new List<DuplicateHashCandidate>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            candidates.Add(new DuplicateHashCandidate(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                new DateTime(reader.GetInt64(3), DateTimeKind.Utc),
                hashKind));
        }

        return candidates;
    }

    public async Task<bool> StoreDuplicateHashAsync(
        DuplicateHashResult result,
        CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = result.HashKind == DuplicateHashKind.Quick
                ? """
                    INSERT INTO duplicate_hashes(
                        content_key, source_size, source_modified_utc_ticks, quick_hash,
                        full_hash, processed_utc_ticks, status, error_code)
                    SELECT @key, @size, @modified, @hash, NULL, @processed, 1, NULL
                    WHERE EXISTS (
                        SELECT 1 FROM files WHERE content_key = @key AND size = @size
                            AND modified_utc_ticks = @modified AND is_directory = 0)
                    ON CONFLICT(content_key) DO UPDATE SET
                        source_size = excluded.source_size,
                        source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                        quick_hash = excluded.quick_hash,
                        full_hash = CASE
                            WHEN duplicate_hashes.source_size = excluded.source_size
                             AND duplicate_hashes.source_modified_utc_ticks = excluded.source_modified_utc_ticks
                             AND duplicate_hashes.quick_hash = excluded.quick_hash
                            THEN duplicate_hashes.full_hash ELSE NULL END,
                        processed_utc_ticks = excluded.processed_utc_ticks,
                        status = CASE
                            WHEN duplicate_hashes.source_size = excluded.source_size
                             AND duplicate_hashes.source_modified_utc_ticks = excluded.source_modified_utc_ticks
                             AND duplicate_hashes.quick_hash = excluded.quick_hash
                             AND duplicate_hashes.full_hash IS NOT NULL THEN 2 ELSE 1 END,
                        error_code = NULL;
                    """
                : """
                    UPDATE duplicate_hashes SET
                        full_hash = @hash, processed_utc_ticks = @processed, status = 2, error_code = NULL
                    WHERE content_key = @key AND source_size = @size
                      AND source_modified_utc_ticks = @modified AND quick_hash IS NOT NULL
                      AND EXISTS (
                          SELECT 1 FROM files WHERE content_key = @key AND size = @size
                              AND modified_utc_ticks = @modified AND is_directory = 0);
                    """;
            BindDuplicateHash(command, result.ContentKey, result.SourceSize, result.SourceModifiedUtc, result.Hash, result.ProcessedUtc);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<bool> RecordDuplicateHashFailureAsync(
        DuplicateHashCandidate candidate,
        string errorCode,
        CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = candidate.HashKind == DuplicateHashKind.Quick
                ? """
                    INSERT INTO duplicate_hashes(
                        content_key, source_size, source_modified_utc_ticks, quick_hash,
                        full_hash, processed_utc_ticks, status, error_code)
                    VALUES(@key, @size, @modified, NULL, NULL, @processed, -1, @error)
                    ON CONFLICT(content_key) DO UPDATE SET
                        source_size = excluded.source_size,
                        source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                        quick_hash = NULL, full_hash = NULL,
                        processed_utc_ticks = excluded.processed_utc_ticks,
                        status = -1, error_code = excluded.error_code;
                    """
                : """
                    UPDATE duplicate_hashes SET status = -2, processed_utc_ticks = @processed, error_code = @error
                    WHERE content_key = @key AND source_size = @size
                      AND source_modified_utc_ticks = @modified;
                    """;
            command.Parameters.AddWithValue("@key", candidate.ContentKey);
            command.Parameters.AddWithValue("@size", candidate.Size);
            command.Parameters.AddWithValue("@modified", candidate.ModifiedUtc.ToUniversalTime().Ticks);
            command.Parameters.AddWithValue("@processed", DateTime.UtcNow.Ticks);
            command.Parameters.AddWithValue("@error", LimitErrorCode(errorCode));
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<int> CleanupOrphanedDuplicateHashesAsync(CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DELETE FROM duplicate_hashes WHERE NOT EXISTS (SELECT 1 FROM files f WHERE f.content_key = duplicate_hashes.content_key);";
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public async Task<IReadOnlyList<DuplicateGroup>> GetDuplicateGroupsAsync(
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            WITH current_physical AS (
                SELECT f.content_key, f.size, f.modified_utc_ticks
                FROM files f
                JOIN duplicate_hashes h ON h.content_key = f.content_key
                    AND h.source_size = f.size
                    AND h.source_modified_utc_ticks = f.modified_utc_ticks
                    AND h.status = 2 AND h.full_hash IS NOT NULL
                WHERE f.is_directory = 0
                GROUP BY f.content_key, f.size, f.modified_utc_ticks
            ), duplicate_groups AS (
                SELECT h.full_hash, h.source_size, COUNT(*) AS physical_count
                FROM duplicate_hashes h
                JOIN current_physical p ON p.content_key = h.content_key
                GROUP BY h.full_hash, h.source_size
                HAVING COUNT(*) > 1
                ORDER BY h.source_size * (COUNT(*) - 1) DESC, h.full_hash
                LIMIT @limit
            )
            SELECT g.full_hash, g.source_size, g.physical_count,
                f.id, f.name, f.full_path, f.extension, f.modified_utc_ticks,
                COALESCE(v.is_online, 1) AS volume_online
            FROM duplicate_groups g
            JOIN duplicate_hashes h ON h.full_hash = g.full_hash AND h.source_size = g.source_size
            JOIN files f ON f.content_key = h.content_key
                AND f.size = h.source_size
                AND f.modified_utc_ticks = h.source_modified_utc_ticks
            LEFT JOIN volumes v ON v.id = f.volume_id
            ORDER BY g.source_size * (g.physical_count - 1) DESC, g.full_hash, f.normalized_path;
            """;
        command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 10_000));

        var builders = new Dictionary<string, (long Size, int Copies, List<SearchResult> Locations)>(StringComparer.Ordinal);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string hash = reader.GetString(0);
            if (!builders.TryGetValue(hash, out var group))
            {
                group = (reader.GetInt64(1), reader.GetInt32(2), []);
            }

            group.Locations.Add(new SearchResult(
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                group.Size,
                new DateTime(reader.GetInt64(7), DateTimeKind.Utc),
                false,
                0,
                !reader.GetBoolean(8)));
            builders[hash] = group;
        }

        return builders.Select(pair => new DuplicateGroup(
                pair.Key,
                pair.Value.Size,
                pair.Value.Copies,
                checked(pair.Value.Size * (pair.Value.Copies - 1L)),
                pair.Value.Locations))
            .OrderByDescending(static group => group.ReclaimableBytes)
            .ToArray();
    }

    private async Task<IReadOnlyList<SearchResult>> GetLargeStorageResultsAsync(
        SmartCollectionKind kind,
        string? query,
        int limit,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        string normalizedQuery = PathNormalizer.NormalizeSearchText(query ?? string.Empty);
        string escapedQuery = EscapeLike(normalizedQuery);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"""
            {BuildFolderRollupCte()}
            SELECT id, name, full_path, extension, item_size, modified_utc_ticks, is_directory, volume_online
            FROM storage_items
            WHERE item_size >= @minimumBytes
              AND (@oldTicks = 0 OR modified_utc_ticks < @oldTicks)
              AND (@query = '' OR normalized_name LIKE @contains ESCAPE '!' OR normalized_path LIKE @contains ESCAPE '!')
            ORDER BY item_size DESC, normalized_path
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue(
            "@minimumBytes",
            kind == SmartCollectionKind.LargeFiles ? 1L * 1024 * 1024 * 1024 : 500L * 1024 * 1024);
        command.Parameters.AddWithValue(
            "@oldTicks",
            kind == SmartCollectionKind.OldLargeFiles ? utcNow.ToUniversalTime().AddDays(-365).Ticks : 0L);
        command.Parameters.AddWithValue("@query", normalizedQuery);
        command.Parameters.AddWithValue("@contains", "%" + escapedQuery + "%");
        command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 2_000));

        var results = new List<SearchResult>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            bool isDirectory = reader.GetBoolean(6);
            results.Add(new SearchResult(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                new DateTime(reader.GetInt64(5), DateTimeKind.Utc),
                isDirectory,
                0,
                !reader.GetBoolean(7),
                isDirectory ? "Indexed folder size · no disk rescan" : null));
        }

        return results;
    }

    public async Task<IReadOnlyList<OrganizerCandidate>> GetOrganizerCandidatesAsync(
        string rootPath,
        int limit = 5_000,
        CancellationToken cancellationToken = default)
    {
        string normalizedRoot = PathNormalizer.NormalizePath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)));
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.content_key, f.name, f.full_path, f.extension, f.size,
                   f.modified_utc_ticks, f.attributes,
                   CASE WHEN d.source_size = f.size
                              AND d.source_modified_utc_ticks = f.modified_utc_ticks
                        THEN d.full_hash ELSE NULL END
            FROM files f
            JOIN index_roots r ON r.id = f.root_id
            LEFT JOIN duplicate_hashes d ON d.content_key = f.content_key
            WHERE r.enabled = 1
              AND r.normalized_path = @root
              AND f.is_directory = 0
              AND f.parent_normalized_path = @root
            ORDER BY f.normalized_name, f.normalized_path
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@root", normalizedRoot);
        command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 25_000));
        var candidates = new List<OrganizerCandidate>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            candidates.Add(new OrganizerCandidate(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5),
                new DateTime(reader.GetInt64(6), DateTimeKind.Utc),
                (FileAttributes)reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return candidates;
    }

    public async Task CreateOrganizerOperationAsync(
        OrganizerOperation operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (operation.Items.Count == 0)
        {
            throw new ArgumentException("An organizer operation must contain at least one move.", nameof(operation));
        }

        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (SqliteCommand header = connection.CreateCommand())
            {
                header.Transaction = transaction;
                header.CommandText = """
                    INSERT INTO organizer_operations(operation_id, root_path, created_utc_ticks, status, error_code)
                    VALUES(@id, @root, @created, @status, @error);
                    """;
                header.Parameters.AddWithValue("@id", operation.OperationId.ToString("D"));
                header.Parameters.AddWithValue("@root", operation.RootPath);
                header.Parameters.AddWithValue("@created", operation.CreatedUtc.ToUniversalTime().Ticks);
                header.Parameters.AddWithValue("@status", (int)operation.Status);
                header.Parameters.AddWithValue("@error", (object?)operation.ErrorCode ?? DBNull.Value);
                await header.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using SqliteCommand itemCommand = connection.CreateCommand();
            itemCommand.Transaction = transaction;
            itemCommand.CommandText = """
                INSERT INTO organizer_operation_items(
                    operation_id, ordinal, original_path, new_path, timestamp_utc_ticks,
                    identity_hash, source_size, source_modified_utc_ticks, status, error_code)
                VALUES(@id, @ordinal, @original, @new, @timestamp, @hash, @size, @modified, @status, @error);
                """;
            itemCommand.Parameters.Add("@id", SqliteType.Text);
            itemCommand.Parameters.Add("@ordinal", SqliteType.Integer);
            itemCommand.Parameters.Add("@original", SqliteType.Text);
            itemCommand.Parameters.Add("@new", SqliteType.Text);
            itemCommand.Parameters.Add("@timestamp", SqliteType.Integer);
            itemCommand.Parameters.Add("@hash", SqliteType.Text);
            itemCommand.Parameters.Add("@size", SqliteType.Integer);
            itemCommand.Parameters.Add("@modified", SqliteType.Integer);
            itemCommand.Parameters.Add("@status", SqliteType.Integer);
            itemCommand.Parameters.Add("@error", SqliteType.Text);
            itemCommand.Prepare();
            foreach (OrganizerOperationItem item in operation.Items.OrderBy(static item => item.Ordinal))
            {
                if (item.OperationId != operation.OperationId)
                {
                    throw new ArgumentException("Organizer item operation ids must match their parent operation.", nameof(operation));
                }

                itemCommand.Parameters["@id"].Value = operation.OperationId.ToString("D");
                itemCommand.Parameters["@ordinal"].Value = item.Ordinal;
                itemCommand.Parameters["@original"].Value = item.OriginalPath;
                itemCommand.Parameters["@new"].Value = item.NewPath;
                itemCommand.Parameters["@timestamp"].Value = item.TimestampUtc.ToUniversalTime().Ticks;
                itemCommand.Parameters["@hash"].Value = item.IdentityHash;
                itemCommand.Parameters["@size"].Value = item.SourceSize;
                itemCommand.Parameters["@modified"].Value = item.SourceModifiedUtc.ToUniversalTime().Ticks;
                itemCommand.Parameters["@status"].Value = (int)item.Status;
                itemCommand.Parameters["@error"].Value = (object?)item.ErrorCode ?? DBNull.Value;
                await itemCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    public Task UpdateOrganizerOperationStatusAsync(
        Guid operationId,
        OrganizerOperationStatus status,
        string? errorCode = null,
        CancellationToken cancellationToken = default) =>
        UpdateOrganizerStatusAsync(
            "UPDATE organizer_operations SET status = @status, error_code = @error WHERE operation_id = @id;",
            operationId,
            null,
            (int)status,
            errorCode,
            cancellationToken);

    public Task UpdateOrganizerMoveStatusAsync(
        Guid operationId,
        int ordinal,
        OrganizerMoveStatus status,
        string? errorCode = null,
        CancellationToken cancellationToken = default) =>
        UpdateOrganizerStatusAsync(
            "UPDATE organizer_operation_items SET status = @status, error_code = @error WHERE operation_id = @id AND ordinal = @ordinal;",
            operationId,
            ordinal,
            (int)status,
            errorCode,
            cancellationToken);

    public async Task<OrganizerOperation?> GetOrganizerOperationAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadOrganizerOperationAsync(connection, operationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OrganizerOperation>> GetOrganizerOperationsAsync(
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<Guid>();
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT operation_id FROM organizer_operations
                ORDER BY created_utc_ticks DESC, operation_id DESC LIMIT @limit;
                """;
            command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 200));
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        var operations = new List<OrganizerOperation>(ids.Count);
        foreach (Guid id in ids)
        {
            OrganizerOperation? operation = await ReadOrganizerOperationAsync(connection, id, cancellationToken).ConfigureAwait(false);
            if (operation is not null)
            {
                operations.Add(operation);
            }
        }

        return operations;
    }

    public async Task<long> CountAsync(long? rootId = null, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = rootId.HasValue ? "SELECT COUNT(*) FROM files WHERE root_id = @rootId;" : "SELECT COUNT(*) FROM files;";
        if (rootId.HasValue)
        {
            command.Parameters.AddWithValue("@rootId", rootId.Value);
        }

        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    public async Task<long> GetFullScanCountAsync(long rootId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(full_scan_count, 0) FROM root_sync_state WHERE root_id = @rootId;";
        command.Parameters.AddWithValue("@rootId", rootId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    public async Task<IReadOnlyList<IndexedEntrySnapshot>> ReadSnapshotAsync(
        long rootId,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, full_path, normalized_path, size, modified_utc_ticks, is_directory, file_reference
            FROM files WHERE root_id = @rootId ORDER BY normalized_path;
            """;
        command.Parameters.AddWithValue("@rootId", rootId);
        var entries = new List<IndexedEntrySnapshot>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(new IndexedEntrySnapshot(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                new DateTime(reader.GetInt64(4), DateTimeKind.Utc),
                reader.GetBoolean(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return entries;
    }

    private async Task UpdateOrganizerStatusAsync(
        string sql,
        Guid operationId,
        int? ordinal,
        int status,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@id", operationId.ToString("D"));
            command.Parameters.AddWithValue("@status", status);
            command.Parameters.AddWithValue("@error", string.IsNullOrWhiteSpace(errorCode)
                ? DBNull.Value
                : errorCode.Trim()[..Math.Min(errorCode.Trim().Length, 128)]);
            if (ordinal.HasValue)
            {
                command.Parameters.AddWithValue("@ordinal", ordinal.Value);
            }

            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new InvalidOperationException("The organizer operation log entry no longer exists.");
            }
        }
        finally
        {
            _writerGate.Release();
        }
    }

    private static async Task<OrganizerOperation?> ReadOrganizerOperationAsync(
        SqliteConnection connection,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        string rootPath;
        DateTime createdUtc;
        OrganizerOperationStatus status;
        string? errorCode;
        await using (SqliteCommand header = connection.CreateCommand())
        {
            header.CommandText = """
                SELECT root_path, created_utc_ticks, status, error_code
                FROM organizer_operations WHERE operation_id = @id;
                """;
            header.Parameters.AddWithValue("@id", operationId.ToString("D"));
            await using SqliteDataReader reader = await header.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            rootPath = reader.GetString(0);
            createdUtc = new DateTime(reader.GetInt64(1), DateTimeKind.Utc);
            status = (OrganizerOperationStatus)reader.GetInt32(2);
            errorCode = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        var items = new List<OrganizerOperationItem>();
        await using (SqliteCommand itemCommand = connection.CreateCommand())
        {
            itemCommand.CommandText = """
                SELECT ordinal, original_path, new_path, timestamp_utc_ticks, identity_hash,
                       source_size, source_modified_utc_ticks, status, error_code
                FROM organizer_operation_items WHERE operation_id = @id ORDER BY ordinal;
                """;
            itemCommand.Parameters.AddWithValue("@id", operationId.ToString("D"));
            await using SqliteDataReader reader = await itemCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(new OrganizerOperationItem(
                    operationId,
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    new DateTime(reader.GetInt64(3), DateTimeKind.Utc),
                    reader.GetString(4),
                    reader.GetInt64(5),
                    new DateTime(reader.GetInt64(6), DateTimeKind.Utc),
                    (OrganizerMoveStatus)reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8)));
            }
        }

        return new OrganizerOperation(operationId, rootPath, createdUtc, status, items, errorCode);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CheckpointAsync(truncate: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "The final SQLite checkpoint will be retried on the next start.");
        }

        SqliteConnection.ClearAllPools();
        _writerGate.Dispose();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA wal_autocheckpoint=4096; PRAGMA journal_size_limit=268435456;",
            cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<IndexScanSession?> ReadScanSessionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        bool isResumed,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT s.root_id, s.scan_version, s.state, s.user_paused,
                   s.discovered, s.indexed, s.skipped, s.completed_directories,
                   s.known_item_count, s.started_utc_ticks, s.updated_utc_ticks,
                   s.baseline_journal_id, s.baseline_first_usn, s.baseline_next_usn,
                   s.baseline_lowest_valid_usn, s.baseline_diagnostic,
                   (SELECT COUNT(*) FROM scan_pending_directories p
                    WHERE p.root_id = s.root_id AND p.scan_version = s.scan_version)
            FROM scan_sessions s
            WHERE s.root_id = @rootId;
            """;
        command.Parameters.AddWithValue("@rootId", rootId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        JournalSnapshot? baseline = reader.IsDBNull(11)
            ? null
            : new JournalSnapshot(
                JournalAvailability.Available,
                ParseJournalId(reader.GetString(11)),
                reader.GetInt64(12),
                reader.GetInt64(13),
                reader.GetInt64(14),
                reader.IsDBNull(15) ? null : reader.GetString(15));
        return new IndexScanSession(
            reader.GetInt64(0),
            reader.GetInt64(1),
            (IndexScanSessionState)reader.GetInt32(2),
            reader.GetBoolean(3),
            isResumed,
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(16),
            reader.GetInt64(8),
            new DateTime(reader.GetInt64(9), DateTimeKind.Utc),
            new DateTime(reader.GetInt64(10), DateTimeKind.Utc),
            baseline);
    }

    private async Task TryCheckpointAsync(
        SqliteConnection connection,
        bool truncate,
        CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = truncate
                ? "PRAGMA wal_checkpoint(TRUNCATE);"
                : "PRAGMA wal_checkpoint(PASSIVE);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _writeBatchesSinceCheckpoint, 0);
        }
        catch (SqliteException exception)
        {
            _logger.LogDebug(exception, "SQLite checkpoint was deferred because a reader is active.");
        }
    }

    private static async Task DeleteScanSessionAsync(
        SqliteConnection connection,
        long rootId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DELETE FROM scan_sessions WHERE root_id = @rootId;";
        command.Parameters.AddWithValue("@rootId", rootId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> GetSchemaVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private void ReportInitializationProgress(
        IndexInitializationStage stage,
        int completedSteps,
        int totalSteps,
        int? schemaVersion = null) =>
        InitializationProgressChanged?.Invoke(
            this,
            new IndexInitializationProgress(stage, completedSteps, totalSteps, schemaVersion));

    private static async Task ApplySchemaVersion2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE volumes (
                id INTEGER PRIMARY KEY,
                stable_volume_id TEXT NOT NULL COLLATE BINARY UNIQUE,
                volume_guid TEXT NOT NULL,
                file_system TEXT NOT NULL,
                serial_number TEXT NOT NULL,
                current_mount_path TEXT NOT NULL,
                label TEXT NOT NULL,
                is_removable INTEGER NOT NULL,
                is_online INTEGER NOT NULL,
                is_system INTEGER NOT NULL,
                supports_usn INTEGER NOT NULL,
                journal_id TEXT NULL,
                last_observed_usn INTEGER NULL,
                last_reconciliation_utc_ticks INTEGER NULL,
                index_state INTEGER NOT NULL,
                updated_utc_ticks INTEGER NOT NULL
            );

            ALTER TABLE index_roots ADD COLUMN volume_id INTEGER NULL REFERENCES volumes(id);
            ALTER TABLE index_roots ADD COLUMN volume_relative_path TEXT NULL COLLATE NOCASE;
            CREATE UNIQUE INDEX ux_index_roots_volume_relative
                ON index_roots(volume_id, volume_relative_path)
                WHERE volume_id IS NOT NULL AND volume_relative_path IS NOT NULL;

            ALTER TABLE files ADD COLUMN volume_id INTEGER NULL REFERENCES volumes(id);
            ALTER TABLE files ADD COLUMN file_reference TEXT NULL COLLATE BINARY;
            ALTER TABLE files ADD COLUMN parent_file_reference TEXT NULL COLLATE BINARY;
            ALTER TABLE files ADD COLUMN content_needs_reindex INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE files ADD COLUMN ocr_needs_reindex INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE files ADD COLUMN embedding_needs_reindex INTEGER NOT NULL DEFAULT 0;

            CREATE UNIQUE INDEX ux_files_volume_identity
                ON files(volume_id, file_reference)
                WHERE volume_id IS NOT NULL AND file_reference IS NOT NULL;
            CREATE INDEX ix_files_parent_identity ON files(volume_id, parent_file_reference);

            CREATE TABLE root_sync_state (
                root_id INTEGER PRIMARY KEY REFERENCES index_roots(id) ON DELETE CASCADE,
                volume_id INTEGER NOT NULL REFERENCES volumes(id),
                journal_id TEXT NULL,
                last_processed_usn INTEGER NULL,
                last_checkpoint_utc_ticks INTEGER NULL,
                state INTEGER NOT NULL,
                last_session_clean INTEGER NOT NULL DEFAULT 0,
                full_scan_count INTEGER NOT NULL DEFAULT 0,
                journal_batch_count INTEGER NOT NULL DEFAULT 0
            );

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (2, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion3Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DROP INDEX IF EXISTS ux_files_volume_identity;
            CREATE INDEX IF NOT EXISTS ix_files_volume_identity
                ON files(volume_id, file_reference)
                WHERE volume_id IS NOT NULL AND file_reference IS NOT NULL;

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (3, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion4Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE files ADD COLUMN content_key TEXT NULL COLLATE BINARY;
            UPDATE files SET content_key = CASE
                WHEN volume_id IS NOT NULL AND file_reference IS NOT NULL
                    THEN 'v:' || volume_id || ':' || file_reference
                ELSE 'p:' || normalized_path
            END;
            CREATE INDEX ix_files_content_key ON files(content_key);

            CREATE TABLE content_documents (
                content_key TEXT PRIMARY KEY COLLATE BINARY,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                extractor_version TEXT NOT NULL,
                extracted_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL
            );

            CREATE VIRTUAL TABLE content_fts USING fts5(
                content_key UNINDEXED,
                body,
                tokenize = 'unicode61 remove_diacritics 2'
            );

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (4, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion5Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TEMP TABLE content_fts_v4_backup AS
                SELECT content_key, body FROM content_fts;
            DROP TABLE content_fts;
            CREATE VIRTUAL TABLE content_fts USING fts5(
                content_key UNINDEXED,
                content_body,
                ocr_body,
                tokenize = 'unicode61 remove_diacritics 2'
            );
            INSERT INTO content_fts(content_key, content_body, ocr_body)
                SELECT content_key, body, '' FROM content_fts_v4_backup;
            DROP TABLE content_fts_v4_backup;

            CREATE TABLE ocr_documents (
                content_key TEXT PRIMARY KEY COLLATE BINARY,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                ocr_version TEXT NOT NULL,
                processed_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL,
                pages_processed INTEGER NOT NULL DEFAULT 0
            );

            UPDATE files SET ocr_needs_reindex = 1
            WHERE is_directory = 0 AND UPPER(extension) IN
                ('.PNG', '.JPG', '.JPEG', '.BMP', '.TIF', '.TIFF', '.PDF');

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (5, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion6Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE semantic_documents (
                content_key TEXT PRIMARY KEY COLLATE BINARY,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                source_text_hash TEXT NOT NULL COLLATE BINARY,
                model_version TEXT NOT NULL,
                embedded_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL
            );

            CREATE TABLE semantic_chunks (
                id INTEGER PRIMARY KEY,
                content_key TEXT NOT NULL COLLATE BINARY
                    REFERENCES semantic_documents(content_key) ON DELETE CASCADE,
                ordinal INTEGER NOT NULL,
                start_character INTEGER NOT NULL,
                end_character INTEGER NOT NULL,
                chunk_text TEXT NOT NULL,
                embedding BLOB NOT NULL,
                UNIQUE(content_key, ordinal)
            );
            CREATE INDEX ix_semantic_chunks_content_key ON semantic_chunks(content_key);

            UPDATE files SET embedding_needs_reindex = 1
            WHERE is_directory = 0
              AND content_key IN (
                  SELECT content_key FROM content_fts
                  WHERE length(content_body) > 0 OR length(ocr_body) > 0);

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (6, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion7Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS duplicate_hashes (
                content_key TEXT PRIMARY KEY COLLATE BINARY,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                quick_hash TEXT NULL COLLATE BINARY,
                full_hash TEXT NULL COLLATE BINARY,
                processed_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_duplicate_hashes_quick
                ON duplicate_hashes(source_size, quick_hash)
                WHERE quick_hash IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_duplicate_hashes_full
                ON duplicate_hashes(full_hash, source_size)
                WHERE full_hash IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_files_size ON files(size) WHERE is_directory = 0;
            CREATE INDEX IF NOT EXISTS ix_files_modified ON files(modified_utc_ticks) WHERE is_directory = 0;
            CREATE INDEX IF NOT EXISTS ix_files_extension ON files(extension) WHERE is_directory = 0;

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (7, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion8Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ALTER TABLE files ADD COLUMN parent_normalized_path TEXT NULL COLLATE BINARY;
            CREATE INDEX ix_files_parent_path ON files(parent_normalized_path);

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (8, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        long lastId = 0;
        while (true)
        {
            var batch = new List<(long Id, string FullPath)>();
            await using (SqliteCommand read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT id, full_path FROM files WHERE id > @lastId ORDER BY id LIMIT 1000;";
                read.Parameters.AddWithValue("@lastId", lastId);
                await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    batch.Add((reader.GetInt64(0), reader.GetString(1)));
                }
            }

            if (batch.Count == 0)
            {
                break;
            }

            await using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE files SET parent_normalized_path = @parent WHERE id = @id;";
            update.Parameters.Add("@parent", SqliteType.Text);
            update.Parameters.Add("@id", SqliteType.Integer);
            update.Prepare();
            foreach ((long id, string fullPath) in batch)
            {
                string? parent = Path.GetDirectoryName(fullPath);
                update.Parameters["@parent"].Value = string.IsNullOrEmpty(parent)
                    ? DBNull.Value
                    : PathNormalizer.NormalizePath(parent);
                update.Parameters["@id"].Value = id;
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            lastId = batch[^1].Id;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion9Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE organizer_operations (
                operation_id TEXT PRIMARY KEY COLLATE BINARY,
                root_path TEXT NOT NULL,
                created_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL
            );

            CREATE TABLE organizer_operation_items (
                operation_id TEXT NOT NULL COLLATE BINARY
                    REFERENCES organizer_operations(operation_id) ON DELETE CASCADE,
                ordinal INTEGER NOT NULL,
                original_path TEXT NOT NULL,
                new_path TEXT NOT NULL,
                timestamp_utc_ticks INTEGER NOT NULL,
                identity_hash TEXT NOT NULL COLLATE BINARY,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL,
                PRIMARY KEY(operation_id, ordinal)
            );
            CREATE INDEX ix_organizer_operations_created
                ON organizer_operations(created_utc_ticks DESC);
            CREATE INDEX ix_organizer_items_status
                ON organizer_operation_items(operation_id, status);

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (9, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion10Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE visual_documents (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                content_key TEXT NOT NULL COLLATE BINARY UNIQUE,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                model_version TEXT NOT NULL,
                embedding BLOB NULL,
                processed_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL
            );
            CREATE INDEX ix_visual_documents_status ON visual_documents(status, id);

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (10, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion11Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE media_documents (
                content_key TEXT PRIMARY KEY COLLATE BINARY,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                model_version TEXT NOT NULL,
                duration_ms INTEGER NOT NULL,
                processed_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL
            );
            CREATE INDEX ix_media_documents_status ON media_documents(status, processed_utc_ticks);

            CREATE TABLE media_segments (
                id INTEGER PRIMARY KEY,
                content_key TEXT NOT NULL COLLATE BINARY
                    REFERENCES media_documents(content_key) ON DELETE CASCADE,
                ordinal INTEGER NOT NULL,
                start_ms INTEGER NOT NULL,
                end_ms INTEGER NOT NULL,
                segment_text TEXT NOT NULL,
                UNIQUE(content_key, ordinal)
            );
            CREATE INDEX ix_media_segments_content_key ON media_segments(content_key, ordinal);

            CREATE VIRTUAL TABLE media_fts USING fts5(
                segment_id UNINDEXED,
                content_key UNINDEXED,
                start_ms UNINDEXED,
                end_ms UNINDEXED,
                body,
                tokenize = 'unicode61 remove_diacritics 2'
            );

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (11, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion12Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE VIRTUAL TABLE file_fts USING fts5(
                normalized_name,
                normalized_path,
                content = '',
                contentless_delete = 1,
                tokenize = 'trigram case_sensitive 1'
            );
            INSERT INTO file_fts(rowid, normalized_name, normalized_path)
            SELECT id, normalized_name, normalized_path FROM files;

            CREATE TRIGGER files_file_fts_insert AFTER INSERT ON files BEGIN
                INSERT INTO file_fts(rowid, normalized_name, normalized_path)
                VALUES(new.id, new.normalized_name, new.normalized_path);
            END;
            CREATE TRIGGER files_file_fts_delete AFTER DELETE ON files BEGIN
                DELETE FROM file_fts WHERE rowid = old.id;
            END;
            CREATE TRIGGER files_file_fts_update AFTER UPDATE OF normalized_name, normalized_path ON files
            WHEN old.normalized_name IS NOT new.normalized_name
              OR old.normalized_path IS NOT new.normalized_path
            BEGIN
                DELETE FROM file_fts WHERE rowid = old.id;
                INSERT INTO file_fts(rowid, normalized_name, normalized_path)
                VALUES(new.id, new.normalized_name, new.normalized_path);
            END;

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (12, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion13Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE face_documents (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                content_key TEXT NOT NULL COLLATE BINARY UNIQUE,
                source_size INTEGER NOT NULL,
                source_modified_utc_ticks INTEGER NOT NULL,
                model_version TEXT NOT NULL,
                processed_utc_ticks INTEGER NOT NULL,
                status INTEGER NOT NULL,
                error_code TEXT NULL
            );
            CREATE INDEX ix_face_documents_status ON face_documents(status, processed_utc_ticks);

            CREATE TABLE face_embeddings (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                document_id INTEGER NOT NULL REFERENCES face_documents(id) ON DELETE CASCADE,
                ordinal INTEGER NOT NULL,
                bound_x REAL NOT NULL,
                bound_y REAL NOT NULL,
                bound_width REAL NOT NULL,
                bound_height REAL NOT NULL,
                confidence REAL NOT NULL,
                embedding BLOB NOT NULL,
                UNIQUE(document_id, ordinal)
            );
            CREATE INDEX ix_face_embeddings_document ON face_embeddings(document_id, ordinal);

            CREATE TABLE people_clusters (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                user_label TEXT NULL,
                created_utc_ticks INTEGER NOT NULL
            );
            CREATE TABLE face_cluster_members (
                face_id INTEGER PRIMARY KEY REFERENCES face_embeddings(id) ON DELETE CASCADE,
                cluster_id INTEGER NOT NULL REFERENCES people_clusters(id) ON DELETE CASCADE
            );
            CREATE INDEX ix_face_cluster_members_cluster ON face_cluster_members(cluster_id, face_id);

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (13, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySchemaVersion14Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE scan_sessions (
                root_id INTEGER PRIMARY KEY REFERENCES index_roots(id) ON DELETE CASCADE,
                scan_version INTEGER NOT NULL,
                state INTEGER NOT NULL,
                user_paused INTEGER NOT NULL DEFAULT 0,
                discovered INTEGER NOT NULL DEFAULT 0,
                indexed INTEGER NOT NULL DEFAULT 0,
                skipped INTEGER NOT NULL DEFAULT 0,
                completed_directories INTEGER NOT NULL DEFAULT 0,
                known_item_count INTEGER NOT NULL DEFAULT 0,
                started_utc_ticks INTEGER NOT NULL,
                updated_utc_ticks INTEGER NOT NULL,
                baseline_journal_id TEXT NULL,
                baseline_first_usn INTEGER NULL,
                baseline_next_usn INTEGER NULL,
                baseline_lowest_valid_usn INTEGER NULL,
                baseline_diagnostic TEXT NULL
            );

            CREATE TABLE scan_pending_directories (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                root_id INTEGER NOT NULL REFERENCES scan_sessions(root_id) ON DELETE CASCADE,
                scan_version INTEGER NOT NULL,
                path TEXT NOT NULL,
                normalized_path TEXT NOT NULL COLLATE BINARY,
                UNIQUE(root_id, scan_version, normalized_path)
            );
            CREATE INDEX ix_scan_pending_next
                ON scan_pending_directories(root_id, scan_version, id DESC);

            CREATE VIEW derived_index_candidates AS
            SELECT f.* FROM files f
            WHERE NOT EXISTS (SELECT 1 FROM scan_sessions)
              AND (f.attributes & 260) = 0
              AND f.normalized_path NOT LIKE '%\NODE_MODULES\%'
              AND f.normalized_path NOT LIKE '%\.GIT\%'
              AND f.normalized_path NOT LIKE '%\.SVN\%'
              AND f.normalized_path NOT LIKE '%\BIN\%'
              AND f.normalized_path NOT LIKE '%\OBJ\%'
              AND f.normalized_path NOT LIKE '%\$RECYCLE.BIN\%'
              AND f.normalized_path NOT LIKE '%\SYSTEM VOLUME INFORMATION\%'
              AND f.normalized_path NOT LIKE '%\WINDOWS\%'
              AND f.normalized_path NOT LIKE '%\PROGRAM FILES\%'
              AND f.normalized_path NOT LIKE '%\PROGRAM FILES (X86)\%'
              ;

            INSERT INTO schema_migrations(version, applied_utc_ticks)
            VALUES (14, @appliedUtcTicks);
            """;
        command.Parameters.AddWithValue("@appliedUtcTicks", DateTime.UtcNow.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SqliteCommand CreateUpsertCommand(SqliteConnection connection, SqliteTransaction transaction)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO files(
                root_id, volume_id, name, full_path, normalized_name, normalized_path, extension, size,
                created_utc_ticks, modified_utc_ticks, last_seen_utc_ticks, attributes, is_directory, scan_version,
                file_reference, parent_file_reference, content_needs_reindex, ocr_needs_reindex, embedding_needs_reindex, content_key,
                parent_normalized_path)
            VALUES(
                @rootId, @volumeId, @name, @fullPath, @normalizedName, @normalizedPath, @extension, @size,
                @createdUtcTicks, @modifiedUtcTicks, @lastSeenUtcTicks, @attributes, @isDirectory, @scanVersion,
                @fileReference, @parentFileReference, @contentDirty, @ocrDirty, @embeddingDirty,
                CASE WHEN @volumeId IS NOT NULL AND @fileReference IS NOT NULL
                    THEN 'v:' || @volumeId || ':' || @fileReference
                    ELSE 'p:' || @normalizedPath END,
                @parentNormalizedPath)
            ON CONFLICT(normalized_path) DO UPDATE SET
                root_id = excluded.root_id,
                volume_id = excluded.volume_id,
                name = excluded.name,
                full_path = excluded.full_path,
                normalized_name = excluded.normalized_name,
                extension = excluded.extension,
                size = excluded.size,
                created_utc_ticks = excluded.created_utc_ticks,
                modified_utc_ticks = excluded.modified_utc_ticks,
                last_seen_utc_ticks = excluded.last_seen_utc_ticks,
                attributes = excluded.attributes,
                is_directory = excluded.is_directory,
                scan_version = excluded.scan_version,
                file_reference = COALESCE(excluded.file_reference, files.file_reference),
                parent_file_reference = COALESCE(excluded.parent_file_reference, files.parent_file_reference),
                content_needs_reindex = CASE
                    WHEN files.size <> excluded.size OR files.modified_utc_ticks <> excluded.modified_utc_ticks THEN 1
                    ELSE files.content_needs_reindex END,
                ocr_needs_reindex = CASE
                    WHEN files.size <> excluded.size OR files.modified_utc_ticks <> excluded.modified_utc_ticks THEN 1
                    ELSE files.ocr_needs_reindex END,
                embedding_needs_reindex = CASE
                    WHEN files.size <> excluded.size OR files.modified_utc_ticks <> excluded.modified_utc_ticks THEN 1
                    ELSE files.embedding_needs_reindex END,
                content_key = excluded.content_key,
                parent_normalized_path = excluded.parent_normalized_path;
            """;
        command.Parameters.Add("@rootId", SqliteType.Integer);
        command.Parameters.Add("@volumeId", SqliteType.Integer);
        command.Parameters.Add("@name", SqliteType.Text);
        command.Parameters.Add("@fullPath", SqliteType.Text);
        command.Parameters.Add("@normalizedName", SqliteType.Text);
        command.Parameters.Add("@normalizedPath", SqliteType.Text);
        command.Parameters.Add("@extension", SqliteType.Text);
        command.Parameters.Add("@size", SqliteType.Integer);
        command.Parameters.Add("@createdUtcTicks", SqliteType.Integer);
        command.Parameters.Add("@modifiedUtcTicks", SqliteType.Integer);
        command.Parameters.Add("@lastSeenUtcTicks", SqliteType.Integer);
        command.Parameters.Add("@attributes", SqliteType.Integer);
        command.Parameters.Add("@isDirectory", SqliteType.Integer);
        command.Parameters.Add("@scanVersion", SqliteType.Integer);
        command.Parameters.Add("@fileReference", SqliteType.Text);
        command.Parameters.Add("@parentFileReference", SqliteType.Text);
        command.Parameters.Add("@contentDirty", SqliteType.Integer);
        command.Parameters.Add("@ocrDirty", SqliteType.Integer);
        command.Parameters.Add("@embeddingDirty", SqliteType.Integer);
        command.Parameters.Add("@parentNormalizedPath", SqliteType.Text);
        return command;
    }

    private static void BindUpsert(SqliteCommand command, long rootId, long? volumeId, long scanVersion, FileMetadata entry)
    {
        command.Parameters["@rootId"].Value = rootId;
        command.Parameters["@volumeId"].Value = (object?)volumeId ?? DBNull.Value;
        command.Parameters["@name"].Value = entry.Name;
        command.Parameters["@fullPath"].Value = entry.FullPath;
        command.Parameters["@normalizedName"].Value = entry.NormalizedName;
        command.Parameters["@normalizedPath"].Value = entry.NormalizedPath;
        command.Parameters["@extension"].Value = entry.Extension;
        command.Parameters["@size"].Value = entry.Size;
        command.Parameters["@createdUtcTicks"].Value = entry.CreatedUtc.ToUniversalTime().Ticks;
        command.Parameters["@modifiedUtcTicks"].Value = entry.ModifiedUtc.ToUniversalTime().Ticks;
        command.Parameters["@lastSeenUtcTicks"].Value = entry.LastSeenUtc.ToUniversalTime().Ticks;
        command.Parameters["@attributes"].Value = (long)entry.Attributes;
        command.Parameters["@isDirectory"].Value = entry.IsDirectory ? 1 : 0;
        command.Parameters["@scanVersion"].Value = scanVersion;
        command.Parameters["@fileReference"].Value = (object?)entry.FileReference ?? DBNull.Value;
        command.Parameters["@parentFileReference"].Value = (object?)entry.ParentFileReference ?? DBNull.Value;
        command.Parameters["@contentDirty"].Value = entry.ContentNeedsReindex ? 1 : 0;
        command.Parameters["@ocrDirty"].Value = entry.OcrNeedsReindex ? 1 : 0;
        command.Parameters["@embeddingDirty"].Value = entry.EmbeddingNeedsReindex ? 1 : 0;
        string? parentPath = Path.GetDirectoryName(entry.FullPath);
        command.Parameters["@parentNormalizedPath"].Value = string.IsNullOrEmpty(parentPath)
            ? DBNull.Value
            : PathNormalizer.NormalizePath(parentPath);
    }

    private static async Task DeleteIdentityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        long volumeId,
        string fileReference,
        CancellationToken cancellationToken)
    {
        string? normalizedPath = null;
        bool isDirectory = false;
        await using (SqliteCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = """
                SELECT normalized_path, is_directory FROM files
                WHERE root_id = @rootId AND volume_id = @volumeId AND file_reference = @fileReference;
                """;
            find.Parameters.AddWithValue("@rootId", rootId);
            find.Parameters.AddWithValue("@volumeId", volumeId);
            find.Parameters.AddWithValue("@fileReference", fileReference);
            await using SqliteDataReader reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                normalizedPath = reader.GetString(0);
                isDirectory = reader.GetBoolean(1);
            }
        }

        await using SqliteCommand delete = connection.CreateCommand();
        delete.Transaction = transaction;
        if (isDirectory && normalizedPath is not null)
        {
            delete.CommandText = """
                DELETE FROM files WHERE root_id = @rootId AND
                    (normalized_path = @path OR normalized_path LIKE @descendants ESCAPE '!');
                """;
            delete.Parameters.AddWithValue("@path", normalizedPath);
            delete.Parameters.AddWithValue("@descendants", EscapeLike(normalizedPath + Path.DirectorySeparatorChar) + "%");
        }
        else
        {
            delete.CommandText = """
                DELETE FROM files WHERE root_id = @rootId AND volume_id = @volumeId AND file_reference = @fileReference;
                """;
        }

        delete.Parameters.AddWithValue("@rootId", rootId);
        delete.Parameters.AddWithValue("@volumeId", volumeId);
        delete.Parameters.AddWithValue("@fileReference", fileReference);
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long?> GetRootVolumeIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT volume_id FROM index_roots WHERE id = @rootId;";
        command.Parameters.AddWithValue("@rootId", rootId);
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long volumeId ? volumeId : null;
    }

    private static async Task UpsertIdentityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        long volumeId,
        FileMetadata metadata,
        CancellationToken cancellationToken)
    {
        if (metadata.FileReference is null)
        {
            return;
        }

        var existing = new List<(long Id, string FullPath, string NormalizedPath, bool IsDirectory)>();
        await using (SqliteCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = """
                SELECT id, full_path, normalized_path, is_directory FROM files
                WHERE root_id = @rootId AND volume_id = @volumeId AND file_reference = @fileReference;
                """;
            find.Parameters.AddWithValue("@rootId", rootId);
            find.Parameters.AddWithValue("@volumeId", volumeId);
            find.Parameters.AddWithValue("@fileReference", metadata.FileReference);
            await using SqliteDataReader reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existing.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
            }
        }

        if (existing.Count > 1)
        {
            await using SqliteCommand sharedMetadata = connection.CreateCommand();
            sharedMetadata.Transaction = transaction;
            sharedMetadata.CommandText = """
                UPDATE files SET
                    size = @size,
                    created_utc_ticks = @created,
                    modified_utc_ticks = @modified,
                    last_seen_utc_ticks = @seen,
                    attributes = @attributes,
                    content_needs_reindex = CASE
                        WHEN size <> @size OR modified_utc_ticks <> @modified THEN 1
                        ELSE content_needs_reindex END,
                    ocr_needs_reindex = CASE
                        WHEN size <> @size OR modified_utc_ticks <> @modified THEN 1
                        ELSE ocr_needs_reindex END,
                    embedding_needs_reindex = CASE
                        WHEN size <> @size OR modified_utc_ticks <> @modified THEN 1
                        ELSE embedding_needs_reindex END
                WHERE root_id = @rootId AND volume_id = @volumeId AND file_reference = @fileReference;
                """;
            sharedMetadata.Parameters.AddWithValue("@size", metadata.Size);
            sharedMetadata.Parameters.AddWithValue("@created", metadata.CreatedUtc.ToUniversalTime().Ticks);
            sharedMetadata.Parameters.AddWithValue("@modified", metadata.ModifiedUtc.ToUniversalTime().Ticks);
            sharedMetadata.Parameters.AddWithValue("@seen", metadata.LastSeenUtc.ToUniversalTime().Ticks);
            sharedMetadata.Parameters.AddWithValue("@attributes", (long)metadata.Attributes);
            sharedMetadata.Parameters.AddWithValue("@rootId", rootId);
            sharedMetadata.Parameters.AddWithValue("@volumeId", volumeId);
            sharedMetadata.Parameters.AddWithValue("@fileReference", metadata.FileReference);
            await sharedMetadata.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await UpsertByPathAsync(connection, transaction, rootId, metadata, cancellationToken).ConfigureAwait(false);
            return;
        }

        (long Id, string FullPath, string NormalizedPath, bool IsDirectory)? previous = existing.Count == 1 ? existing[0] : null;
        if (previous is { IsDirectory: true }
            && !string.Equals(previous.Value.NormalizedPath, metadata.NormalizedPath, StringComparison.Ordinal))
        {
            await using SqliteCommand descendants = connection.CreateCommand();
            descendants.Transaction = transaction;
            descendants.CommandText = """
                UPDATE files SET
                    full_path = @newPath || substr(full_path, @oldPathLength + 1),
                    normalized_path = @newNormalized || substr(normalized_path, @oldNormalizedLength + 1),
                    parent_normalized_path = CASE WHEN parent_normalized_path IS NULL THEN NULL
                        ELSE @newNormalized || substr(parent_normalized_path, @oldNormalizedLength + 1) END
                WHERE root_id = @rootId
                  AND normalized_path LIKE @oldDescendants ESCAPE '!';
                """;
            descendants.Parameters.AddWithValue("@newPath", metadata.FullPath);
            descendants.Parameters.AddWithValue("@newNormalized", metadata.NormalizedPath);
            descendants.Parameters.AddWithValue("@oldPathLength", previous.Value.FullPath.Length);
            descendants.Parameters.AddWithValue("@oldNormalizedLength", previous.Value.NormalizedPath.Length);
            descendants.Parameters.AddWithValue("@oldDescendants", EscapeLike(previous.Value.NormalizedPath + Path.DirectorySeparatorChar) + "%");
            descendants.Parameters.AddWithValue("@rootId", rootId);
            await descendants.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (SqliteCommand removeReplacement = connection.CreateCommand())
        {
            removeReplacement.Transaction = transaction;
            removeReplacement.CommandText = """
                DELETE FROM files WHERE root_id = @rootId AND normalized_path = @normalizedPath
                    AND (volume_id <> @volumeId OR file_reference <> @fileReference OR file_reference IS NULL);
                """;
            removeReplacement.Parameters.AddWithValue("@rootId", rootId);
            removeReplacement.Parameters.AddWithValue("@normalizedPath", metadata.NormalizedPath);
            removeReplacement.Parameters.AddWithValue("@volumeId", volumeId);
            removeReplacement.Parameters.AddWithValue("@fileReference", metadata.FileReference);
            await removeReplacement.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (previous is not null
            && !string.Equals(previous.Value.NormalizedPath, metadata.NormalizedPath, StringComparison.Ordinal))
        {
            await using SqliteCommand removePrevious = connection.CreateCommand();
            removePrevious.Transaction = transaction;
            removePrevious.CommandText = "DELETE FROM files WHERE id = @id;";
            removePrevious.Parameters.AddWithValue("@id", previous.Value.Id);
            await removePrevious.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpsertByPathAsync(connection, transaction, rootId, metadata, cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertByPathAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rootId,
        FileMetadata metadata,
        CancellationToken cancellationToken)
    {
        long scanVersion;
        long? volumeId;
        await using (SqliteCommand scan = connection.CreateCommand())
        {
            scan.Transaction = transaction;
            scan.CommandText = "SELECT scan_version, volume_id FROM index_roots WHERE id = @rootId;";
            scan.Parameters.AddWithValue("@rootId", rootId);
            await using SqliteDataReader reader = await scan.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Unknown index root.");
            }

            scanVersion = reader.GetInt64(0);
            volumeId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }

        await using SqliteCommand upsert = CreateUpsertCommand(connection, transaction);
        BindUpsert(upsert, rootId, volumeId, scanVersion, metadata);
        await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasMatchingContentSourceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM files
            WHERE content_key = @key AND size = @size AND modified_utc_ticks = @modified;
            """;
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
    }

    private static async Task ReplaceFtsBodiesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        string? contentBody,
        bool replaceContent,
        string? ocrBody,
        bool replaceOcr,
        CancellationToken cancellationToken)
    {
        string existingContent = string.Empty;
        string existingOcr = string.Empty;
        await using (SqliteCommand read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT content_body, ocr_body FROM content_fts WHERE content_key = @key LIMIT 1;";
            read.Parameters.AddWithValue("@key", contentKey);
            await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingContent = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                existingOcr = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            }
        }

        await using (SqliteCommand delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM content_fts WHERE content_key = @key;";
            delete.Parameters.AddWithValue("@key", contentKey);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO content_fts(content_key, content_body, ocr_body) VALUES(@key, @content, @ocr);";
        insert.Parameters.AddWithValue("@key", contentKey);
        insert.Parameters.AddWithValue("@content", replaceContent ? contentBody ?? string.Empty : existingContent);
        insert.Parameters.AddWithValue("@ocr", replaceOcr ? ocrBody ?? string.Empty : existingOcr);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertContentDocumentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        string extractorVersion,
        int status,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO content_documents(
                content_key, source_size, source_modified_utc_ticks, extractor_version,
                extracted_utc_ticks, status, error_code)
            VALUES(@key, @size, @modified, @version, @extracted, @status, @error)
            ON CONFLICT(content_key) DO UPDATE SET
                source_size = excluded.source_size,
                source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                extractor_version = excluded.extractor_version,
                extracted_utc_ticks = excluded.extracted_utc_ticks,
                status = excluded.status,
                error_code = excluded.error_code;
            """;
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        command.Parameters.AddWithValue("@version", extractorVersion);
        command.Parameters.AddWithValue("@extracted", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ClearContentDirtyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE files SET content_needs_reindex = 0
            WHERE content_key = @key AND size = @size AND modified_utc_ticks = @modified;
            """;
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertOcrDocumentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        string ocrVersion,
        int status,
        string? errorCode,
        int pagesProcessed,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ocr_documents(
                content_key, source_size, source_modified_utc_ticks, ocr_version,
                processed_utc_ticks, status, error_code, pages_processed)
            VALUES(@key, @size, @modified, @version, @processed, @status, @error, @pages)
            ON CONFLICT(content_key) DO UPDATE SET
                source_size = excluded.source_size,
                source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                ocr_version = excluded.ocr_version,
                processed_utc_ticks = excluded.processed_utc_ticks,
                status = excluded.status,
                error_code = excluded.error_code,
                pages_processed = excluded.pages_processed;
            """;
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        command.Parameters.AddWithValue("@version", ocrVersion);
        command.Parameters.AddWithValue("@processed", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("@pages", pagesProcessed);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ClearOcrDirtyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE files SET ocr_needs_reindex = 0
            WHERE content_key = @key AND size = @size AND modified_utc_ticks = @modified;
            """;
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task MarkEmbeddingDirtyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE files SET embedding_needs_reindex = 1 WHERE content_key = @key;";
        command.Parameters.AddWithValue("@key", contentKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ClearEmbeddingDirtyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE files SET embedding_needs_reindex = 0
            WHERE content_key = @key AND size = @size AND modified_utc_ticks = @modified;
            """;
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<long>> ReadSemanticChunkIdsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM semantic_chunks WHERE content_key = @key ORDER BY id;";
        command.Parameters.AddWithValue("@key", contentKey);
        var ids = new List<long>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    private static async Task DeleteSemanticDocumentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM semantic_documents WHERE content_key = @key;";
        command.Parameters.AddWithValue("@key", contentKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertSemanticDocumentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        string sourceTextHash,
        string modelVersion,
        int status,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO semantic_documents(
                content_key, source_size, source_modified_utc_ticks, source_text_hash,
                model_version, embedded_utc_ticks, status, error_code)
            VALUES(@key, @size, @modified, @hash, @model, @embedded, @status, @error)
            ON CONFLICT(content_key) DO UPDATE SET
                source_size = excluded.source_size,
                source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                source_text_hash = excluded.source_text_hash,
                model_version = excluded.model_version,
                embedded_utc_ticks = excluded.embedded_utc_ticks,
                status = excluded.status,
                error_code = excluded.error_code;
            """;
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        command.Parameters.AddWithValue("@hash", sourceTextHash);
        command.Parameters.AddWithValue("@model", modelVersion);
        command.Parameters.AddWithValue("@embedded", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<VisualStoreResult> StoreVisualResultAsync(
        string contentKey,
        long size,
        DateTime modifiedUtc,
        string modelVersion,
        float[]? embedding,
        int status,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(connection, transaction, contentKey, size, modifiedUtc, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new VisualStoreResult(false, null, null);
            }

            long? previousId = null;
            await using (SqliteCommand read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT id FROM visual_documents WHERE content_key = @key AND status = 1;";
                read.Parameters.AddWithValue("@key", contentKey);
                object? value = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (value is long existingId) previousId = existingId;
            }

            long id;
            await using (SqliteCommand upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO visual_documents(
                        content_key, source_size, source_modified_utc_ticks, model_version,
                        embedding, processed_utc_ticks, status, error_code)
                    VALUES(@key, @size, @modified, @model, @embedding, @processed, @status, @error)
                    ON CONFLICT(content_key) DO UPDATE SET
                        source_size = excluded.source_size,
                        source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                        model_version = excluded.model_version,
                        embedding = excluded.embedding,
                        processed_utc_ticks = excluded.processed_utc_ticks,
                        status = excluded.status,
                        error_code = excluded.error_code
                    RETURNING id;
                    """;
                upsert.Parameters.AddWithValue("@key", contentKey);
                upsert.Parameters.AddWithValue("@size", size);
                upsert.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
                upsert.Parameters.AddWithValue("@model", modelVersion);
                upsert.Parameters.Add("@embedding", SqliteType.Blob).Value = embedding is null ? DBNull.Value : SerializeEmbedding(embedding);
                upsert.Parameters.AddWithValue("@processed", DateTime.UtcNow.Ticks);
                upsert.Parameters.AddWithValue("@status", status);
                upsert.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
                id = (long)(await upsert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The visual embedding id was not returned."));
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            StoredVisualEmbedding? added = embedding is null ? null : new StoredVisualEmbedding(id, contentKey, embedding);
            return new VisualStoreResult(true, previousId, added);
        }
        finally { _writerGate.Release(); }
    }

    private async Task<FaceStoreResult> StoreFaceResultAsync(
        string contentKey,
        long size,
        DateTime modifiedUtc,
        string modelVersion,
        IReadOnlyList<DetectedFaceEmbedding> faces,
        int status,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(connection, transaction, contentKey, size, modifiedUtc, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new FaceStoreResult(false, [], []);
            }

            var removed = new List<long>();
            await using (SqliteCommand read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT e.id FROM face_embeddings e JOIN face_documents d ON d.id = e.document_id WHERE d.content_key = @key;";
                read.Parameters.AddWithValue("@key", contentKey);
                await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) removed.Add(reader.GetInt64(0));
            }

            long documentId;
            await using (SqliteCommand upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO face_documents(content_key, source_size, source_modified_utc_ticks, model_version,
                        processed_utc_ticks, status, error_code)
                    VALUES(@key, @size, @modified, @model, @processed, @status, @error)
                    ON CONFLICT(content_key) DO UPDATE SET source_size = excluded.source_size,
                        source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                        model_version = excluded.model_version, processed_utc_ticks = excluded.processed_utc_ticks,
                        status = excluded.status, error_code = excluded.error_code
                    RETURNING id;
                    """;
                upsert.Parameters.AddWithValue("@key", contentKey); upsert.Parameters.AddWithValue("@size", size);
                upsert.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
                upsert.Parameters.AddWithValue("@model", modelVersion); upsert.Parameters.AddWithValue("@processed", DateTime.UtcNow.Ticks);
                upsert.Parameters.AddWithValue("@status", status); upsert.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
                documentId = (long)(await upsert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }
            await using (SqliteCommand delete = connection.CreateCommand())
            {
                delete.Transaction = transaction; delete.CommandText = "DELETE FROM face_embeddings WHERE document_id = @document;";
                delete.Parameters.AddWithValue("@document", documentId); await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var added = new List<StoredFaceEmbedding>(faces.Count);
            foreach (DetectedFaceEmbedding face in faces.OrderBy(static item => item.Ordinal))
            {
                long id;
                await using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO face_embeddings(document_id, ordinal, bound_x, bound_y, bound_width, bound_height, confidence, embedding)
                    VALUES(@document, @ordinal, @x, @y, @width, @height, @confidence, @embedding) RETURNING id;
                    """;
                insert.Parameters.AddWithValue("@document", documentId); insert.Parameters.AddWithValue("@ordinal", face.Ordinal);
                insert.Parameters.AddWithValue("@x", face.Bounds.X); insert.Parameters.AddWithValue("@y", face.Bounds.Y);
                insert.Parameters.AddWithValue("@width", face.Bounds.Width); insert.Parameters.AddWithValue("@height", face.Bounds.Height);
                insert.Parameters.AddWithValue("@confidence", face.Confidence);
                insert.Parameters.Add("@embedding", SqliteType.Blob).Value = SerializeEmbedding(face.Embedding);
                id = (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                added.Add(new StoredFaceEmbedding(id, documentId, contentKey, face.Ordinal, face.Bounds, face.Confidence, face.Embedding));
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new FaceStoreResult(true, removed, added);
        }
        finally { _writerGate.Release(); }
    }

    private async Task<bool> StoreMediaResultAsync(
        string contentKey,
        long size,
        DateTime modifiedUtc,
        string modelVersion,
        TimeSpan duration,
        IReadOnlyList<MediaTranscriptSegment> segments,
        int status,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelVersion);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await HasMatchingContentSourceAsync(connection, transaction, contentKey, size, modifiedUtc, cancellationToken).ConfigureAwait(false))
            { await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false); return false; }

            await using (SqliteCommand deleteFts = connection.CreateCommand())
            {
                deleteFts.Transaction = transaction;
                deleteFts.CommandText = "DELETE FROM media_fts WHERE content_key = @key;";
                deleteFts.Parameters.AddWithValue("@key", contentKey);
                await deleteFts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await using (SqliteCommand deleteSegments = connection.CreateCommand())
            {
                deleteSegments.Transaction = transaction;
                deleteSegments.CommandText = "DELETE FROM media_segments WHERE content_key = @key;";
                deleteSegments.Parameters.AddWithValue("@key", contentKey);
                await deleteSegments.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await using (SqliteCommand upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO media_documents(content_key, source_size, source_modified_utc_ticks, model_version,
                        duration_ms, processed_utc_ticks, status, error_code)
                    VALUES(@key, @size, @modified, @model, @duration, @processed, @status, @error)
                    ON CONFLICT(content_key) DO UPDATE SET
                        source_size = excluded.source_size,
                        source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                        model_version = excluded.model_version,
                        duration_ms = excluded.duration_ms,
                        processed_utc_ticks = excluded.processed_utc_ticks,
                        status = excluded.status,
                        error_code = excluded.error_code;
                    """;
                upsert.Parameters.AddWithValue("@key", contentKey);
                upsert.Parameters.AddWithValue("@size", size);
                upsert.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
                upsert.Parameters.AddWithValue("@model", modelVersion);
                upsert.Parameters.AddWithValue("@duration", checked((long)Math.Clamp(duration.TotalMilliseconds, 0, long.MaxValue)));
                upsert.Parameters.AddWithValue("@processed", DateTime.UtcNow.Ticks);
                upsert.Parameters.AddWithValue("@status", status);
                upsert.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (status == 1)
            {
                for (int ordinal = 0; ordinal < segments.Count; ordinal++)
                {
                    MediaTranscriptSegment segment = segments[ordinal];
                    long start = checked((long)Math.Clamp(segment.Start.TotalMilliseconds, 0, long.MaxValue));
                    long end = checked((long)Math.Clamp(segment.End.TotalMilliseconds, start, long.MaxValue));
                    long segmentId;
                    await using (SqliteCommand insert = connection.CreateCommand())
                    {
                        insert.Transaction = transaction;
                        insert.CommandText = """
                            INSERT INTO media_segments(content_key, ordinal, start_ms, end_ms, segment_text)
                            VALUES(@key, @ordinal, @start, @end, @text)
                            RETURNING id;
                            """;
                        insert.Parameters.AddWithValue("@key", contentKey);
                        insert.Parameters.AddWithValue("@ordinal", ordinal);
                        insert.Parameters.AddWithValue("@start", start);
                        insert.Parameters.AddWithValue("@end", end);
                        insert.Parameters.AddWithValue("@text", segment.Text);
                        segmentId = (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                            ?? throw new InvalidOperationException("Media segment id was not returned."));
                    }
                    await using SqliteCommand fts = connection.CreateCommand();
                    fts.Transaction = transaction;
                    fts.CommandText = """
                        INSERT INTO media_fts(segment_id, content_key, start_ms, end_ms, body)
                        VALUES(@id, @key, @start, @end, @text);
                        """;
                    fts.Parameters.AddWithValue("@id", segmentId);
                    fts.Parameters.AddWithValue("@key", contentKey);
                    fts.Parameters.AddWithValue("@start", start);
                    fts.Parameters.AddWithValue("@end", end);
                    fts.Parameters.AddWithValue("@text", segment.Text);
                    await fts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _writerGate.Release(); }
    }

    private static byte[] SerializeEmbedding(float[] embedding)
    {
        ArgumentNullException.ThrowIfNull(embedding);
        return MemoryMarshal.AsBytes(embedding.AsSpan()).ToArray();
    }

    private static float[] DeserializeEmbedding(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0)
        {
            throw new InvalidDataException("Stored semantic embedding has an invalid byte length.");
        }

        return MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray();
    }

    private static string FormatMediaTimestamp(long milliseconds)
    {
        TimeSpan value = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes:00}:{value.Seconds:00}";
    }

    private static string BuildFtsQuery(string query)
    {
        var terms = new List<(string Text, bool Phrase)>();
        var current = new StringBuilder();
        bool inQuotes = false;
        bool quotedTerm = false;
        foreach (char character in query.Trim())
        {
            if (character == '"')
            {
                if (inQuotes)
                {
                    if (current.Length > 0)
                    {
                        terms.Add((current.ToString(), true));
                        current.Clear();
                    }

                    inQuotes = false;
                    quotedTerm = false;
                }
                else
                {
                    if (current.Length > 0)
                    {
                        terms.Add((current.ToString(), quotedTerm));
                        current.Clear();
                    }

                    inQuotes = true;
                    quotedTerm = true;
                }

                continue;
            }

            if (char.IsWhiteSpace(character) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    terms.Add((current.ToString(), quotedTerm));
                    current.Clear();
                    quotedTerm = false;
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            terms.Add((current.ToString(), inQuotes || quotedTerm));
        }

        return string.Join(
            " AND ",
            terms.Where(term => !string.IsNullOrWhiteSpace(term.Text)).Select(term =>
            {
                string escaped = term.Text.Replace("\"", "\"\"", StringComparison.Ordinal);
                return term.Phrase ? $"\"{escaped}\"" : $"\"{escaped}\"*";
            }));
    }

    private static string QuoteFtsPhrase(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static string BuildFolderRollupCte() => """
        WITH RECURSIVE folder_rollup(folder_path, item_size) AS (
            SELECT parent_normalized_path, size
            FROM files
            WHERE is_directory = 0 AND parent_normalized_path IS NOT NULL
            UNION ALL
            SELECT parent.parent_normalized_path, child.item_size
            FROM folder_rollup child
            JOIN files parent ON parent.normalized_path = child.folder_path AND parent.is_directory = 1
            WHERE parent.parent_normalized_path IS NOT NULL
        ), folder_totals AS (
            SELECT folder_path, SUM(item_size) AS total_size
            FROM folder_rollup
            GROUP BY folder_path
        ), storage_items AS (
            SELECT f.id, f.name, f.full_path, f.normalized_name, f.normalized_path, f.extension,
                f.size AS item_size, f.modified_utc_ticks, 0 AS is_directory,
                COALESCE(v.is_online, 1) AS volume_online
            FROM files f
            LEFT JOIN volumes v ON v.id = f.volume_id
            WHERE f.is_directory = 0
            UNION ALL
            SELECT f.id, f.name, f.full_path, f.normalized_name, f.normalized_path, f.extension,
                totals.total_size AS item_size, f.modified_utc_ticks, 1 AS is_directory,
                COALESCE(v.is_online, 1) AS volume_online
            FROM folder_totals totals
            JOIN files f ON f.normalized_path = totals.folder_path AND f.is_directory = 1
            LEFT JOIN volumes v ON v.id = f.volume_id
        )
        """;

    private static string BuildCollectionPredicate(SmartCollectionKind kind) => kind switch
    {
        SmartCollectionKind.AllFiles => "1 = 1",
        SmartCollectionKind.Documents => "f.is_directory = 0 AND f.extension IN ('.TXT','.MD','.MARKDOWN','.PDF','.DOC','.DOCX','.RTF','.ODT','.XLS','.XLSX','.ODS','.CSV','.PPT','.PPTX','.ODP','.EPUB')",
        SmartCollectionKind.Images => "f.is_directory = 0 AND f.extension IN ('.PNG','.JPG','.JPEG','.GIF','.BMP','.TIF','.TIFF','.WEBP','.HEIC','.HEIF','.SVG','.ICO','.RAW','.DNG')",
        SmartCollectionKind.Screenshots => "f.is_directory = 0 AND f.extension IN ('.PNG','.JPG','.JPEG','.GIF','.BMP','.TIF','.TIFF','.WEBP','.HEIC','.HEIF') AND (f.normalized_name LIKE '%SCREENSHOT%' OR f.normalized_name LIKE '%SCREEN SHOT%' OR f.normalized_name LIKE '%SCREEN-SHOT%' OR f.normalized_name LIKE '%CAPTURE%' OR f.normalized_name LIKE '%لقطة%')",
        SmartCollectionKind.Videos => "f.is_directory = 0 AND f.extension IN ('.MP4','.MKV','.AVI','.MOV','.WMV','.M4V','.WEBM','.MPEG','.MPG','.3GP')",
        SmartCollectionKind.Audio => "f.is_directory = 0 AND f.extension IN ('.MP3','.WAV','.FLAC','.M4A','.AAC','.OGG','.WMA','.OPUS','.AIFF')",
        SmartCollectionKind.Code => "f.is_directory = 0 AND f.extension IN ('.CS','.VB','.FS','.CPP','.CC','.C','.H','.HPP','.JAVA','.KT','.KTS','.JS','.JSX','.TS','.TSX','.PY','.RB','.GO','.RS','.PHP','.SWIFT','.SQL','.PS1','.BAT','.CMD','.SH','.BASH','.ZSH','.HTML','.HTM','.CSS','.SCSS','.SASS','.LESS','.XAML','.XML','.JSON','.YAML','.YML','.TOML','.INI','.CONFIG','.PROPS','.TARGETS','.CSPROJ','.FSPROJ','.VBPROJ','.SLN')",
        SmartCollectionKind.Archives => "f.is_directory = 0 AND f.extension IN ('.ZIP','.7Z','.RAR','.TAR','.GZ','.BZ2','.XZ','.CAB','.ISO')",
        SmartCollectionKind.Installers => "f.is_directory = 0 AND f.extension IN ('.EXE','.MSI','.MSIX','.MSIXBUNDLE','.APPX','.APPXBUNDLE','.MST')",
        SmartCollectionKind.Recent => "f.is_directory = 0 AND f.modified_utc_ticks >= @recentTicks",
        SmartCollectionKind.LargeFiles => "f.is_directory = 0 AND f.size >= @largeBytes",
        SmartCollectionKind.OldLargeFiles => "f.is_directory = 0 AND f.size >= @oldLargeBytes AND f.modified_utc_ticks < @oldTicks",
        SmartCollectionKind.OfflineDrives => "COALESCE(v.is_online, 1) = 0",
        SmartCollectionKind.Unsorted => "f.is_directory = 0 AND (f.extension = '' OR f.extension NOT IN ('.TXT','.MD','.MARKDOWN','.PDF','.DOC','.DOCX','.RTF','.ODT','.XLS','.XLSX','.ODS','.CSV','.PPT','.PPTX','.ODP','.EPUB','.PNG','.JPG','.JPEG','.GIF','.BMP','.TIF','.TIFF','.WEBP','.HEIC','.HEIF','.SVG','.ICO','.RAW','.DNG','.MP4','.MKV','.AVI','.MOV','.WMV','.M4V','.WEBM','.MPEG','.MPG','.3GP','.MP3','.WAV','.FLAC','.M4A','.AAC','.OGG','.WMA','.OPUS','.AIFF','.CS','.VB','.FS','.CPP','.CC','.C','.H','.HPP','.JAVA','.KT','.KTS','.JS','.JSX','.TS','.TSX','.PY','.RB','.GO','.RS','.PHP','.SWIFT','.SQL','.PS1','.BAT','.CMD','.SH','.BASH','.ZSH','.HTML','.HTM','.CSS','.SCSS','.SASS','.LESS','.XAML','.XML','.JSON','.YAML','.YML','.TOML','.INI','.CONFIG','.PROPS','.TARGETS','.CSPROJ','.FSPROJ','.VBPROJ','.SLN','.ZIP','.7Z','.RAR','.TAR','.GZ','.BZ2','.XZ','.CAB','.ISO','.EXE','.MSI','.MSIX','.MSIXBUNDLE','.APPX','.APPXBUNDLE','.MST'))",
        SmartCollectionKind.Duplicates => "0 = 1",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown smart collection."),
    };

    private static void AddCollectionParameters(SqliteCommand command, DateTime utcNow)
    {
        DateTime normalizedNow = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        command.Parameters.AddWithValue("@recentTicks", normalizedNow.AddDays(-30).Ticks);
        command.Parameters.AddWithValue("@oldTicks", normalizedNow.AddDays(-365).Ticks);
        command.Parameters.AddWithValue("@largeBytes", 1L * 1024 * 1024 * 1024);
        command.Parameters.AddWithValue("@oldLargeBytes", 500L * 1024 * 1024);
    }

    private static void BindDuplicateHash(
        SqliteCommand command,
        string contentKey,
        long size,
        DateTime modifiedUtc,
        string hash,
        DateTime processedUtc)
    {
        command.Parameters.AddWithValue("@key", contentKey);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modified", modifiedUtc.ToUniversalTime().Ticks);
        command.Parameters.AddWithValue("@hash", hash);
        command.Parameters.AddWithValue("@processed", processedUtc.ToUniversalTime().Ticks);
    }

    private static StoredFaceEmbedding ReadStoredFace(SqliteDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3),
        new FaceBounds(reader.GetFloat(4), reader.GetFloat(5), reader.GetFloat(6), reader.GetFloat(7)),
        reader.GetFloat(8), DeserializeEmbedding((byte[])reader[9]));

    private static bool IsPathWithin(string candidate, string folder)
    {
        string fullCandidate = Path.GetFullPath(candidate);
        string fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return string.Equals(fullCandidate, fullFolder, StringComparison.OrdinalIgnoreCase)
            || fullCandidate.StartsWith(fullFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string LimitErrorCode(string errorCode)
    {
        string normalized = string.IsNullOrWhiteSpace(errorCode) ? "hash_failed" : errorCode.Trim();
        return normalized[..Math.Min(normalized.Length, 128)];
    }

    private static string FormatByteCount(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.CurrentCulture, $"{value:0.#} {units[unit]}");
    }

    private static string FormatJournalId(ulong journalId) => journalId.ToString("X16", CultureInfo.InvariantCulture);

    private static ulong ParseJournalId(string value) => ulong.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static string EscapeLike(string value) => value
        .Replace("!", "!!", StringComparison.Ordinal)
        .Replace("%", "!%", StringComparison.Ordinal)
        .Replace("_", "!_", StringComparison.Ordinal);

    private sealed record NormalizedIndexRoot(string Path, string NormalizedPath);
}
