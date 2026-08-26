using Microsoft.Extensions.Logging;
using PCSearch.Core.Services;

namespace PCSearch.Indexer;

public sealed class FileChangeMonitorFactory : IFileChangeMonitorFactory
{
    private readonly IIndexStore _store;
    private readonly IFileScanner _scanner;
    private readonly ILoggerFactory _loggerFactory;

    public FileChangeMonitorFactory(
        IIndexStore store,
        IFileScanner scanner,
        ILoggerFactory loggerFactory)
    {
        _store = store;
        _scanner = scanner;
        _loggerFactory = loggerFactory;
    }

    public IFileChangeMonitor Create() =>
        new FileChangeMonitor(
            _store,
            _scanner,
            _loggerFactory.CreateLogger<FileChangeMonitor>());
}
