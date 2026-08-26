using PCSearch.VectorSearch;
using System.Diagnostics;
using System.Text.Json;

namespace PCSearch.VectorSearch.Tests;

public sealed class VectorEngineAcceptanceTests
{
    [Theory]
    [InlineData(VectorSearchBackend.ExistingHnsw)]
    [InlineData(VectorSearchBackend.Zvec)]
    public async Task CreateApplySearchDeleteAndReopen(VectorSearchBackend backend)
    {
        using var scope = new TestScope();
        VectorCollectionDescriptor descriptor = scope.Descriptor(backend);
        VectorSearchRecord[] initial =
        [
            Record(1, 0, 10),
            Record(2, 1, 10),
            Record(3, 2, 20),
        ];

        await using (IVectorSearchEngine engine = VectorSearchEngineFactory.Create(backend))
        {
            await engine.InitializeAsync(descriptor, initial);
            Assert.Equal(3, engine.Count);
            Assert.Equal(1, Assert.Single(await engine.SearchAsync(Unit(0), 1)).Id);

            await engine.ApplyAsync([1], [Record(4, 0, 30)]);
            Assert.Equal(3, engine.Count);
            Assert.Equal(4, Assert.Single(await engine.SearchAsync(Unit(0), 1)).Id);
        }

        VectorSearchRecord[] reopenedRecords = [Record(2, 1, 10), Record(3, 2, 20), Record(4, 0, 30)];
        await using IVectorSearchEngine reopened = VectorSearchEngineFactory.Create(backend);
        await reopened.InitializeAsync(descriptor, reopenedRecords);
        Assert.Equal(4, Assert.Single(await reopened.SearchAsync(Unit(0), 1)).Id);
    }

    [Theory]
    [InlineData(VectorSearchBackend.ExistingHnsw)]
    [InlineData(VectorSearchBackend.Zvec)]
    public async Task GroupByReturnsOneTopLevelResultPerSource(VectorSearchBackend backend)
    {
        using var scope = new TestScope();
        VectorSearchRecord[] records =
        [
            Record(1, 0, 100),
            Record(2, 0, 100),
            Record(3, 1, 200),
        ];
        await using IVectorSearchEngine engine = VectorSearchEngineFactory.Create(backend);
        await engine.InitializeAsync(scope.Descriptor(backend), records);

        IReadOnlyList<VectorSearchHit> results = await engine.SearchAsync(Unit(0), 2, groupBySource: true);

        Assert.Equal(2, results.Count);
        Assert.Equal(2, results.Select(static item => item.GroupId).Distinct().Count());
    }

    [Theory]
    [InlineData(VectorIndexAlgorithm.Flat)]
    [InlineData(VectorIndexAlgorithm.Ivf)]
    public async Task ZvecAdditionalWindowsIndexTypesCreateSearchAndReopen(VectorIndexAlgorithm algorithm)
    {
        using var scope = new TestScope();
        VectorCollectionDescriptor descriptor = scope.Descriptor(VectorSearchBackend.Zvec) with
        {
            Name = $"test_{algorithm.ToString().ToLowerInvariant()}",
            Algorithm = algorithm,
            IvfCentroids = 4,
            IvfProbeCount = 4,
        };
        VectorSearchRecord[] records = Enumerable.Range(1, 128)
            .Select(index => new VectorSearchRecord(index, Deterministic(index), index))
            .ToArray();

        await using (var engine = new ZvecVectorEngine())
        {
            await engine.InitializeAsync(descriptor, records);
            Assert.Contains(await engine.SearchAsync(records[42].Embedding, 10), hit => hit.Id == records[42].Id);
        }

        await using var reopened = new ZvecVectorEngine();
        await reopened.InitializeAsync(descriptor, records);
        Assert.Contains(await reopened.SearchAsync(records[91].Embedding, 10), hit => hit.Id == records[91].Id);
    }

    [Fact]
    public async Task ZvecRebuildsCorruptAndVersionIncompatibleDerivedData()
    {
        using var scope = new TestScope();
        VectorCollectionDescriptor descriptor = scope.Descriptor(VectorSearchBackend.Zvec);
        VectorSearchRecord[] records = [Record(7, 3, 70)];
        await using (var engine = new ZvecVectorEngine())
        {
            await engine.InitializeAsync(descriptor, records);
        }

        File.WriteAllText(descriptor.Path + ".pcsearch.json", "{not-json");
        var rebuilt = new ZvecVectorEngine();
        await rebuilt.InitializeAsync(descriptor, records);

        Assert.Equal(7, Assert.Single(await rebuilt.SearchAsync(Unit(3), 1)).Id);
        await rebuilt.DisposeAsync();

        File.WriteAllText(descriptor.Path + ".pcsearch.json", JsonSerializer.Serialize(new
        {
            Backend = "zvec-0.6.0",
            CollectionVersion = "obsolete-test-version",
            Dimensions = 8,
            Algorithm = VectorIndexAlgorithm.Hnsw,
            Count = 1,
        }));
        await using var migrated = new ZvecVectorEngine();
        await migrated.InitializeAsync(descriptor, records);
        Assert.Equal(7, Assert.Single(await migrated.SearchAsync(Unit(3), 1)).Id);
    }

