using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;

if (args.Length != 2)
{
    return 2;
}

string databasePath = Path.GetFullPath(args[0]);
string rootPath = Path.GetFullPath(args[1]);
await using var store = new SqliteIndexStore(
    databasePath,
    NullLogger<SqliteIndexStore>.Instance,
    applied =>
    {
        if (applied == 1)
        {
            Environment.FailFast("PCSearch controlled crash after mutation and before checkpoint.");
        }
    });
await store.InitializeAsync();
IndexRoot root = await store.GetOrCreateRootAsync(rootPath);
IndexedVolume volume = await store.UpsertVolumeAsync(new VolumeDescriptor(
    "CRASH-TEST|12345678",
    "\\\\?\\Volume{99999999-8888-7777-6666-555555555555}\\",
    "NTFS",
    "12345678",
    Path.GetPathRoot(rootPath)!,
    "Crash Test",
    true,
    false,
    false,
    true));
DateTime now = DateTime.UtcNow;
string path = Path.Combine(rootPath, "crash-replay.txt");
var metadata = new FileMetadata(
    "crash-replay.txt",
    path,
    PathNormalizer.NormalizeSearchText("crash-replay.txt"),
    PathNormalizer.NormalizePath(path),
    ".TXT",
    1,
    now,
    now,
    now,
    FileAttributes.Normal,
    false,
    "000000000000CAFE");
await store.ApplyJournalBatchAsync(
    root.Id,
    volume.Id,
    55,
    200,
    [new IndexMutation(IndexMutationKind.Upsert, metadata.FileReference!, metadata)]);
return 0;
