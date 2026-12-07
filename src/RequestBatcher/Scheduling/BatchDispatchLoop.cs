using System.Runtime.ExceptionServices;
using BufferQueue;
using Microsoft.Extensions.Logging;
using RequestBatcher.Diagnostics;
using RequestBatcher.Diagnostics.Logging;
using RequestBatcher.Diagnostics.Metrics;
using RequestBatcher.Handlers;
using RequestBatcher.PendingRequests;

namespace RequestBatcher.Scheduling;

internal sealed class BatchDispatchLoop<TRequest> : IAsyncDisposable
{
    private readonly RequestBatchConsumer<TRequest> _batchConsumer;
    private readonly CancellationTokenSource _executionFailureCancellation = new();
    private readonly IDispatchConcurrencyLimiter<TRequest> _concurrencyLimiter;
    private readonly ILogger _logger;
    private readonly RequestBatcherMetrics _metrics;
    private readonly RequestBatcherMetadata _metadata;

    private Exception? _executionFailure;

    public BatchDispatchLoop(
        RequestBatchHandler<TRequest> handler,
        IDispatchConcurrencyLimiter<TRequest> concurrencyLimiter,
        ILogger logger,
        RequestBatcherMetadata metadata,
        RequestBatcherMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(concurrencyLimiter);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(metadata);

        _batchConsumer = new RequestBatchConsumer<TRequest>(handler, logger, metadata, metrics);
        _concurrencyLimiter = concurrencyLimiter;
        _logger = logger;
        _metrics = metrics;
        _metadata = metadata;
    }

    public async Task RunAsync(
        IBufferPullConsumer<PendingBatchRequest<TRequest>> consumer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumer);

        using var dispatchCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _executionFailureCancellation.Token);
        var dispatchToken = dispatchCancellation.Token;
        using var backlogRegistration = _metrics.RegisterBacklog(
            consumer,
            _metadata.RequestTypeName,
            _metadata.BatcherName);

        try
        {
            await using var enumerator = consumer
                .ConsumeAsync(dispatchToken)
                .GetAsyncEnumerator(dispatchToken);

            while (true)
            {
                await _concurrencyLimiter.WaitToPullAsync(dispatchToken).ConfigureAwait(false);
                bool enumerationEnded;
                try
                {
                    enumerationEnded = !await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch
                {
                    _concurrencyLimiter.ReleaseUnusedSlot();
                    throw;
                }

                if (enumerationEnded)
                {
                    _concurrencyLimiter.ReleaseUnusedSlot();
                    return;
                }

                await _concurrencyLimiter.AcquireForDispatchAsync(dispatchToken).ConfigureAwait(false);
                try
                {
                    StartExecution(enumerator.Current, cancellationToken);
                }
                catch
                {
                    _concurrencyLimiter.Release();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (GetExecutionFailure() is { } executionFailure)
        {
            _logger.ConsumerFailed(executionFailure, _metadata.RequestTypeName);
            ExceptionDispatchInfo.Capture(executionFailure).Throw();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.ConsumerFailed(exception, _metadata.RequestTypeName);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // The coordinator calls this once after awaiting RunAsync, so no new execution can acquire a permit.
        await _concurrencyLimiter.WaitForDrainAsync().ConfigureAwait(false);
        _executionFailureCancellation.Dispose();
    }

    private void StartExecution(
        IReadOnlyList<PendingBatchRequest<TRequest>> pendingRequests,
        CancellationToken cancellationToken)
    {
        var processing = _batchConsumer.ExecuteAsync(pendingRequests, cancellationToken);
        if (processing.IsCompletedSuccessfully)
        {
            _concurrencyLimiter.Release();
            return;
        }

        _ = ProcessBatchAsync(processing);
    }

    private async Task ProcessBatchAsync(ValueTask processing)
    {
        try
        {
            await processing.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (Interlocked.CompareExchange(ref _executionFailure, exception, null) is null)
            {
                _executionFailureCancellation.Cancel();
            }
        }
        finally
        {
            _concurrencyLimiter.Release();
        }
    }

    private Exception? GetExecutionFailure() => Volatile.Read(ref _executionFailure);
}
