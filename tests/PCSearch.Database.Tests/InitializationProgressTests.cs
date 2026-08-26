using Microsoft.Extensions.Logging.Abstractions;
using PCSearch.Core.Models;
using PCSearch.Database;

namespace PCSearch.Database.Tests;

public sealed class InitializationProgressTests
{
    [Fact]
    public async Task ReportsOpeningSchemaAndReadyStages()
    {
        using var folder = new TemporaryFolder();
        await using var store = new SqliteIndexStore(
            Path.Combine(folder.Path, "progress.db"),
            NullLogger<SqliteIndexStore>.Instance);
        var observed = new List<IndexInitializationProgress>();
        store.InitializationProgressChanged += (_, progress) => observed.Add(progress);

        await store.InitializeAsync();

        Assert.Equal(IndexInitializationStage.OpeningDatabase, observed[0].Stage);
        Assert.Contains(observed, progress => progress.Stage == IndexInitializationStage.UpgradingDatabase);
        Assert.Equal(IndexInitializationStage.Ready, observed[^1].Stage);
        Assert.Equal(100d, observed[^1].Percentage);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCSearch.ProgressTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