    [Fact]
    public async Task ZvecSerializesWritersAndKeepsReadsValid()
    {
        using var scope = new TestScope();
        VectorCollectionDescriptor descriptor = scope.Descriptor(VectorSearchBackend.Zvec);
        await using var engine = new ZvecVectorEngine();
        await engine.InitializeAsync(descriptor, []);

        Task[] writers = Enumerable.Range(0, 20)
            .Select(index => engine.ApplyAsync([], [Record(index + 1, index % 8, index + 1)]))
            .ToArray();
        await Task.WhenAll(writers);

        Assert.Equal(20, engine.Count);
        Assert.NotEmpty(await engine.SearchAsync(Unit(0), 5));
    }

    [Fact]
    public async Task ZvecRejectsSecondWriterAndRecoversAbandonedStagingDirectory()
    {
        using var scope = new TestScope();
        VectorCollectionDescriptor descriptor = scope.Descriptor(VectorSearchBackend.Zvec);
        string abandoned = descriptor.Path + ".rebuild-crashed-writer";
        Directory.CreateDirectory(abandoned);
        File.WriteAllText(Path.Combine(abandoned, "partial.bin"), "incomplete derived data");

        await using var owner = new ZvecVectorEngine();
        await owner.InitializeAsync(descriptor, [Record(1, 0, 1)]);
        Assert.False(Directory.Exists(abandoned));

        await using var competing = new ZvecVectorEngine();
        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => competing.InitializeAsync(descriptor, [Record(1, 0, 1)]));
        Assert.Contains("writer", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, Assert.Single(await owner.SearchAsync(Unit(0), 1)).Id);
    }

    [Fact]
    public async Task ZvecRecoversAfterWriterProcessIsKilledDuringIncrementalInsert()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scope = new TestScope();
        VectorCollectionDescriptor descriptor = scope.Descriptor(VectorSearchBackend.Zvec) with
        {
            Name = "crash_vectors",
            Version = "crash-test-v1",
        };
        await using (var baseline = new ZvecVectorEngine())
        {
            await baseline.InitializeAsync(descriptor, [Record(1, 0, 1)]);
        }

        string repository = FindRepositoryRoot();
        string configuration = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        string helper = Path.Combine(repository, "tests", "PCSearch.VectorCrashHarness", "bin", configuration,
            "net10.0-windows", "PCSearch.VectorCrashHarness.dll");
        string dotnet = Path.Combine(repository, ".tools", "dotnet", "dotnet.exe");
        Assert.True(File.Exists(helper), $"Crash helper was not built: {helper}");
        Assert.True(File.Exists(dotnet), $"Pinned test SDK host is missing: {dotnet}");

        var startInfo = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(helper);
        startInfo.ArgumentList.Add(descriptor.Path);
        using Process child = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the vector crash helper.");
        string? signal = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("INSERTING", signal);
        await Task.Delay(25);
        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await using var recovered = new ZvecVectorEngine();
        Exception? lastFailure = null;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                await recovered.InitializeAsync(descriptor, [Record(1, 0, 1)]);
                lastFailure = null;
                break;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                lastFailure = exception;
                await Task.Delay(100);
            }
        }

        Assert.Null(lastFailure);
        Assert.Equal(1, recovered.Count);
        Assert.Equal(1, Assert.Single(await recovered.SearchAsync(Unit(0), 1)).Id);
    }

    private static VectorSearchRecord Record(long id, int axis, long group) => new(id, Unit(axis), group);

    private static float[] Unit(int axis)
    {
        var vector = new float[8];
        vector[axis] = 1;
        return vector;
    }

    private static float[] Deterministic(long id)
    {
        var values = new float[8];
        ulong state = unchecked((ulong)id) ^ 0x9E3779B97F4A7C15UL;
        double squared = 0;
        for (int index = 0; index < values.Length; index++)
        {
            state ^= state >> 12;
            state ^= state << 25;
            state ^= state >> 27;
            values[index] = (((state * 0x2545F4914F6CDD1DUL) >> 40) / 8_388_607.5f) - 1f;
            squared += values[index] * values[index];
        }
        float scale = (float)(1d / Math.Sqrt(squared));
        for (int index = 0; index < values.Length; index++) values[index] *= scale;
        return values;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "PCSearch.sln")))
        {
            current = current.Parent;
        }
        return current?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
    }

    private sealed class TestScope : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "PCSearch.VectorEngineTests", Guid.NewGuid().ToString("N"));

        public VectorCollectionDescriptor Descriptor(VectorSearchBackend backend) => new(
            "test_vectors",
            "test-v1",
            Path.Combine(_root, backend == VectorSearchBackend.Zvec ? "test.zvec" : "test.hnsw"),
            8);

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }
}
