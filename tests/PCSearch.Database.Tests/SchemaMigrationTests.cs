using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class SchemaMigrationTests
{
    [Fact]
    public async Task VersionOneDatabaseMigratesInPlaceAndPreservesIndexedRows()
    {
        using var folder = new TemporaryFolder();
        string databasePath = Path.Combine(folder.Path, "legacy.db");
        await CreateVersionOneDatabaseAsync(databasePath, folder.Path);

        await using var store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();

        Assert.Single(await store.SearchAsync("legacy-file"));
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using SqliteCommand version = connection.CreateCommand();
        version.CommandText = "SELECT MAX(version) FROM schema_migrations;";
        Assert.Equal(14L, (long?)await version.ExecuteScalarAsync());

        await using SqliteCommand identityIndex = connection.CreateCommand();
        identityIndex.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_files_volume_identity';";
        Assert.Equal(1L, (long?)await identityIndex.ExecuteScalarAsync());

        await using SqliteCommand fullTextTable = connection.CreateCommand();
        fullTextTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='content_fts';";
        Assert.Equal(1L, (long?)await fullTextTable.ExecuteScalarAsync());

        await using SqliteCommand ocrTable = connection.CreateCommand();
        ocrTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ocr_documents';";
        Assert.Equal(1L, (long?)await ocrTable.ExecuteScalarAsync());

        await using SqliteCommand semanticTable = connection.CreateCommand();
        semanticTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='semantic_documents';";
        Assert.Equal(1L, (long?)await semanticTable.ExecuteScalarAsync());

        await using SqliteCommand duplicateTable = connection.CreateCommand();
        duplicateTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='duplicate_hashes';";
        Assert.Equal(1L, (long?)await duplicateTable.ExecuteScalarAsync());

        await using SqliteCommand organizerTable = connection.CreateCommand();
        organizerTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='organizer_operation_items';";
        Assert.Equal(1L, (long?)await organizerTable.ExecuteScalarAsync());

        await using SqliteCommand visualTable = connection.CreateCommand();
        visualTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='visual_documents';";
        Assert.Equal(1L, (long?)await visualTable.ExecuteScalarAsync());

        await using SqliteCommand mediaTable = connection.CreateCommand();
        mediaTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='media_documents';";
        Assert.Equal(1L, (long?)await mediaTable.ExecuteScalarAsync());

        await using SqliteCommand mediaFtsTable = connection.CreateCommand();
        mediaFtsTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='media_fts';";
        Assert.Equal(1L, (long?)await mediaFtsTable.ExecuteScalarAsync());

        await using SqliteCommand fileFtsTable = connection.CreateCommand();
        fileFtsTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='file_fts';";
        Assert.Equal(1L, (long?)await fileFtsTable.ExecuteScalarAsync());

        await using SqliteCommand faceTable = connection.CreateCommand();
        faceTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='face_embeddings';";
        Assert.Equal(1L, (long?)await faceTable.ExecuteScalarAsync());
    }

    [Fact]
    public async Task VersionFourFullTextDatabaseMigratesWithoutLosingIndexedContent()
    {
        using var folder = new TemporaryFolder();
        string databasePath = Path.Combine(folder.Path, "phase3.db");
        string rootPath = Path.Combine(folder.Path, "root");
        await using (var phase4Store = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance))
        {
            await phase4Store.InitializeAsync();
            IndexRoot root = await phase4Store.GetOrCreateRootAsync(rootPath);
            DateTime modified = DateTime.UtcNow;
            string filePath = Path.Combine(rootPath, "preserved.txt");
            long scan = await phase4Store.BeginScanAsync(root.Id);
            await phase4Store.UpsertAsync(root.Id, scan, new FileMetadata(
                "preserved.txt",
                filePath,
                PathNormalizer.NormalizeSearchText("preserved.txt"),
                PathNormalizer.NormalizePath(filePath),
                ".TXT",
                24,
                modified,
                modified,
                modified,
                FileAttributes.Normal,
                false,
                ContentNeedsReindex: true));
            await phase4Store.CompleteScanAsync(root.Id, scan);
            ContentIndexCandidate candidate = Assert.Single(await phase4Store.GetPendingContentAsync([".TXT"], "phase3-v1"));
            Assert.True(await phase4Store.StoreExtractedContentAsync(new ExtractedContent(
                candidate.ContentKey,
                candidate.Size,
                candidate.ModifiedUtc,
                "phase3-v1",
                "phase-three-preserved-token")));
        }

        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using SqliteCommand downgrade = connection.CreateCommand();
            downgrade.CommandText = """
                CREATE TEMP TABLE fts5_backup AS SELECT content_key, content_body FROM content_fts;
                DROP TABLE content_fts;
                CREATE VIRTUAL TABLE content_fts USING fts5(
                    content_key UNINDEXED,
                    body,
                    tokenize = 'unicode61 remove_diacritics 2'
                );
                INSERT INTO content_fts(content_key, body) SELECT content_key, content_body FROM fts5_backup;
                DROP TABLE fts5_backup;
                DROP TABLE ocr_documents;
                DROP TABLE semantic_chunks;
                DROP TABLE semantic_documents;
                DROP TABLE duplicate_hashes;
                DROP TABLE organizer_operation_items;
                DROP TABLE organizer_operations;
                DROP TABLE visual_documents;
                DROP TABLE media_fts;
                DROP TABLE media_segments;
                DROP TABLE media_documents;
                DROP TRIGGER files_file_fts_insert;
                DROP TRIGGER files_file_fts_delete;
                DROP TRIGGER files_file_fts_update;
                DROP TABLE file_fts;
                DROP INDEX ix_files_parent_path;
                ALTER TABLE files DROP COLUMN parent_normalized_path;
                DROP TABLE face_cluster_members;
                DROP TABLE people_clusters;
                DROP TABLE face_embeddings;
                DROP TABLE face_documents;
                DROP VIEW derived_index_candidates;
                DROP TABLE scan_pending_directories;
                DROP TABLE scan_sessions;
                DELETE FROM schema_migrations WHERE version IN (5, 6, 7, 8, 9, 10, 11, 12, 13, 14);
                UPDATE files SET ocr_needs_reindex = 0;
                UPDATE files SET embedding_needs_reindex = 0;
                """;
            await downgrade.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        await using var migrated = new SqliteIndexStore(databasePath, NullLogger<SqliteIndexStore>.Instance);
        await migrated.InitializeAsync();
        SearchResult result = Assert.Single(await migrated.SearchAsync("phase-three-preserved-token"));
        Assert.Equal(SearchMatchKind.Content, result.MatchKind);

        await using var verifyConnection = new SqliteConnection($"Data Source={databasePath}");
        await verifyConnection.OpenAsync();
        await using SqliteCommand version = verifyConnection.CreateCommand();
        version.CommandText = "SELECT MAX(version) FROM schema_migrations;";
        Assert.Equal(14L, (long?)await version.ExecuteScalarAsync());

        Assert.Single(await migrated.GetPendingSemanticAsync("semantic-v1"));
    }

    private static async Task CreateVersionOneDatabaseAsync(string databasePath, string basePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys=ON;
            CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY, applied_utc_ticks INTEGER NOT NULL);
            CREATE TABLE index_roots(
                id INTEGER PRIMARY KEY, path TEXT NOT NULL, normalized_path TEXT NOT NULL COLLATE BINARY UNIQUE,
                scan_version INTEGER NOT NULL DEFAULT 0, enabled INTEGER NOT NULL DEFAULT 1, created_utc_ticks INTEGER NOT NULL);
            CREATE TABLE files(
                id INTEGER PRIMARY KEY, root_id INTEGER NOT NULL REFERENCES index_roots(id) ON DELETE CASCADE,
                name TEXT NOT NULL, full_path TEXT NOT NULL, normalized_name TEXT NOT NULL COLLATE BINARY,
                normalized_path TEXT NOT NULL COLLATE BINARY UNIQUE, extension TEXT NOT NULL, size INTEGER NOT NULL,
                created_utc_ticks INTEGER NOT NULL, modified_utc_ticks INTEGER NOT NULL, last_seen_utc_ticks INTEGER NOT NULL,
                attributes INTEGER NOT NULL, is_directory INTEGER NOT NULL, scan_version INTEGER NOT NULL);
            INSERT INTO schema_migrations VALUES(1, @now);
            INSERT INTO index_roots VALUES(1, @root, upper(@root), 1, 1, @now);
            INSERT INTO files VALUES(
                1, 1, 'legacy-file.txt', @file, 'LEGACY-FILE.TXT', upper(@file), '.TXT', 6,
                @now, @now, @now, 0, 0, 1);
            """;
        string root = Path.Combine(basePath, "root");
        string file = Path.Combine(root, "legacy-file.txt");
        command.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("@root", root);
        command.Parameters.AddWithValue("@file", file);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.MigrationTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
