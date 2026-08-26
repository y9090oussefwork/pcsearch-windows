namespace PCSearch.VectorSearch;

internal static class VectorSearchValidation
{
    public static VectorCollectionDescriptor Descriptor(VectorCollectionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Name))
        {
            throw new ArgumentException("A vector collection name is required.", nameof(descriptor));
        }

        if (string.IsNullOrWhiteSpace(descriptor.Version))
        {
            throw new ArgumentException("A vector collection version is required.", nameof(descriptor));
        }

        if (descriptor.Dimensions is < 1 or > 65_536)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "Vector dimensions are outside the supported range.");
        }

        return descriptor with { Path = System.IO.Path.GetFullPath(descriptor.Path) };
    }

    public static void Records(IReadOnlyList<VectorSearchRecord> records, int dimensions)
    {
        ArgumentNullException.ThrowIfNull(records);
        var ids = new HashSet<long>();
        foreach (VectorSearchRecord record in records)
        {
            if (record.Embedding.Length != dimensions)
            {
                throw new InvalidDataException($"Vector {record.Id} has dimension {record.Embedding.Length}; expected {dimensions}.");
            }

            if (!ids.Add(record.Id))
            {
                throw new InvalidDataException($"Vector id {record.Id} occurs more than once.");
            }

            if (record.Embedding.Any(static value => !float.IsFinite(value)))
            {
                throw new InvalidDataException($"Vector {record.Id} contains a non-finite component.");
            }
        }
    }

    public static int Search(float[] query, int dimensions, int limit)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length != dimensions)
        {
            throw new ArgumentException($"Query dimension {query.Length} does not match {dimensions}.", nameof(query));
        }

        if (query.Any(static value => !float.IsFinite(value)))
        {
            throw new ArgumentException("Query contains a non-finite component.", nameof(query));
        }

        return Math.Clamp(limit, 1, 10_000);
    }
}
