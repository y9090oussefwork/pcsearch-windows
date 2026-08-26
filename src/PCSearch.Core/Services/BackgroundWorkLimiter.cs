namespace PCSearch.Core.Services;

public interface IBackgroundWorkLimiter
{
    ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken = default);
}

public sealed class BackgroundWorkLimiter : IBackgroundWorkLimiter, IDisposable
{
    private readonly SemaphoreSlim _slots;

    public BackgroundWorkLimiter(int maximumConcurrency)
    {
        maximumConcurrency = Math.Clamp(maximumConcurrency, 1, 2);
        _slots = new SemaphoreSlim(maximumConcurrency, maximumConcurrency);
    }

    public async ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(_slots);
    }

    public void Dispose() => _slots.Dispose();

    private sealed class Lease(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
