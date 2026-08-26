using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Core.Utilities;
using PCSearch.Database;
using PCSearch.Face;
using PCSearch.VectorSearch;

namespace PCSearch.Face.Tests;

public sealed class FacePersistenceAndClusteringTests
{
    [Theory]
    [InlineData(VectorSearchBackend.ExistingHnsw)]
    [InlineData(VectorSearchBackend.Zvec)]
    public async Task MultipleFacesPersistSearchGroupReopenAndDelete(VectorSearchBackend backend)
    {
        FaceTestPaths paths = FaceTestPaths.Find(); using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "faces.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        (FaceIndexCandidate one, FaceIndexCandidate two) = await AddTwoFilesAsync(store, folder.Path);
        FaceStoreResult first = await store.StoreFaceEmbeddingsAsync(Document(one, [Face(0, Unit(0)), Face(1, Unit(1))]));
        FaceStoreResult second = await store.StoreFaceEmbeddingsAsync(Document(two, [Face(0, Unit(0, 0.02f))]));
        Assert.Equal(2, first.AddedFaces.Count); Assert.Single(second.AddedFaces);

        FaceIndexingOptions options = paths.Options(Path.Combine(folder.Path, "faces.hnsw")) with { VectorBackend = backend };
        await using (var vectors = new FaceVectorIndex(store, options))
        {
            await vectors.EnsureInitializedAsync();
            IReadOnlyList<FaceEmbeddingMatch> grouped = await vectors.SearchAsync(Unit(0), 10, groupBySource: true);
            Assert.Equal(2, grouped.Count);
        }
        await using (var reopened = new FaceVectorIndex(store, options))
        {
            await reopened.EnsureInitializedAsync(); Assert.Equal(3, reopened.Count);
        }
        FaceSearchResult best = Assert.Single((await store.GetFaceResultsAsync([new FaceEmbeddingMatch(second.AddedFaces[0].Id, 0.99f)], 1)));
        Assert.Equal(two.FileId, best.File.Id);
        await store.DeleteAllFaceDataAsync(); Assert.Empty(await store.ReadFaceEmbeddingsAsync());
    }

    [Fact]
    public async Task SelectedAndExcludedFoldersLabelsAndClusteringRemainLocal()
    {
        FaceTestPaths paths = FaceTestPaths.Find(); using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "people.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        (FaceIndexCandidate one, FaceIndexCandidate two) = await AddTwoFilesAsync(store, folder.Path);
        IReadOnlyList<FaceIndexCandidate> included = await store.GetPendingFacesAsync([".PNG"], LocalFaceCapabilities.Version,
            [folder.Path], [Path.GetDirectoryName(two.FullPath)!], 10);
        Assert.Single(included); Assert.Equal(one.FileId, included[0].FileId);

        FaceStoreResult a = await store.StoreFaceEmbeddingsAsync(Document(one, [Face(0, Unit(0))]));
        FaceStoreResult b = await store.StoreFaceEmbeddingsAsync(Document(two, [Face(0, Unit(0, 0.03f)), Face(1, Unit(5))]));
        FaceIndexingOptions options = paths.Options(Path.Combine(folder.Path, "people.hnsw"));
        await using var worker = new FaceWorkerClient(options);
        await using var vectors = new FaceVectorIndex(store, options);
        var settingsStore = new JsonFaceSettingsStore(Path.Combine(folder.Path, "face-settings.json"));
        using var service = new FaceIndexingService(store, worker, vectors, options, settingsStore, NullLogger<FaceIndexingService>.Instance);
        await service.ReclusterPeopleAsync(0.90f);
        PeopleCluster cluster = Assert.Single(await service.GetPeopleAsync());
        Assert.Equal(2, cluster.FaceCount); Assert.Equal(2, cluster.PhotoCount);
        await service.SetPersonLabelAsync(cluster.Id, "أحمد");
        Assert.Equal("أحمد", Assert.Single(await service.GetPeopleAsync()).UserLabel);
        await service.ReclusterPeopleAsync(0.90f);
        Assert.Equal("أحمد", Assert.Single(await service.GetPeopleAsync()).UserLabel);
        await service.ClearPersonLabelsAsync(); Assert.Null(Assert.Single(await service.GetPeopleAsync()).UserLabel);
        await service.SetSettingsAsync(new FaceSettings(FaceIndexScope.SelectedFolders, [folder.Path]));
        await service.DeleteAllFaceDataAsync(); Assert.Empty(await service.GetPeopleAsync());
        Assert.Equal(FaceIndexScope.Off, service.Settings.Scope);
        Assert.Equal(FaceIndexScope.Off, (await settingsStore.LoadAsync()).Scope);
        Assert.NotEmpty(a.AddedFaces); Assert.NotEmpty(b.AddedFaces);
    }

