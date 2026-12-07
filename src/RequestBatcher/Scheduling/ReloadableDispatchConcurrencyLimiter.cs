using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RequestBatcher.Diagnostics;
using RequestBatcher.Diagnostics.Logging;

namespace RequestBatcher.Scheduling;

/// <summary>
/// Limits concurrent Handler batches for a batcher with a single dispatch loop and a reloadable limit.
/// </summary>
/// <remarks>
/// The dispatch loop awaits each capacity wait before starting the next, so it can reuse one wait source.
/// Handler completions, configuration changes, and cancellation can race to signal the pending wait.
/// </remarks>
internal sealed class ReloadableDispatchConcurrencyLimiter<TRequest> : IDispatchConcurrencyLimiter<TRequest>, IDisposable, IValueTaskSource
{
    private readonly object _gate = new();
    private readonly object _reloadLock = new();
    private readonly IOptionsMonitor<RequestBatchReloadableOptions> _options;
    private readonly string _optionsName;
    private readonly ILogger _logger;
    private readonly RequestBatcherMetadata _metadata;
    private readonly IDisposable? _subscription;
    private bool _acceptUpdates = true;
    private int _target;
    private int _active;
    private ManualResetValueTaskSourceCore<bool> _waitSignal = new() { RunContinuationsAsynchronously = true };
    private bool _hasWaiter;
    private TaskCompletionSource? _drained;

    public ReloadableDispatchConcurrencyLimiter(
        [FromKeyedServices] RequestBatchOptions<TRequest> startupOptions,
        [FromKeyedServices] RequestBatcherMetadata<TRequest> metadata,
        IOptionsMonitor<RequestBatchReloadableOptions> reloadableOptions,
        ILogger<ReloadableDispatchConcurrencyLimiter<TRequest>> logger)
    {
        ArgumentNullException.ThrowIfNull(startupOptions);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(reloadableOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        _metadata = metadata;

        _options = reloadableOptions;
        _optionsName = metadata.BatcherId;
        _target = startupOptions.MaxConcurrency;

        _subscription = reloadableOptions.OnChange((_, name) =>
        {
            if (string.Equals(name, _optionsName, StringComparison.Ordinal))
            {
                // Concurrent notifications can arrive out of order, so read the latest snapshot under the reload lock.
                ApplyReloadableOptions();
            }
        });

        try
        {
            // Subscribe first so a configuration change during construction is not missed.
            ApplyReloadableOptions();
        }
        catch
        {
            _subscription?.Dispose();
            throw;
        }
    }

    private void ApplyReloadableOptions()
    {
        lock (_reloadLock)
        {
            var candidate = _options.Get(_optionsName);
            var previous = 0;
            lock (_gate)
            {
                if (!_acceptUpdates)
                {
                    return;
                }

                if (candidate.Error is null)
                {
                    previous = _target;
                    if (previous == candidate.MaxConcurrency)
                    {
                        return;
                    }

                    _target = candidate.MaxConcurrency;
                    SignalWaiterIfCapacityAvailable();
                }
            }

            if (candidate.Error is not null)
            {
                _logger.ReloadableOptionsRejected(_metadata.RequestTypeName, _metadata.BatcherName, candidate.Error);
            }
            else
            {
                _logger.MaxConcurrencyChanged(
                    _metadata.RequestTypeName,
                    _metadata.BatcherName,
                    previous,
                    candidate.MaxConcurrency);
            }
        }
    }

    public void StopUpdates()
    {
        lock (_gate)
        {
            _acceptUpdates = false;
        }
    }

    public void Dispose() => _subscription?.Dispose();

    public ValueTask WaitToPullAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _active) < Volatile.Read(ref _target))
        {
            return ValueTask.CompletedTask;
        }

        return WaitForCapacityAsync(claimSlot: false, cancellationToken);
    }

    public ValueTask AcquireForDispatchAsync(CancellationToken cancellationToken) =>
        WaitForCapacityAsync(claimSlot: true, cancellationToken);

    // Before a pull, the reader only checks capacity. The limit can fall while the pull waits for data,
    // so after the pull it sets claimSlot to recheck the limit and reserve a slot under the same lock.
    private async ValueTask WaitForCapacityAsync(bool claimSlot, CancellationToken cancellationToken)
    {
        while (true)
        {
            ValueTask wait;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_active < _target)
                {
                    if (claimSlot)
                    {
                        _active++;
                    }

                    return;
                }

                // Only the dispatch loop waits here. Its previous wait has already been consumed.
                _waitSignal.Reset();
                _hasWaiter = true;
                wait = new ValueTask(this, _waitSignal.Version);
            }

            using var registration = cancellationToken.UnsafeRegister(
                static state => ((ReloadableDispatchConcurrencyLimiter<TRequest>)state!).SignalCanceledWaiter(), this);
            await wait.ConfigureAwait(false);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _active--;
            SignalWaiterIfCapacityAvailable();
            if (_active == 0)
            {
                _drained?.TrySetResult();
            }
        }
    }

    // Called after the dispatch loop exits, when no new claims can be made.
    public Task WaitForDrainAsync()
    {
        lock (_gate)
        {
            if (_active == 0)
            {
                return Task.CompletedTask;
            }

            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drained.Task;
        }
    }

    private void SignalCanceledWaiter()
    {
        lock (_gate)
        {
            SignalWaiter();
        }
    }

    private void SignalWaiterIfCapacityAvailable()
    {
        if (_active < _target)
        {
            SignalWaiter();
        }
    }

    private void SignalWaiter()
    {
        if (_hasWaiter)
        {
            _hasWaiter = false;
            _waitSignal.SetResult(true);
        }
    }

    void IValueTaskSource.GetResult(short token) => _waitSignal.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _waitSignal.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _waitSignal.OnCompleted(continuation, state, token, flags);
}
