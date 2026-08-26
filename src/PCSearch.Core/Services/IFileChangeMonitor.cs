namespace PCSearch.Core.Services;

public interface IFileChangeMonitor : IAsyncDisposable
{
    event EventHandler? IndexChanged;
    event EventHandler? RecoveryRequested;
    bool IsRunning { get; }
    Task StartAsync(IndexRootContext root, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}

public interface IFileChangeMonitorFactory
{
    IFileChangeMonitor Create();
}

public sealed record IndexRootContext(long Id, string Path, long ScanVersion, bool PreferJournalRecovery = false);