    [Fact]
    public async Task AdjustableThresholdFiltersBorderlinePossibleMatches()
    {
        FaceTestPaths paths = FaceTestPaths.Find(); using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(Path.Combine(folder.Path, "threshold.db"), NullLogger<SqliteIndexStore>.Instance);
        await store.InitializeAsync();
        (FaceIndexCandidate one, FaceIndexCandidate two) = await AddTwoFilesAsync(store, folder.Path);
        FaceStoreResult query = await store.StoreFaceEmbeddingsAsync(Document(one, [Face(0, Unit(0))]));
        await store.StoreFaceEmbeddingsAsync(Document(two, [Face(0, Unit(0, 0.50f))]));
        FaceIndexingOptions options = paths.Options(Path.Combine(folder.Path, "threshold.hnsw"));
        await using var worker = new FaceWorkerClient(options);
        await using var vectors = new FaceVectorIndex(store, options);
        var settingsStore = new JsonFaceSettingsStore(Path.Combine(folder.Path, "threshold-settings.json"));
        using var service = new FaceIndexingService(store, worker, vectors, options, settingsStore, NullLogger<FaceIndexingService>.Instance);

        await service.SetSettingsAsync(new FaceSettings(FaceIndexScope.Off, SearchThreshold: 0.60f));
        Assert.Single(await service.SearchByFaceIdAsync(query.AddedFaces[0].Id));
        await service.SetSettingsAsync(service.Settings with { SearchThreshold = 0.95f });
        Assert.Empty(await service.SearchByFaceIdAsync(query.AddedFaces[0].Id));
    }

    private static async Task<(FaceIndexCandidate One, FaceIndexCandidate Two)> AddTwoFilesAsync(SqliteIndexStore store, string rootPath)
    {
        string firstFolder = Path.Combine(rootPath, "صور"); string secondFolder = Path.Combine(rootPath, "مستبعد");
        Directory.CreateDirectory(firstFolder); Directory.CreateDirectory(secondFolder);
        string one = Path.Combine(firstFolder, "واحد.png"), two = Path.Combine(secondFolder, "اثنان.png");
        await File.WriteAllBytesAsync(one, [1]); await File.WriteAllBytesAsync(two, [2]);
        IndexRoot root = await store.GetOrCreateRootAsync(rootPath); long scan = await store.BeginScanAsync(root.Id);
        foreach (string path in new[] { one, two })
        {
            var info = new FileInfo(path);
            await store.UpsertAsync(root.Id, scan, new FileMetadata(Path.GetFileName(path), path,
                PathNormalizer.NormalizeSearchText(Path.GetFileName(path)), PathNormalizer.NormalizePath(path), ".PNG",
                info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc, DateTime.UtcNow, info.Attributes, false));
        }
        await store.CompleteScanAsync(root.Id, scan);
        IReadOnlyList<FaceIndexCandidate> candidates = await store.GetPendingFacesAsync([".PNG"], LocalFaceCapabilities.Version, [], [], 10);
        return (candidates.Single(item => item.FullPath == one), candidates.Single(item => item.FullPath == two));
    }

    private static FaceEmbeddingDocument Document(FaceIndexCandidate candidate, IReadOnlyList<DetectedFaceEmbedding> faces) =>
        new(candidate.ContentKey, candidate.Size, candidate.ModifiedUtc, LocalFaceCapabilities.Version, faces);
    private static DetectedFaceEmbedding Face(int ordinal, float[] embedding) => new(ordinal, new FaceBounds(0.1f, 0.1f, 0.4f, 0.4f), 0.99f, embedding);
    private static float[] Unit(int axis, float adjacent = 0)
    {
        var values = new float[LocalFaceCapabilities.Dimensions]; values[axis] = 1; if (adjacent > 0) values[(axis + 1) % values.Length] = adjacent;
        float norm = MathF.Sqrt(values.Sum(static value => value * value)); for (int i = 0; i < values.Length; i++) values[i] /= norm; return values;
    }
}
