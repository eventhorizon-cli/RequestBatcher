using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using BufferQueue;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RequestBatcher.Diagnostics;
using RequestBatcher.Diagnostics.Metrics;
using RequestBatcher.PendingRequests;
using RequestBatcher.Scheduling;

namespace RequestBatcher.Tests.Scheduling;

public sealed class ConsumerFailureTests
{
    [Fact]
    public async Task DisposeAsync_ConsumerFailsSynchronously_IsolatesStartupContextAndReportsFailure()
    {
        var startupOptions = new RequestBatchOptions<int>
        {
            MaxConcurrency = 1,
        };
        var metadata = new RequestBatcherMetadata<int>();
        using var activity = new Activity("initializing-request").Start();
        var ambient = new AsyncLocal<string?> { Value = "initializing-request" };
        var expected = new TestConsumerException();
        var observedActivity = activity;
        var observedAmbient = ambient.Value;
        var producer = new Mock<IBufferProducer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        var consumer = new Mock<IBufferPullConsumer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        consumer.Setup(candidate => candidate.ConsumeAsync(It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                observedActivity = Activity.Current;
                observedAmbient = ambient.Value;
            })
            .Throws(expected);
        var bufferQueue = new Mock<IBufferQueue>(MockBehavior.Strict);
        bufferQueue.Setup(candidate => candidate.GetProducer<PendingBatchRequest<int>>(
                metadata.BatcherId))
            .Returns(producer.Object);
        bufferQueue.Setup(candidate => candidate.CreatePullConsumer<PendingBatchRequest<int>>(
                It.IsAny<BufferPullConsumerOptions>()))
            .Returns(consumer.Object);

        await using var metrics = new RequestBatcherMetrics([new(128)]);
        using var concurrencyLimiter = new DispatchConcurrencyLimiter<int>(startupOptions);
        var coordinator = new RequestBatchCoordinator<int>(
            bufferQueue.Object,
            metrics,
            NullLogger<RequestBatchCoordinator<int>>.Instance,
            startupOptions,
            metadata,
            (_, _) => ValueTask.CompletedTask,
            concurrencyLimiter);

        Assert.Same(activity, Activity.Current);
        Assert.Equal("initializing-request", ambient.Value);
        var actual = await Assert.ThrowsAsync<TestConsumerException>(
            () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(expected, actual);
        Assert.Null(observedActivity);
        Assert.Null(observedAmbient);
        Assert.Same(activity, Activity.Current);
        Assert.Equal("initializing-request", ambient.Value);
        bufferQueue.VerifyAll();
        consumer.VerifyAll();
    }

    [Fact]
    public async Task DisposeAsync_ConsumerBatchListFails_ReportsFailureOnRepeatedCalls()
    {
        var startupOptions = new RequestBatchOptions<int>
        {
            MaxConcurrency = 64,
        };
        var metadata = new RequestBatcherMetadata<int>();
        var expected = new TestConsumerException();
        var submitted = new TaskCompletionSource<PendingBatchRequest<int>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new TestProducer(metadata.BatcherId, submitted);
        var consumer = new TestConsumer(metadata.BatcherId, submitted.Task, expected);

        var bufferQueue = new Mock<IBufferQueue>(MockBehavior.Strict);
        bufferQueue
            .Setup(candidate => candidate.GetProducer<PendingBatchRequest<int>>(
                metadata.BatcherId))
            .Returns(producer);
        bufferQueue
            .Setup(candidate => candidate.CreatePullConsumer<PendingBatchRequest<int>>(
                It.Is<BufferPullConsumerOptions>(options =>
                    options.TopicName == metadata.BatcherId &&
                    options.GroupName == RequestBatchCoordinator<int>.ConsumerGroupName &&
                    options.BatchSize == 128 &&
                    options.AutoCommit)))
            .Returns(consumer);

        await using var metrics = new RequestBatcherMetrics([new(128)]);
        using var concurrencyLimiter = new DispatchConcurrencyLimiter<int>(startupOptions);
        var coordinator = new RequestBatchCoordinator<int>(
            bufferQueue.Object,
            metrics,
            NullLogger<RequestBatchCoordinator<int>>.Instance,
            startupOptions,
            metadata,
            (_, _) => ValueTask.CompletedTask,
            concurrencyLimiter);

        var processing = coordinator.ExecuteAsync(42);

        var requestException = await Assert.ThrowsAsync<TestConsumerException>(
            () => processing.WaitAsync(TimeSpan.FromSeconds(5)));
        var firstDisposeException = await Assert.ThrowsAsync<TestConsumerException>(
            () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var disposeException = await Assert.ThrowsAsync<TestConsumerException>(
            () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(expected, requestException);
        Assert.Same(expected, firstDisposeException);
        Assert.Same(expected, disposeException);
        bufferQueue.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ConsumerFails_IsolatesFailureContext(bool alreadySuppressed)
    {
        var startupOptions = new RequestBatchOptions<int>
        {
            MaxConcurrency = 1,
        };
        var metadata = new RequestBatcherMetadata<int>();
        using var activity = new Activity("initializing-request").Start();
        var ambient = new AsyncLocal<string?> { Value = "initializing-request" };
        var expected = new TestConsumerException();
        var allowConsumerToFail = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var producerRegistered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observation = new CancellationContextObservation(ambient, cancellationObserved);
        CancellationTokenRegistration cancellationRegistration = default;
        var producer = new Mock<IBufferProducer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        producer
            .Setup(candidate => candidate.ProduceAsync(
                It.IsAny<PendingBatchRequest<int>>(),
                It.IsAny<CancellationToken>()))
            .Returns((PendingBatchRequest<int> _, CancellationToken cancellationToken) =>
            {
                cancellationRegistration = cancellationToken.UnsafeRegister(
                    static state =>
                    {
                        var callbackState = (CancellationContextObservation)state!;
                        callbackState.Activity = Activity.Current;
                        callbackState.Ambient = callbackState.AmbientLocal.Value;
                        callbackState.FlowSuppressed = ExecutionContext.IsFlowSuppressed();
                        callbackState.CancellationObserved.TrySetResult();
                    },
                    observation);
                producerRegistered.SetResult();
                return ValueTask.CompletedTask;
            });
        var consumer = new Mock<IBufferPullConsumer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        consumer
            .Setup(candidate => candidate.ConsumeAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken cancellationToken) =>
                ConsumeAndThrowAfterGateAsync<PendingBatchRequest<int>>(
                    allowConsumerToFail.Task,
                    expected,
                    cancellationToken));

        var bufferQueue = new Mock<IBufferQueue>(MockBehavior.Strict);
        bufferQueue
            .Setup(candidate => candidate.GetProducer<PendingBatchRequest<int>>(
                metadata.BatcherId))
            .Returns(producer.Object);
        bufferQueue
            .Setup(candidate => candidate.CreatePullConsumer<PendingBatchRequest<int>>(
                It.IsAny<BufferPullConsumerOptions>()))
            .Returns(consumer.Object);

        await using var metrics = new RequestBatcherMetrics([new(128)]);
        using var concurrencyLimiter = new DispatchConcurrencyLimiter<int>(startupOptions);
        RequestBatchCoordinator<int> coordinator;
        using (alreadySuppressed ? ExecutionContext.SuppressFlow() : default)
        {
            coordinator = new RequestBatchCoordinator<int>(
                bufferQueue.Object,
                metrics,
                NullLogger<RequestBatchCoordinator<int>>.Instance,
                startupOptions,
                metadata,
                (_, _) => ValueTask.CompletedTask,
                concurrencyLimiter);

            Assert.Equal(alreadySuppressed, ExecutionContext.IsFlowSuppressed());
            Assert.Same(activity, Activity.Current);
            Assert.Equal("initializing-request", ambient.Value);
        }

        try
        {
            var processing = coordinator.ExecuteAsync(42);
            await producerRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            allowConsumerToFail.SetResult();

            var requestException = await Assert.ThrowsAsync<TestConsumerException>(
                () => processing.WaitAsync(TimeSpan.FromSeconds(5)));
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposeException = await Assert.ThrowsAsync<TestConsumerException>(
                () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Same(expected, requestException);
            Assert.Same(expected, disposeException);
            Assert.Null(observation.Activity);
            Assert.Null(observation.Ambient);
            Assert.False(observation.FlowSuppressed);
            Assert.False(ExecutionContext.IsFlowSuppressed());
            Assert.Same(activity, Activity.Current);
            Assert.Equal("initializing-request", ambient.Value);
            producer.VerifyAll();
            consumer.VerifyAll();
            bufferQueue.VerifyAll();
        }
        finally
        {
            allowConsumerToFail.TrySetResult();
            cancellationRegistration.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteAsync_ConsumerFailsBeforeDispatch_FailsQueuedRequestsAndRejectsLaterSubmissions()
    {
        var startupOptions = new RequestBatchOptions<int>
        {
            MaxConcurrency = 1,
        };
        var metadata = new RequestBatcherMetadata<int>();
        var expected = new TestConsumerException();
        var allSubmitted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var submittedRequests = new ConcurrentQueue<PendingBatchRequest<int>>();
        var submittedCount = 0;
        var handlerInvocationCount = 0;
        var producer = new Mock<IBufferProducer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        producer
            .Setup(candidate => candidate.ProduceAsync(
                It.IsAny<PendingBatchRequest<int>>(),
                It.IsAny<CancellationToken>()))
            .Returns((PendingBatchRequest<int> request, CancellationToken _) =>
            {
                submittedRequests.Enqueue(request);
                if (Interlocked.Increment(ref submittedCount) == 2)
                {
                    allSubmitted.SetResult();
                }

                return ValueTask.CompletedTask;
            });
        var consumer = new Mock<IBufferPullConsumer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        consumer
            .Setup(candidate => candidate.ConsumeAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken cancellationToken) =>
                ConsumeAndThrowAsync<PendingBatchRequest<int>>(allSubmitted.Task, expected, cancellationToken));

        var bufferQueue = new Mock<IBufferQueue>(MockBehavior.Strict);
        bufferQueue
            .Setup(candidate => candidate.GetProducer<PendingBatchRequest<int>>(
                metadata.BatcherId))
            .Returns(producer.Object);
        bufferQueue
            .Setup(candidate => candidate.CreatePullConsumer<PendingBatchRequest<int>>(
                It.Is<BufferPullConsumerOptions>(options =>
                    options.TopicName == metadata.BatcherId &&
                    options.GroupName == RequestBatchCoordinator<int>.ConsumerGroupName &&
                    options.BatchSize == 128 &&
                    options.AutoCommit)))
            .Returns(consumer.Object);

        await using var metrics = new RequestBatcherMetrics([new(128)]);
        using var concurrencyLimiter = new DispatchConcurrencyLimiter<int>(startupOptions);
        var coordinator = new RequestBatchCoordinator<int>(
            bufferQueue.Object,
            metrics,
            NullLogger<RequestBatchCoordinator<int>>.Instance,
            startupOptions,
            metadata,
            (_, _) =>
            {
                Interlocked.Increment(ref handlerInvocationCount);
                return ValueTask.CompletedTask;
            },
            concurrencyLimiter);

        var first = coordinator.ExecuteAsync(1);
        var second = coordinator.ExecuteAsync(2);
        await allSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var firstException = await Assert.ThrowsAsync<TestConsumerException>(
            () => first.WaitAsync(TimeSpan.FromSeconds(5)));
        var secondException = await Assert.ThrowsAsync<TestConsumerException>(
            () => second.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(expected, firstException);
        Assert.Same(expected, secondException);
        Assert.Equal(0, Volatile.Read(ref handlerInvocationCount));
        Assert.Equal(2, submittedRequests.Count);
        foreach (var request in submittedRequests)
        {
            var requestException = await Assert.ThrowsAsync<TestConsumerException>(
                () => request.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(expected, requestException);
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => coordinator.ExecuteAsync(3).WaitAsync(TimeSpan.FromSeconds(5)));

        var firstDisposeException = await Assert.ThrowsAsync<TestConsumerException>(
            () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var secondDisposeException = await Assert.ThrowsAsync<TestConsumerException>(
            () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(expected, firstDisposeException);
        Assert.Same(expected, secondDisposeException);
        producer.VerifyAll();
        consumer.VerifyAll();
        bufferQueue.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ConsumerStopsWithoutShutdown_FailsQueuedRequestsAndReportsSameFailure(
        bool canceled)
    {
        var startupOptions = new RequestBatchOptions<int>
        {
            MaxConcurrency = 1,
        };
        var metadata = new RequestBatcherMetadata<int>();
        var allSubmitted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowConsumerToStop = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var submittedRequests = new ConcurrentQueue<PendingBatchRequest<int>>();
        var submittedCount = 0;
        var handlerInvocationCount = 0;
        var producer = new Mock<IBufferProducer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        producer
            .Setup(candidate => candidate.ProduceAsync(
                It.IsAny<PendingBatchRequest<int>>(),
                It.IsAny<CancellationToken>()))
            .Returns((PendingBatchRequest<int> request, CancellationToken _) =>
            {
                submittedRequests.Enqueue(request);
                if (Interlocked.Increment(ref submittedCount) == 2)
                {
                    allSubmitted.SetResult();
                }

                return ValueTask.CompletedTask;
            });
        var consumer = new Mock<IBufferPullConsumer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        consumer
            .Setup(candidate => candidate.ConsumeAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken cancellationToken) =>
                ConsumeAndStopAsync<PendingBatchRequest<int>>(
                    allSubmitted.Task,
                    allowConsumerToStop.Task,
                    canceled,
                    cancellationToken));

        var bufferQueue = new Mock<IBufferQueue>(MockBehavior.Strict);
        bufferQueue
            .Setup(candidate => candidate.GetProducer<PendingBatchRequest<int>>(
                metadata.BatcherId))
            .Returns(producer.Object);
        bufferQueue
            .Setup(candidate => candidate.CreatePullConsumer<PendingBatchRequest<int>>(
                It.Is<BufferPullConsumerOptions>(options =>
                    options.TopicName == metadata.BatcherId &&
                    options.GroupName == RequestBatchCoordinator<int>.ConsumerGroupName &&
                    options.BatchSize == 128 &&
                    options.AutoCommit)))
            .Returns(consumer.Object);

        await using var metrics = new RequestBatcherMetrics([new(128)]);
        using var concurrencyLimiter = new DispatchConcurrencyLimiter<int>(startupOptions);
        var coordinator = new RequestBatchCoordinator<int>(
            bufferQueue.Object,
            metrics,
            NullLogger<RequestBatchCoordinator<int>>.Instance,
            startupOptions,
            metadata,
            (_, _) =>
            {
                Interlocked.Increment(ref handlerInvocationCount);
                return ValueTask.CompletedTask;
            },
            concurrencyLimiter);

        try
        {
            var first = coordinator.ExecuteAsync(1);
            var second = coordinator.ExecuteAsync(2);
            await allSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            allowConsumerToStop.SetResult();

            var firstException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => first.WaitAsync(TimeSpan.FromSeconds(5)));
            var secondException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => second.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Contains("stopped unexpectedly", firstException.Message);
            Assert.Same(firstException, secondException);
            Assert.Equal(0, Volatile.Read(ref handlerInvocationCount));
            Assert.Equal(2, submittedRequests.Count);
            foreach (var request in submittedRequests)
            {
                Assert.True(request.Completion.IsFaulted);
                var requestException = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => request.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Same(firstException, requestException);
            }

            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => coordinator.ExecuteAsync(3).WaitAsync(TimeSpan.FromSeconds(5)));

            var firstDisposeException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            var secondDisposeException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Same(firstException, firstDisposeException);
            Assert.Same(firstException, secondDisposeException);
            producer.VerifyAll();
            consumer.VerifyAll();
            bufferQueue.VerifyAll();
        }
        finally
        {
            allSubmitted.TrySetResult();
            allowConsumerToStop.TrySetResult();
        }
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> ConsumeAndFailAsync<T>(
        Task<T> submitted,
        Exception exception,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = await submitted.WaitAsync(cancellationToken);
        yield return new FailingReadOnlyList<T>(request, exception);
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> ConsumeAndThrowAsync<T>(
        Task submitted,
        Exception exception,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await submitted.WaitAsync(cancellationToken);
        if (exception is not null)
        {
            throw exception;
        }

        yield break;
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> ConsumeAndStopAsync<T>(
        Task submitted,
        Task allowStop,
        bool canceled,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await submitted.WaitAsync(cancellationToken);
        await allowStop.WaitAsync(cancellationToken);
        if (canceled)
        {
            throw new OperationCanceledException(new CancellationToken(canceled: true));
        }

        yield break;
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> ConsumeAndThrowAfterGateAsync<T>(
        Task limiter,
        Exception exception,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await limiter.WaitAsync(cancellationToken);
        if (exception is not null)
        {
            throw exception;
        }

        yield break;
    }

    private sealed class FailingReadOnlyList<T>(T request, Exception exception) : IReadOnlyList<T>
    {
        public int Count => 2;

        public T this[int index] => index switch
        {
            0 => request,
            1 => throw exception,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public IEnumerator<T> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
            {
                yield return this[index];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class TestProducer(
        string topicName,
        TaskCompletionSource<PendingBatchRequest<int>> submitted)
        : IBufferProducer<PendingBatchRequest<int>>
    {
        public string TopicName => topicName;

        public ValueTask<bool> TryProduceAsync(
            PendingBatchRequest<int> item,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            submitted.TrySetResult(item);
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> TryProduceAsync(
            ReadOnlyMemory<PendingBatchRequest<int>> items,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask ProduceAsync(
            PendingBatchRequest<int> item,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            submitted.TrySetResult(item);
            return ValueTask.CompletedTask;
        }

        public ValueTask ProduceAsync(
            ReadOnlyMemory<PendingBatchRequest<int>> items,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class TestConsumer(
        string topicName,
        Task<PendingBatchRequest<int>> submitted,
        Exception exception)
        : IBufferPullConsumer<PendingBatchRequest<int>>
    {
        public string TopicName => topicName;

        public string GroupName => RequestBatchCoordinator<int>.ConsumerGroupName;

        public IAsyncEnumerable<IReadOnlyList<PendingBatchRequest<int>>> ConsumeAsync(
            CancellationToken cancellationToken = default) =>
            ConsumeAndFailAsync(submitted, exception, cancellationToken);

        public ValueTask CommitAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestConsumerException : Exception;

    private sealed class CancellationContextObservation(
        AsyncLocal<string?> ambientLocal,
        TaskCompletionSource cancellationObserved)
    {
        public AsyncLocal<string?> AmbientLocal { get; } = ambientLocal;

        public TaskCompletionSource CancellationObserved { get; } = cancellationObserved;

        public Activity? Activity { get; set; }

        public string? Ambient { get; set; }

        public bool FlowSuppressed { get; set; }
    }
}
