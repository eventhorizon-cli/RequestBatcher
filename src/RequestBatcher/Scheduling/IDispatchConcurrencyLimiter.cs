namespace RequestBatcher.Scheduling;

/// <summary>
/// Controls execution slots for one registered batcher.
/// </summary>
/// <typeparam name="TRequest">
/// Separates DI registrations for different request types that share the default key or the same batcher name.
/// </typeparam>
internal interface IDispatchConcurrencyLimiter<TRequest>
{
    /// <summary>
    /// Waits until the dispatch loop can begin pulling the next batch.
    /// </summary>
    ValueTask WaitToPullAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures the pulled batch holds an execution slot before the dispatch loop starts its handler.
    /// </summary>
    ValueTask AcquireForDispatchAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns any slot reserved by <see cref="WaitToPullAsync"/> when enumeration ends or throws before yielding a batch.
    /// </summary>
    /// <remarks>
    /// The reloadable limiter claims a slot in <see cref="AcquireForDispatchAsync"/> after a batch arrives,
    /// so it has no reservation to return here and uses the default implementation.
    /// </remarks>
    void ReleaseUnusedSlot() { }

    void Release();

    // Only a reloadable limiter needs to freeze its target during shutdown.
    void StopUpdates() { }

    // Called once after the dispatch loop exits, when no new executions can start.
    Task WaitForDrainAsync();
}
