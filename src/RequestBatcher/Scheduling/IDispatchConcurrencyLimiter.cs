namespace RequestBatcher.Scheduling;

/// <summary>
/// Controls execution slots for one registered batcher.
/// </summary>
/// <typeparam name="TRequest">
/// Separates DI registrations for different request types that share the default key or the same batcher name.
/// </typeparam>
internal interface IDispatchConcurrencyLimiter<TRequest>
{
    // The dispatch loop calls these in sequence before pulling and before starting a batch.
    ValueTask WaitAsync(CancellationToken cancellationToken);

    ValueTask AcquireAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns the slot reserved by <see cref="WaitAsync"/> when enumeration ends or throws before yielding a batch.
    /// </summary>
    /// <remarks>
    /// The reloadable limiter claims a slot in <see cref="AcquireAsync"/> after a batch arrives,
    /// so it has no reservation to return here and uses the default implementation.
    /// </remarks>
    void ReleaseUnusedSlot() { }

    void Release();

    // Only a reloadable limiter needs to freeze its target during shutdown.
    void StopUpdates() { }

    // Called once after the dispatch loop exits, when no new executions can start.
    Task WaitForDrainAsync();
}
