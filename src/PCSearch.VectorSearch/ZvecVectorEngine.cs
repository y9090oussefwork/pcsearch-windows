using System.Text.Json;
using ZVec.NET;

namespace PCSearch.VectorSearch;

public sealed class ZvecVectorEngine : IVectorSearchEngine
{
    public const string NativeVersion = "0.6.0";
    public const string NativeCommit = "ec8a78ee08b14a0b8c94158ffc1de42cd3f97f6d";
    public const string ManagedPackageVersion = "1.0.0-beta.5";
    public const string WindowsNativeSha256 = "F3CF4FF7B88A2AD0AC424AD1058F21A5F3A9E14892B63E19165ABB7D76178DB1";

    private const string VectorField = "embedding";
    private const string GroupField = "group_id";
    private readonly SemaphoreSlim _initializeGate = new(1, 1);
    private readonly ReaderWriterLockSlim _nativeGate = new(LockRecursionPolicy.NoRecursion);
    private ZVecFactory? _factory;
    private IZvecCollection? _collection;
    private VectorCollectionDescriptor? _descriptor;
    private FileStream? _writerLease;

    public string BackendId => $"zvec-{NativeVersion}";

    public int Count => _collection is null ? 0 : checked((int)_collection.GetStats().DocCount);

    public async Task InitializeAsync(
        VectorCollectionDescriptor descriptor,
        IReadOnlyList<VectorSearchRecord> durableRecords,
        CancellationToken cancellationToken = default)
    {
        descriptor = VectorSearchValidation.Descriptor(descriptor);
        VectorSearchValidation.Records(durableRecords, descriptor.Dimensions);
        ValidatePlatform(descriptor);

        await _initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_collection is not null)
            {
                return;
            }

            _descriptor = descriptor;
            AcquireWriterLease();
            CleanupStaleDerivedDirectories();
            _factory = new ZVecFactory();
            _factory.Initialize(new ZVecOptions
            {
                QueryThreads = 2,
                MaxConcurrentNativeCalls = 0,
            });

            if (TryOpenValid(durableRecords.Count))
            {
                return;
            }

