namespace PCSearch.Core.Models;

public enum PerformanceProfile
{
    Eco,
    Balanced,
    Performance,
}

public sealed record PerformancePolicy(
    PerformanceProfile Profile,
    int WorkerThreads,
    TimeSpan SemanticRateLimit,
    TimeSpan VisualRateLimit,
    TimeSpan MediaRateLimit,
    TimeSpan ModelIdleTimeout)
{
    public static PerformanceProfile Recommend(int logicalProcessors, long availableMemoryBytes)
    {
        if (logicalProcessors <= 4 || availableMemoryBytes <= 6L * 1024 * 1024 * 1024)
        {
            return PerformanceProfile.Eco;
        }

        if (logicalProcessors >= 12 && availableMemoryBytes >= 16L * 1024 * 1024 * 1024)
        {
            return PerformanceProfile.Performance;
        }

        return PerformanceProfile.Balanced;
    }

    public static PerformancePolicy Create(PerformanceProfile profile) => profile switch
    {
        PerformanceProfile.Eco => new(profile, 1, TimeSpan.FromMilliseconds(150),
            TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(45)),
        PerformanceProfile.Performance => new(profile, 2, TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMilliseconds(175), TimeSpan.FromMilliseconds(350), TimeSpan.FromMinutes(3)),
        _ => new(PerformanceProfile.Balanced, 2, TimeSpan.FromMilliseconds(75),
            TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromMinutes(2)),
    };

    public static PerformancePolicy Detect()
    {
        long availableMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (availableMemory <= 0)
        {
            availableMemory = 4L * 1024 * 1024 * 1024;
        }

        return Create(Recommend(Environment.ProcessorCount, availableMemory));
    }
}
