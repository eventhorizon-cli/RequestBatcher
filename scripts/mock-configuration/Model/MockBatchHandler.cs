namespace RequestBatcher.MockModel;

/// <summary>
/// Models the application work shared by direct submissions and RequestBatcher Handler batches in the tuning probe.
/// </summary>
public static class MockBatchHandler
{
    /// <summary>
    /// Splits the supplied items into downstream calls, awaits them in parallel, and returns the results in input order.
    /// </summary>
    /// <param name="items">The items from one submission or one dispatched Handler batch.</param>
    /// <param name="maxItemsPerCall">The maximum item count supported by the simulated downstream.</param>
    /// <param name="query">The probe's measured downstream operation.</param>
    /// <returns>One result per input item.</returns>
    public static async Task<KeyValuePair<int, long>[]> ExecuteAsync(int[] items, int maxItemsPerCall,
        Func<int[], Task<KeyValuePair<int, long>[]>> query)
    {
        if (items.Length <= maxItemsPerCall)
        {
            return await query(items).ConfigureAwait(false);
        }

        var calls = items.Chunk(maxItemsPerCall).Select(query).ToArray();
        var results = await Task.WhenAll(calls).ConfigureAwait(false);
        return results.SelectMany(chunk => chunk).ToArray();
    }

    /// <summary>
    /// Simulates one downstream call. Adapt this method when measured latency depends on payload size or concurrency.
    /// </summary>
    /// <param name="itemCount">Items in this downstream call.</param>
    /// <param name="activeCalls">In-flight downstream calls at the start of this call, including this one.</param>
    /// <param name="sampledDelayMs">The fixed delay or an observation drawn from the workload profile, in milliseconds.</param>
    /// <param name="cancellationToken">Bounds the running phase, including final drain.</param>
    /// <returns>A task that completes when the modeled operation finishes.</returns>
    public static Task SimulateCallAsync(int itemCount, int activeCalls, int sampledDelayMs,
        CancellationToken cancellationToken) => Task.Delay(sampledDelayMs, cancellationToken);
}
