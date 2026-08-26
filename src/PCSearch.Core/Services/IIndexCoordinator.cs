using PCSearch.Core.Models;

namespace PCSearch.Core.Services;

public interface IIndexCoordinator : IAsyncDisposable
{
    event EventHandler<IndexStatus>? StatusChanged;
    event EventHandler<IndexInitializationProgress>? InitializationProgressChanged;
    IndexStatus Status { get; }
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<string?> GetSavedRootPathAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetSavedRootPathsAsync(CancellationToken cancellationToken = default);
    Task IndexAndWatchAsync(string rootPath, IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default);
    Task IndexAndWatchAsync(IReadOnlyList<string> rootPaths, IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default);
    void RequestPause();
    Task StopWatchingAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 200, CancellationToken cancellationToken = default);
}
