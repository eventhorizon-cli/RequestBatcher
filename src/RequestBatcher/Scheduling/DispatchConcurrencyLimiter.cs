using Microsoft.Extensions.DependencyInjection;

namespace RequestBatcher.Scheduling;

internal sealed class DispatchConcurrencyLimiter<TRequest> : IDispatchConcurrencyLimiter<TRequest>, IDisposable
{
    private readonly int _maxConcurrency;
    private readonly SemaphoreSlim _slots;

    public DispatchConcurrencyLimiter([FromKeyedServices] RequestBatchOptions<TRequest> options)
    {
        _maxConcurrency = options.MaxConcurrency;
        _slots = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
    }

    public ValueTask WaitToPullAsync(CancellationToken cancellationToken) => new(_slots.WaitAsync(cancellationToken));

    // The fixed limiter already reserved this batch's permit before the pull.
    public ValueTask AcquireForDispatchAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public void ReleaseUnusedSlot() => _slots.Release();

    public void Release() => _slots.Release();

    public async Task WaitForDrainAsync()
    {
        for (var i = 0; i < _maxConcurrency; i++)
        {
            await _slots.WaitAsync().ConfigureAwait(false);
        }
    }

    public void Dispose() => _slots.Dispose();
}
