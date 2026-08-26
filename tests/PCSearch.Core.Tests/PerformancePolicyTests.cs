using PCSearch.Core.Models;

namespace PCSearch.Core.Tests;

public sealed class PerformancePolicyTests
{
    [Theory]
    [InlineData(4, 32, PerformanceProfile.Eco)]
    [InlineData(32, 4, PerformanceProfile.Eco)]
    [InlineData(8, 8, PerformanceProfile.Balanced)]
    [InlineData(12, 16, PerformanceProfile.Performance)]
    [InlineData(32, 64, PerformanceProfile.Performance)]
    public void RecommendationUsesBothCpuAndMemory(int processors, int gibibytes, PerformanceProfile expected)
    {
        Assert.Equal(expected, PerformancePolicy.Recommend(processors, (long)gibibytes * 1024 * 1024 * 1024));
    }

    [Fact]
    public void ProfilesRemainConservativeAndBounded()
    {
        PerformancePolicy eco = PerformancePolicy.Create(PerformanceProfile.Eco);
        PerformancePolicy balanced = PerformancePolicy.Create(PerformanceProfile.Balanced);
        PerformancePolicy performance = PerformancePolicy.Create(PerformanceProfile.Performance);

        Assert.Equal(1, eco.WorkerThreads);
        Assert.Equal(2, balanced.WorkerThreads);
        Assert.Equal(2, performance.WorkerThreads);
        Assert.True(eco.MediaRateLimit > balanced.MediaRateLimit);
        Assert.True(balanced.MediaRateLimit > performance.MediaRateLimit);
        Assert.InRange(PerformancePolicy.Detect().WorkerThreads, 1, 2);
    }
}