            await RebuildCoreAsync(durableRecords, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _collection?.Dispose();
            _collection = null;
            _factory?.Dispose();
            _factory = null;
            _writerLease?.Dispose();
            _writerLease = null;
            throw;
        }
        finally
        {
            _initializeGate.Release();
        }
    }

    public Task ApplyAsync(
        IReadOnlyList<long> removedIds,
        IReadOnlyList<VectorSearchRecord> upserts,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        VectorSearchValidation.Records(upserts, _descriptor!.Dimensions);
        cancellationToken.ThrowIfCancellationRequested();
        _nativeGate.EnterWriteLock();
        try
        {
            foreach (long[] batch in removedIds.Chunk(1_000))
            {
                ZVecStatus status = _collection!.Delete(batch.Select(static id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
                EnsureSuccess(status, "delete");
            }

            foreach (VectorSearchRecord[] batch in upserts.Chunk(1_000))
            {
                ZVecStatus status = _collection!.Upsert(batch.Select(ToDocument).ToArray());
                EnsureSuccess(status, "upsert");
            }

            WriteManifest(Count);
            return Task.CompletedTask;
        }
        finally
        {
            _nativeGate.ExitWriteLock();
        }
    }

    public Task<IReadOnlyList<VectorSearchHit>> SearchAsync(
        float[] query,
        int limit,
        bool groupBySource = false,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        limit = VectorSearchValidation.Search(query, _descriptor!.Dimensions, limit);
        cancellationToken.ThrowIfCancellationRequested();
        _nativeGate.EnterReadLock();
        try
        {
            if (_collection!.GetStats().DocCount == 0)
            {
                return Task.FromResult<IReadOnlyList<VectorSearchHit>>([]);
            }

            int requested = groupBySource ? Math.Min(limit * 8, 10_000) : limit;
            var vectorQuery = new ZVecQuery
            {
                FieldName = VectorField,
                Vector = query,
                QueryParams = QueryParameters(_descriptor),
            };
            IEnumerable<VectorSearchHit> hits = _collection.Query(vectorQuery, requested, includeVector: false)
                .Select(static doc => new VectorSearchHit(
                    long.Parse(doc.Id, System.Globalization.CultureInfo.InvariantCulture),
                    doc.Score,
                    doc.Fields.TryGetValue(GroupField, out object? group) && group is long value && value >= 0 ? value : null));
            return Task.FromResult(Group(hits, limit, groupBySource));
        }
        finally
        {
            _nativeGate.ExitReadLock();
        }
    }

    public async Task RebuildAsync(
        IReadOnlyList<VectorSearchRecord> durableRecords,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        VectorSearchValidation.Records(durableRecords, _descriptor!.Dimensions);
        await _initializeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RebuildCoreAsync(durableRecords, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _initializeGate.Release();
        }
    }

    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        cancellationToken.ThrowIfCancellationRequested();
        _nativeGate.EnterWriteLock();
        try
        {
            _collection!.Optimize();
            WriteManifest(Count);
            return Task.CompletedTask;
        }
        finally
        {
            _nativeGate.ExitWriteLock();
        }
    }

    public ValueTask DisposeAsync()
    {
        _nativeGate.EnterWriteLock();
        try
        {
            _collection?.Dispose();
            _collection = null;
            _factory?.Dispose();
            _factory = null;
            _writerLease?.Dispose();
            _writerLease = null;
        }
        finally
        {
            _nativeGate.ExitWriteLock();
        }

        _nativeGate.Dispose();
        _initializeGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task RebuildCoreAsync(IReadOnlyList<VectorSearchRecord> records, CancellationToken cancellationToken)
    {
        string finalPath = _descriptor!.Path;
        string stagingPath = finalPath + ".rebuild-" + Guid.NewGuid().ToString("N");
        string backupPath = finalPath + ".backup-" + Guid.NewGuid().ToString("N");
        ValidateDerivedCollectionPath(finalPath);
        ValidateDerivedCollectionPath(stagingPath);
        ValidateDerivedCollectionPath(backupPath);

        _nativeGate.EnterWriteLock();
        try
        {
            _collection?.Dispose();
            _collection = null;

            IZvecCollection staging = _factory!.CreateAndOpen(stagingPath, CreateSchema(_descriptor));
            try
            {
                foreach (VectorSearchRecord[] batch in records.Chunk(1_000))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureSuccess(staging.Insert(batch.Select(ToDocument).ToArray()), "rebuild insert");
                }

                staging.Optimize();
                if (staging.GetStats().DocCount != records.Count)
                {
                    throw new InvalidDataException("Zvec rebuild count does not match durable vector metadata.");
                }
            }
            finally
            {
                staging.Dispose();
            }

            bool hadExisting = Directory.Exists(finalPath);
            if (hadExisting)
            {
                Directory.Move(finalPath, backupPath);
            }

            try
            {
                Directory.Move(stagingPath, finalPath);
                _collection = _factory.Open(finalPath);
                WriteManifest(records.Count);
                if (hadExisting)
                {
                    DeleteDerivedDirectory(backupPath);
                }
            }
            catch
            {
                if (!Directory.Exists(finalPath) && Directory.Exists(backupPath))
                {
                    Directory.Move(backupPath, finalPath);
                }

                throw;
            }
        }
        finally
        {
            if (Directory.Exists(stagingPath))
            {
                DeleteDerivedDirectory(stagingPath);
            }

            _nativeGate.ExitWriteLock();
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private bool TryOpenValid(int durableCount)
    {
        if (!Directory.Exists(_descriptor!.Path) || !File.Exists(ManifestPath))
        {
            return false;
        }

        try
        {
            VectorManifest? manifest = JsonSerializer.Deserialize<VectorManifest>(File.ReadAllText(ManifestPath));
            if (manifest is null
                || manifest.Backend != BackendId
                || manifest.CollectionVersion != _descriptor.Version
                || manifest.Dimensions != _descriptor.Dimensions
                || manifest.Algorithm != _descriptor.Algorithm
                || manifest.Count != durableCount)
            {
                return false;
            }

            _collection = _factory!.Open(_descriptor.Path);
            if (_collection.GetStats().DocCount == durableCount)
            {
                return true;
            }

            _collection.Dispose();
            _collection = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
        {
            _collection?.Dispose();
            _collection = null;
        }

        return false;
    }

    private static ZVecCollectionSchema CreateSchema(VectorCollectionDescriptor descriptor) => new()
    {
        Name = descriptor.Name,
        Fields =
        [
            new ZVecFieldSchema { Name = GroupField, DataType = ZVecDataType.Int64, Nullable = false },
        ],
        Vectors =
        [
            new ZVecVectorSchema
            {
                Name = VectorField,
                DataType = ZVecDataType.VectorFp32,
                Dimension = descriptor.Dimensions,
                IndexParam = IndexParameters(descriptor),
            },
        ],
    };

    private static ZVecIndexParam IndexParameters(VectorCollectionDescriptor descriptor) => descriptor.Algorithm switch
    {
        VectorIndexAlgorithm.Hnsw => new ZVecHnswIndexParam
        {
            MetricType = ZVecMetricType.Cosine,
            M = descriptor.M,
            EfConstruction = descriptor.EfConstruction,
        },
        VectorIndexAlgorithm.Flat => new ZVecFlatIndexParam { MetricType = ZVecMetricType.Cosine },
        VectorIndexAlgorithm.Ivf => new ZVecIvfIndexParam
        {
            MetricType = ZVecMetricType.Cosine,
            CentroidsNum = descriptor.IvfCentroids,
            Nlist = descriptor.IvfCentroids,
            Nprobe = descriptor.IvfProbeCount,
        },
        _ => throw new NotSupportedException($"Zvec index {descriptor.Algorithm} is not supported."),
    };

    private static ZVecQueryParams QueryParameters(VectorCollectionDescriptor descriptor) => descriptor.Algorithm switch
    {
        VectorIndexAlgorithm.Hnsw => new ZVecHnswQueryParams { EfSearch = descriptor.EfSearch },
        VectorIndexAlgorithm.Flat => new ZVecFlatQueryParams(),
        VectorIndexAlgorithm.Ivf => new ZVecIvfQueryParams { Nprobe = descriptor.IvfProbeCount },
        _ => throw new NotSupportedException($"Zvec index {descriptor.Algorithm} is not supported."),
    };

    private static ZVecDoc ToDocument(VectorSearchRecord record) => ZVecDoc.Create(
        record.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        denseVectors: new Dictionary<string, ReadOnlyMemory<float>> { [VectorField] = record.Embedding },
        fields: new Dictionary<string, object> { [GroupField] = record.GroupId ?? -1L });

    private static void EnsureSuccess(ZVecStatus status, string operation)
    {
        if (!status.IsSuccess)
        {
            throw new InvalidOperationException($"Zvec {operation} failed ({status.Code}): {status.Message}");
        }
    }

    private static IReadOnlyList<VectorSearchHit> Group(IEnumerable<VectorSearchHit> hits, int limit, bool enabled)
    {
        if (!enabled)
        {
            return hits.Take(limit).ToArray();
        }

        var groups = new HashSet<long>();
        var results = new List<VectorSearchHit>(limit);
        foreach (VectorSearchHit hit in hits)
        {
            long group = hit.GroupId ?? hit.Id;
            if (groups.Add(group))
            {
                results.Add(hit);
                if (results.Count == limit)
                {
                    break;
                }
            }
        }

        return results;
    }

    private void WriteManifest(int count)
    {
        string manifestPath = ManifestPath;
        string temporary = manifestPath + ".tmp";
        var manifest = new VectorManifest(BackendId, _descriptor!.Version, _descriptor.Dimensions, _descriptor.Algorithm, count);
        File.WriteAllText(temporary, JsonSerializer.Serialize(manifest));
        File.Move(temporary, manifestPath, true);
    }

    private string ManifestPath => _descriptor!.Path + ".pcsearch.json";

    private void AcquireWriterLease()
    {
        string leasePath = _descriptor!.Path + ".pcsearch.writer.lock";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(leasePath)!);
        try
        {
            _writerLease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                1, FileOptions.WriteThrough);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException("Another PCSearch vector writer already owns this Zvec collection.", exception);
        }
    }

    private void CleanupStaleDerivedDirectories()
    {
        string collectionPath = System.IO.Path.GetFullPath(_descriptor!.Path);
        string parent = System.IO.Path.GetDirectoryName(collectionPath)!;
        string leaf = System.IO.Path.GetFileName(collectionPath);
        if (!Directory.Exists(parent)) return;
        foreach (string path in Directory.EnumerateDirectories(parent, leaf + ".rebuild-*", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateDirectories(parent, leaf + ".backup-*", SearchOption.TopDirectoryOnly)))
        {
            DeleteDerivedDirectory(path);
        }
    }

    private void EnsureInitialized()
    {
        if (_collection is null || _factory is null || _descriptor is null)
        {
            throw new InvalidOperationException("The Zvec vector engine is not initialized.");
        }
    }

    private static void ValidatePlatform(VectorCollectionDescriptor descriptor)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("The pinned PCSearch Zvec payload is Windows x64 only.");
        }

        if (descriptor.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar).EndsWith(System.IO.Path.VolumeSeparatorChar))
        {
            throw new ArgumentException("A vector collection cannot be stored at a drive root.", nameof(descriptor));
        }
    }

    private static void ValidateDerivedCollectionPath(string path)
    {
        string fullPath = System.IO.Path.GetFullPath(path);
        string? leaf = System.IO.Path.GetFileName(fullPath.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(leaf) || !leaf.Contains(".zvec", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to mutate a directory that is not an explicit .zvec derived collection.");
        }

        if (Directory.Exists(fullPath)
            && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Refusing to mutate a reparse-point vector collection.");
        }
    }

    private static void DeleteDerivedDirectory(string path)
    {
        ValidateDerivedCollectionPath(path);
        Directory.Delete(System.IO.Path.GetFullPath(path), recursive: true);
    }

    private sealed record VectorManifest(
        string Backend,
        string CollectionVersion,
        int Dimensions,
        VectorIndexAlgorithm Algorithm,
        int Count);
}
