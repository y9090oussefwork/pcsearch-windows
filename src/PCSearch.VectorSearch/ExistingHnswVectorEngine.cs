using HnswNet;

namespace PCSearch.VectorSearch;

public sealed class ExistingHnswVectorEngine : IVectorSearchEngine
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HnswIndex? _index;
    private VectorCollectionDescriptor? _descriptor;
    private Dictionary<long, long?> _groups = [];
    private Dictionary<long, VectorSearchRecord> _records = [];
    private int _pendingChanges;
    private DateTime _lastSaveUtc = DateTime.UtcNow;

    public string BackendId => "pcsearch-hnsw-0.1.4";

    public int Count => _index?.ActiveCount ?? 0;

    public async Task InitializeAsync(
        VectorCollectionDescriptor descriptor,
        IReadOnlyList<VectorSearchRecord> durableRecords,
        CancellationToken cancellationToken = default)
    {
        descriptor = VectorSearchValidation.Descriptor(descriptor);
        VectorSearchValidation.Records(durableRecords, descriptor.Dimensions);
        if (descriptor.Algorithm != VectorIndexAlgorithm.Hnsw)
        {
            throw new NotSupportedException("The existing PCSearch engine supports HNSW only.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_index is not null)
            {
                return;
            }

            _descriptor = descriptor;
            _groups = durableRecords.ToDictionary(static item => item.Id, static item => item.GroupId);
            _records = durableRecords.ToDictionary(static item => item.Id);
            HnswIndex? loaded = TryLoad(descriptor, durableRecords);
            _index = loaded ?? Build(descriptor, durableRecords);
            if (loaded is null)
            {
                Save();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ApplyAsync(
        IReadOnlyList<long> removedIds,
        IReadOnlyList<VectorSearchRecord> upserts,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        VectorSearchValidation.Records(upserts, _descriptor!.Dimensions);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var removed = removedIds.ToHashSet();
            bool requiresRebuild = false;
            bool changed = false;
            foreach (long id in removedIds)
            {
                if (_index!.Contains(id))
                {
                    _index.MarkDeleted(id);
                    changed = true;
                }

                _groups.Remove(id);
                changed |= _records.Remove(id);
            }

            foreach (VectorSearchRecord record in upserts)
            {
                if (_records.TryGetValue(record.Id, out VectorSearchRecord? current))
                {
                    if (current.GroupId == record.GroupId && current.Embedding.AsSpan().SequenceEqual(record.Embedding))
                    {
                        continue;
                    }

                    requiresRebuild = true;
                    changed = true;
                }
                else if (removed.Contains(record.Id))
                {
                    requiresRebuild = true;
                    changed = true;
                }
                else
                {
                    _index!.Add(record.Id, record.Embedding);
                    changed = true;
                }

                _records[record.Id] = record;
                _groups[record.Id] = record.GroupId;
            }

            if (requiresRebuild)
            {
                HnswIndex replacement = Build(_descriptor!, _records.Values.ToArray());
                HnswIndex previous = _index!;
                _index = replacement;
                previous.Dispose();
            }

            if (changed)
            {
                _pendingChanges += Math.Max(1, removedIds.Count + upserts.Count);
                if (_pendingChanges >= 32 || DateTime.UtcNow - _lastSaveUtc >= TimeSpan.FromSeconds(5))
                {
                    Save();
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<VectorSearchHit>> SearchAsync(
        float[] query,
        int limit,
        bool groupBySource = false,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        limit = VectorSearchValidation.Search(query, _descriptor!.Dimensions, limit);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_index!.ActiveCount == 0)
            {
                return [];
            }

            int requested = Math.Min(groupBySource ? limit * 8 : limit, _index.ActiveCount);
            IEnumerable<VectorSearchHit> hits = _index.Search(query, requested)
                .Select(hit => new VectorSearchHit(hit.Id, 1f - hit.Distance, _groups.GetValueOrDefault(hit.Id)));
            return Group(hits, limit, groupBySource);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RebuildAsync(
        IReadOnlyList<VectorSearchRecord> durableRecords,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        VectorSearchValidation.Records(durableRecords, _descriptor!.Dimensions);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            HnswIndex rebuilt = Build(_descriptor, durableRecords);
            HnswIndex old = _index!;
            _index = rebuilt;
            _groups = durableRecords.ToDictionary(static item => item.Id, static item => item.GroupId);
            _records = durableRecords.ToDictionary(static item => item.Id);
            old.Dispose();
            Save();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Save();
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_index is not null && _pendingChanges > 0)
        {
            Save();
        }
        _index?.Dispose();
        _index = null;
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    private void EnsureInitialized()
    {
        if (_index is null || _descriptor is null)
        {
            throw new InvalidOperationException("The vector engine is not initialized.");
        }
    }

    private static HnswIndex Build(VectorCollectionDescriptor descriptor, IReadOnlyList<VectorSearchRecord> records) =>
        HnswIndex.Build(
            descriptor.Dimensions,
            DistanceMetric.Cosine,
            records.Select(static record => (record.Id, record.Embedding)),
            m: descriptor.M,
            efConstruction: descriptor.EfConstruction,
            ef: descriptor.EfSearch,
            seed: 42,
            allowReplaceDeleted: true);

    private static HnswIndex? TryLoad(VectorCollectionDescriptor descriptor, IReadOnlyList<VectorSearchRecord> records)
    {
        if (!File.Exists(descriptor.Path))
        {
            return null;
        }

        try
        {
            using FileStream stream = new(descriptor.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            HnswIndex loaded = HnswIndex.Load(stream);
            bool valid = loaded.Dimension == descriptor.Dimensions
                && loaded.Metric == DistanceMetric.Cosine
                && loaded.ActiveCount == records.Count
                && records.All(record => loaded.Contains(record.Id));
            if (valid)
            {
                loaded.Ef = descriptor.EfSearch;
                return loaded;
            }

            loaded.Dispose();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException)
        {
        }

        return null;
    }

    private void Save()
    {
        string path = _descriptor!.Path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        using (FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.WriteThrough))
        {
            _index!.Save(stream);
            stream.Flush(true);
        }

        File.Move(temporary, path, true);
        _pendingChanges = 0;
        _lastSaveUtc = DateTime.UtcNow;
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
}
