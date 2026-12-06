using System.Numerics;
using Microsoft.Extensions.Configuration;

namespace RequestBatcher;

/// <summary>
/// Configures request batching and processing concurrency.
/// </summary>
/// <remarks>
/// Startup settings are validated and fixed when the batcher is registered. They are held by the batcher
/// rather than configured through the Options pipeline. A separately bound reloadable section can update
/// supported settings at runtime.
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
public sealed class RequestBatchOptions<TRequest>
{
    internal IConfigurationSection? ReloadableSection { get; private set; }

    /// <summary>
    /// Binds the reloadable settings for this batcher to a configuration section.
    /// </summary>
    /// <param name="section">The configuration section that supplies reloadable settings.</param>
    /// <remarks>
    /// The provider must emit change notifications for updates to take effect.
    /// An absent setting uses the validated registration value.
    /// </remarks>
    public void BindReloadableOptions(IConfigurationSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        ReloadableSection = section;
    }

    /// <summary>
    /// Gets or sets the maximum number of requests passed to one handler invocation.
    /// </summary>
    public int BatchSize { get; set; } = 128;

    /// <summary>
    /// Gets or sets the maximum number of handler invocations that may run concurrently.
    /// Without a partition key, one queue partition supplies these invocations. With a partition key,
    /// the configured partition count is independent of this value.
    /// </summary>
    public int MaxConcurrency { get; set; } = 1;

    /// <summary>
    /// Gets or sets the bounded capacity for requests waiting in the internal queue.
    /// In <see cref="RequestBatchFullMode.Wait"/> mode, an explicit submission may exceed this value and is admitted
    /// in consecutive capacity-sized slices. <see cref="RequestBatchFullMode.Fail"/> rejects an oversized submission.
    /// </summary>
    public int MaxPendingRequests { get; set; } = 8192;

    /// <summary>
    /// Gets or sets how new requests behave when <see cref="MaxPendingRequests"/> is reached.
    /// </summary>
    public RequestBatchFullMode FullMode { get; set; } = RequestBatchFullMode.Wait;

    internal RequestBatchPartitionKey<TRequest>? PartitionKey { get; private set; }

    /// <summary>
    /// Routes requests with equal finite, integer-valued numeric keys to the same queue partition.
    /// The partition count must be at least one and is independent of <see cref="MaxConcurrency"/>.
    /// A count of one disables keyed routing and does not invoke the selector.
    /// Routing does not guarantee handler ordering or serial execution.
    /// </summary>
    /// <typeparam name="TNumber">The numeric key type.</typeparam>
    /// <param name="partitionKeySelector">A deterministic, side-effect-free function that selects a request key.</param>
    /// <param name="partitionCount">The number of queue partitions used for keyed routing.</param>
    public void UsePartitionKey<TNumber>(Func<TRequest, TNumber> partitionKeySelector, int partitionCount)
        where TNumber : INumber<TNumber>
    {
        ArgumentNullException.ThrowIfNull(partitionKeySelector);
        if (partitionCount < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partitionCount), partitionCount, "Partition count must be at least one.");
        }

        PartitionKey = partitionCount == 1
            ? null
            : RequestBatchPartitionKey<TRequest>.Create(partitionKeySelector, partitionCount);
    }

    /// <summary>
    /// Routes requests with equal string keys to the same queue partition.
    /// The partition count must be at least one and is independent of <see cref="MaxConcurrency"/>.
    /// A count of one disables keyed routing and does not invoke the selector.
    /// Routing does not guarantee handler ordering or serial execution.
    /// </summary>
    /// <param name="partitionKeySelector">
    /// A deterministic, side-effect-free function that selects a non-null request key.
    /// </param>
    /// <param name="partitionCount">The number of queue partitions used for keyed routing.</param>
    public void UsePartitionKey(Func<TRequest, string> partitionKeySelector, int partitionCount)
    {
        ArgumentNullException.ThrowIfNull(partitionKeySelector);
        if (partitionCount < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partitionCount), partitionCount, "Partition count must be at least one.");
        }

        PartitionKey = partitionCount == 1
            ? null
            : RequestBatchPartitionKey<TRequest>.Create(partitionKeySelector, partitionCount);
    }

    internal RequestBatchOptions<TRequest> Snapshot() => (RequestBatchOptions<TRequest>)MemberwiseClone();

    /// <summary>
    /// Adapts the startup settings to the internal entries used by a request/response batcher.
    /// </summary>
    /// <param name="requestSelector">Selects the original request from an entry for partition routing.</param>
    internal RequestBatchOptions<TEntry> ForEntries<TEntry>(Func<TEntry, TRequest> requestSelector) =>
        new()
        {
            BatchSize = BatchSize,
            MaxConcurrency = MaxConcurrency,
            MaxPendingRequests = MaxPendingRequests,
            FullMode = FullMode,
            PartitionKey = PartitionKey?.Project(requestSelector),
            ReloadableSection = ReloadableSection,
        };

    internal void Validate()
    {
        if (BatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(BatchSize), BatchSize, "Batch size must be greater than zero.");
        }

        if (MaxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxConcurrency), MaxConcurrency, "Maximum concurrency must be greater than zero.");
        }

        if (MaxPendingRequests <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxPendingRequests), MaxPendingRequests, "Maximum pending requests must be greater than zero.");
        }

        if (!Enum.IsDefined(FullMode))
        {
            throw new ArgumentOutOfRangeException(nameof(FullMode), FullMode, "Unknown full mode.");
        }
    }
}
