using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using BufferQueue;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using RequestBatcher.Diagnostics;
using RequestBatcher.Diagnostics.Metrics;
using RequestBatcher.PendingRequests;
using RequestBatcher.Scheduling;

namespace RequestBatcher.Tests.Scheduling;

public sealed class ReloadableConcurrencyTests
{
    [Theory]
    [InlineData(null, 2)]
    [InlineData("invalid", 4)]
    public async Task ExecuteAsync_MissingOrInvalidOverrideThenCorrection_StartsQueuedBatchesAtLatestLimit(
        string? overrideValue, int expectedLimitAfterReload)
    {
        const string key = "batcher:MaxConcurrency";
        using var configuration = new TestConfiguration();
        configuration.Set(key, overrideValue);

        var probe = new HandlerProbe();
        await using var provider = CreateProvider(configuration, probe, registeredConcurrency: 2);
        var batcher = provider.GetRequiredService<IRequestBatcher<int>>();
        var limiter = GetLimiter(batcher);
        var requests = Enumerable.Range(0, 8).Select(request => batcher.ExecuteAsync(request)).ToArray();

        try
        {
            await probe.WaitForStartedAsync(1, 2);
            AssertLimiter(limiter, target: 2, active: 2);

            configuration.Set(key, "4");
            await probe.WaitForStartedAsync(3, 4);
            configuration.Set(key, overrideValue);
            AssertLimiter(limiter, target: expectedLimitAfterReload, active: 4);
            configuration.Set(key, "8");
            await probe.WaitForStartedAsync(7, 8);
            Assert.Equal(8, probe.Active);
        }
        finally
        {
            probe.ReleaseAll();
        }

        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Enumerable.Range(0, 8), probe.Handled.Order());
        Assert.All(probe.Handled.GroupBy(static request => request), group => Assert.Single(group));
    }

    [Fact]
    public async Task ExecuteAsync_ReloadDecreasesLimit_ExistingWorkFinishesBeforeNinthStarts()
    {
        using var configuration = new TestConfiguration("batcher", "MaxConcurrency", "8");
        var probe = new HandlerProbe();
        await using var provider = CreateProvider(configuration, probe, 8);
        var batcher = provider.GetRequiredService<IRequestBatcher<int>>();
        var firstEight = Enumerable.Range(0, 8).Select(request => batcher.ExecuteAsync(request)).ToArray();
        var ninth = batcher.ExecuteAsync(8);
        try
        {
            await probe.WaitForStartedAsync(7, 8);
            configuration.Set("batcher:MaxConcurrency", "2");
            var limiter = GetLimiter(provider.GetRequiredService<RequestBatchCoordinator<int>>());
            AssertLimiter(limiter, target: 2, active: 8);
            Assert.False(probe.Started[8].Task.IsCompleted);

            for (var request = 0; request < 7; request++)
            {
                probe.Release(request);
            }

            await Task.WhenAll(firstEight.Take(7)).WaitAsync(TimeSpan.FromSeconds(5));
            await probe.WaitForStartedAsync(8, 2);
            Assert.Equal(2, probe.Active);

            probe.Release(7);
            probe.Release(8);
            await Task.WhenAll(firstEight.Append(ninth)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(Enumerable.Range(0, 9), probe.Handled.Order());
            Assert.All(probe.Handled.GroupBy(static request => request), group => Assert.Single(group));
        }
        finally
        {
            probe.ReleaseAll();
        }
    }

    [Theory]
    [InlineData("not-an-integer")]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task Reload_InvalidValueThenRemoval_RetainsLimitThenRestoresRegisteredValue(string invalid)
    {
        using var configuration = new TestConfiguration("batcher", "MaxConcurrency", invalid);
        var probe = new HandlerProbe();
        await using var provider = CreateProvider(configuration, probe, 2);
        var coordinator = provider.GetRequiredService<RequestBatchCoordinator<int>>();
        var limiter = GetLimiter(coordinator);

        AssertLimiter(limiter, target: 2, active: 0);
        configuration.Set("batcher:MaxConcurrency", "5");
        AssertLimiter(limiter, target: 5, active: 0);
        configuration.Set("batcher:MaxConcurrency", invalid);
        AssertLimiter(limiter, target: 5, active: 0);
        configuration.Remove("batcher:MaxConcurrency");
        AssertLimiter(limiter, target: 2, active: 0);
    }

    [Fact]
    public async Task Reload_UnknownKeysAreIgnored_UsesConcurrencyAndRestoresRegisteredValue()
    {
        using var configuration = new TestConfiguration(
            ("batcher", "MaxConcurrency", "5"),
            ("batcher", "BatchSize", "64"),
            ("batcher", "Nested:Unknown", "ignored"));
        var probe = new HandlerProbe();
        await using var provider = CreateProvider(configuration, probe, 2);
        var limiter = GetLimiter(provider.GetRequiredService<RequestBatchCoordinator<int>>());

        AssertLimiter(limiter, target: 5, active: 0);
        configuration.Set("batcher:MaxConcurrency", "3");
        AssertLimiter(limiter, target: 3, active: 0);
        configuration.Set("batcher:MaxConcurrency", "7");
        AssertLimiter(limiter, target: 7, active: 0);
        configuration.Remove("batcher:MaxConcurrency");
        AssertLimiter(limiter, target: 2, active: 0);
    }

    [Fact]
    public async Task Reload_NamedRegistration_ChangesOnlyItsConcurrencyGate()
    {
        using var configuration = new TestConfiguration(
            ("default", "MaxConcurrency", "2"),
            ("named", "MaxConcurrency", "2"));
        var probe = new HandlerProbe();
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddRequestBatcher<int, ControlledHandler>(
            ServiceLifetime.Singleton,
            options =>
            {
                options.MaxConcurrency = 2;
                options.BindReloadableOptions(configuration.Root.GetSection("default"));
            });
        services.AddRequestBatcher<int, ControlledHandler>(
            "named",
            ServiceLifetime.Singleton,
            options =>
            {
                options.MaxConcurrency = 2;
                options.BindReloadableOptions(configuration.Root.GetSection("named"));
            });
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var defaultCoordinator = provider.GetRequiredService<RequestBatchCoordinator<int>>();
        var namedCoordinator = provider.GetRequiredKeyedService<RequestBatchCoordinator<int>>("named");
        var defaultLimiter = GetLimiter(defaultCoordinator);
        var namedLimiter = GetLimiter(namedCoordinator);

        configuration.Set("named:MaxConcurrency", "6");

        AssertLimiter(defaultLimiter, target: 2, active: 0);
        AssertLimiter(namedLimiter, target: 6, active: 0);
    }

    [Fact]
    public async Task StopUpdates_NotificationBlockedInGet_IgnoresCandidateAndDisposesSubscription()
    {
        using var configuration = new TestConfiguration();
        var batcherOptions = new RequestBatchOptions<int> { MaxConcurrency = 2 };
        batcherOptions.BindReloadableOptions(configuration.Root.GetSection("batcher"));
        var metadata = new RequestBatcherMetadata<int>();
        var optionsName = metadata.BatcherId;
        var getBlocked = NewSignal();
        var releaseGet = NewSignal();
        var initial = new RequestBatchReloadableOptions { MaxConcurrency = 2 };
        var updated = new RequestBatchReloadableOptions { MaxConcurrency = 8 };
        var getCount = 0;
        Action<RequestBatchReloadableOptions, string?>? onChange = null;
        var options = new Mock<IOptionsMonitor<RequestBatchReloadableOptions>>(MockBehavior.Strict);
        options
            .Setup(monitor => monitor.Get(optionsName))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref getCount) == 1)
                {
                    return initial;
                }

                getBlocked.TrySetResult();
                releaseGet.Task.GetAwaiter().GetResult();
                return updated;
            });
        var subscription = new Mock<IDisposable>(MockBehavior.Strict);
        subscription.Setup(value => value.Dispose());
        options
            .Setup(monitor => monitor.OnChange(It.IsAny<Action<RequestBatchReloadableOptions, string?>>()))
            .Callback<Action<RequestBatchReloadableOptions, string?>>(listener => onChange = listener)
            .Returns(subscription.Object);

        var limiter = new ReloadableDispatchConcurrencyLimiter<int>(
            batcherOptions,
            metadata,
            options.Object,
            NullLogger<ReloadableDispatchConcurrencyLimiter<int>>.Instance);
        Task? notification = null;
        var disposed = false;
        try
        {
            AssertLimiter(limiter, target: 2, active: 0);
            notification = Task.Run(() => onChange!(updated, optionsName));
            await getBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            limiter.StopUpdates();
            limiter.Dispose();
            disposed = true;
            releaseGet.SetResult();
            await notification.WaitAsync(TimeSpan.FromSeconds(5));

            AssertLimiter(limiter, target: 2, active: 0);
            Assert.Equal(2, getCount);
            subscription.Verify(value => value.Dispose(), Times.Once);
            options.Verify(monitor => monitor.Get(optionsName), Times.Exactly(2));
            options.Verify(monitor => monitor.OnChange(
                It.IsAny<Action<RequestBatchReloadableOptions, string?>>()), Times.Once);
        }
        finally
        {
            releaseGet.TrySetResult();
            if (notification is not null)
            {
                await notification.WaitAsync(TimeSpan.FromSeconds(5));
            }

            if (!disposed)
            {
                limiter.Dispose();
            }
        }
    }

    [Fact]
    public void Constructor_InitialOptionsReadFails_DisposesReloadSubscription()
    {
        var startupOptions = new RequestBatchOptions<int> { MaxConcurrency = 2 };
        var metadata = new RequestBatcherMetadata<int>();
        var expected = new InvalidOperationException("Initial options failed.");
        var options = new Mock<IOptionsMonitor<RequestBatchReloadableOptions>>(MockBehavior.Strict);
        options
            .Setup(monitor => monitor.Get(metadata.BatcherId))
            .Throws(expected);
        var subscription = new Mock<IDisposable>(MockBehavior.Strict);
        subscription.Setup(value => value.Dispose());
        options
            .Setup(monitor => monitor.OnChange(It.IsAny<Action<RequestBatchReloadableOptions, string?>>()))
            .Returns(subscription.Object);

        var actual = Assert.Throws<InvalidOperationException>(() =>
            new ReloadableDispatchConcurrencyLimiter<int>(
                startupOptions,
                metadata,
                options.Object,
                NullLogger<ReloadableDispatchConcurrencyLimiter<int>>.Instance));

        Assert.Same(expected, actual);
        options.Verify(monitor => monitor.Get(metadata.BatcherId), Times.Once);
        options.Verify(monitor => monitor.OnChange(
            It.IsAny<Action<RequestBatchReloadableOptions, string?>>()), Times.Once);
        subscription.Verify(value => value.Dispose(), Times.Once);
    }

    [Fact]
    public async Task WaitForDrainAsync_MultiplePermitsActive_CompletesAfterFinalRelease()
    {
        var startupOptions = new RequestBatchOptions<int> { MaxConcurrency = 2 };
        var metadata = new RequestBatcherMetadata<int>();
        var options = new Mock<IOptionsMonitor<RequestBatchReloadableOptions>>(MockBehavior.Strict);
        options
            .Setup(monitor => monitor.Get(metadata.BatcherId))
            .Returns(new RequestBatchReloadableOptions { MaxConcurrency = 2 });
        options
            .Setup(monitor => monitor.OnChange(It.IsAny<Action<RequestBatchReloadableOptions, string?>>()))
            .Returns((IDisposable?)null);

        using var limiter = new ReloadableDispatchConcurrencyLimiter<int>(
            startupOptions,
            metadata,
            options.Object,
            NullLogger<ReloadableDispatchConcurrencyLimiter<int>>.Instance);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await limiter.WaitToPullAsync(timeout.Token);
        await limiter.AcquireForDispatchAsync(timeout.Token);
        await limiter.WaitToPullAsync(timeout.Token);
        await limiter.AcquireForDispatchAsync(timeout.Token);
        var drained = limiter.WaitForDrainAsync();

        Assert.False(drained.IsCompleted);
        limiter.Release();
        Assert.False(drained.IsCompleted);
        limiter.Release();
        await drained.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WaitToPullAsync_AfterCancellation_AllowsAnotherWait()
    {
        using var configuration = new TestConfiguration("batcher", "MaxConcurrency", "1");
        var options = new RequestBatchOptions<int> { MaxConcurrency = 1 };
        options.BindReloadableOptions(configuration.Root.GetSection("batcher"));
        var metadata = new RequestBatcherMetadata<int>();
        var reloadableOptions = new Mock<IOptionsMonitor<RequestBatchReloadableOptions>>(MockBehavior.Strict);
        reloadableOptions
            .Setup(monitor => monitor.Get(metadata.BatcherId))
            .Returns(new RequestBatchReloadableOptions { MaxConcurrency = 1 });
        reloadableOptions
            .Setup(monitor => monitor.OnChange(It.IsAny<Action<RequestBatchReloadableOptions, string?>>()))
            .Returns((IDisposable?)null);
        using var limiter = new ReloadableDispatchConcurrencyLimiter<int>(
            options,
            metadata,
            reloadableOptions.Object,
            NullLogger<ReloadableDispatchConcurrencyLimiter<int>>.Instance);
        using var canceledWaitCancellation = new CancellationTokenSource();
        using var laterWaitCancellation = new CancellationTokenSource();

        await limiter.AcquireForDispatchAsync(CancellationToken.None);

        var canceledWait = limiter.WaitToPullAsync(canceledWaitCancellation.Token).AsTask();
        await ObservePendingWaitAsync(limiter).WaitAsync(TimeSpan.FromSeconds(5));
        canceledWaitCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);

        var laterWait = limiter.WaitToPullAsync(laterWaitCancellation.Token).AsTask();
        await ObservePendingWaitAsync(limiter).WaitAsync(TimeSpan.FromSeconds(5));
        limiter.Release();
        await laterWait.WaitAsync(TimeSpan.FromSeconds(5));

        await limiter.AcquireForDispatchAsync(CancellationToken.None);
        limiter.Release();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_LimitShrinksDuringPendingPull_HoldsUntilEligibleOrCanceled(bool cancelCaller)
    {
        var firstRelease = NewSignal();
        var pullStarted = NewSignal();
        var supplySnapshot = NewSignal();
        var secondStarted = NewSignal();
        var finishes = new int[2];
        using var caller = new CancellationTokenSource();
        var first = new PendingBatchRequest<int>(0, default, _ => Interlocked.Increment(ref finishes[0]));
        var second = new PendingBatchRequest<int>(1, caller.Token, _ => Interlocked.Increment(ref finishes[1]));
        using var stopping = new CancellationTokenSource();
        var consumer = new Mock<IBufferPullConsumer<PendingBatchRequest<int>>>(MockBehavior.Strict);
        consumer.Setup(subject => subject.ConsumeAsync(It.IsAny<CancellationToken>())).Returns(Read);
        await using var metrics = new RequestBatcherMetrics([new(1)]);
        using var configuration = new TestConfiguration();
        var batcherOptions = new RequestBatchOptions<int> { MaxConcurrency = 2 };
        batcherOptions.BindReloadableOptions(configuration.Root.GetSection("batcher"));
        var metadata = new RequestBatcherMetadata<int>();
        var reloadableOptions = new Mock<IOptionsMonitor<RequestBatchReloadableOptions>>(MockBehavior.Strict);
        var currentOptions = new RequestBatchReloadableOptions { MaxConcurrency = 2 };
        Action<RequestBatchReloadableOptions, string?>? onChange = null;
        reloadableOptions
            .Setup(monitor => monitor.Get(metadata.BatcherId))
            .Returns(() => currentOptions);
        reloadableOptions
            .Setup(monitor => monitor.OnChange(It.IsAny<Action<RequestBatchReloadableOptions, string?>>()))
            .Callback<Action<RequestBatchReloadableOptions, string?>>(listener => onChange = listener)
            .Returns((IDisposable?)null);
        using var limiter = new ReloadableDispatchConcurrencyLimiter<int>(
            batcherOptions,
            metadata,
            reloadableOptions.Object,
            NullLogger<ReloadableDispatchConcurrencyLimiter<int>>.Instance);
        await using var loop = new BatchDispatchLoop<int>(async (items, _) =>
        {
            if (Assert.Single(items) == 0)
            {
                await firstRelease.Task;
            }
            else
            {
                secondStarted.TrySetResult();
            }
        }, limiter, NullLogger.Instance, new RequestBatcherMetadata("Int32"), metrics);

        var running = loop.RunAsync(consumer.Object, stopping.Token);
        try
        {
            await pullStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            currentOptions = new RequestBatchReloadableOptions { MaxConcurrency = 1 };
            onChange!(currentOptions, metadata.BatcherId);
            supplySnapshot.SetResult();
            await ObservePendingWaitAsync(loop).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(secondStarted.Task.IsCompleted);
            Assert.False(first.Completion.IsCompleted);
            if (cancelCaller)
            {
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Completion);
            }

            firstRelease.SetResult();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(!cancelCaller, secondStarted.Task.IsCompleted);
            if (!cancelCaller)
            {
                await second.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.Equal(new[] { 1, 1 }, finishes);
        }
        finally
        {
            supplySnapshot.TrySetResult();
            firstRelease.TrySetResult();
            stopping.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }

        async IAsyncEnumerable<IReadOnlyList<PendingBatchRequest<int>>> Read(
            [EnumeratorCancellation] CancellationToken token)
        {
            yield return [first];
            pullStarted.TrySetResult();
            await supplySnapshot.Task.WaitAsync(token);
            yield return [second];
        }
    }

    [Fact]
    public async Task DisposeAsync_WithAcceptedRequestWaitingForSlot_DrainsEachRequestOnce()
    {
        using var configuration = new TestConfiguration("batcher", "MaxConcurrency", "1");
        var probe = new HandlerProbe();
        var provider = CreateProvider(configuration, probe, 1);
        Task? disposal = null;
        try
        {
            var coordinator = provider.GetRequiredService<RequestBatchCoordinator<int>>();
            var batcher = provider.GetRequiredService<IRequestBatcher<int>>();
            var limiter = GetLimiter(coordinator);
            var first = batcher.ExecuteAsync(1);
            await probe.Started[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = batcher.ExecuteAsync(2);
            disposal = coordinator.DisposeAsync().AsTask();

            Assert.False(disposal.IsCompleted);
            configuration.Set("batcher:MaxConcurrency", "8");
            AssertLimiter(limiter, target: 1, active: 1);
            Assert.False(probe.Started[2].Task.IsCompleted);

            probe.Release(1);
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            await probe.Started[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, probe.Active);
            probe.Release(2);
            await Task.WhenAll(first, second, disposal).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { 1, 2 }, probe.Handled.Order());
            Assert.All(probe.Handled.GroupBy(static request => request), group => Assert.Single(group));
        }
        finally
        {
            probe.ReleaseAll();
            if (disposal is not null)
            {
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            }

            await provider.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ResponseBatchAfterReload_PreservesOrderAndHandlesEachRequestOnce(bool named)
    {
        using var configuration = new TestConfiguration("response", "MaxConcurrency", "1");
        var probe = new ResponseProbe();
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        Action<RequestBatchOptions<int>> configure = options =>
        {
            options.BatchSize = 1;
            options.MaxConcurrency = 1;
            options.BindReloadableOptions(configuration.Root.GetSection("response"));
        };
        const string name = "response";
        if (named)
        {
            services.AddRequestBatcher<int, int, ResponseHandler>(name, ServiceLifetime.Singleton, configure);
        }
        else
        {
            services.AddRequestBatcher<int, int, ResponseHandler>(ServiceLifetime.Singleton, configure);
        }

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var batcher = named
            ? provider.GetRequiredKeyedService<IRequestBatcher<int, int>>(name)
            : provider.GetRequiredService<IRequestBatcher<int, int>>();
        var coordinator = GetCoordinatorFromBatcher(batcher);

        configuration.Set("response:MaxConcurrency", "3");
        AssertLimiter(GetLimiter(coordinator), target: 3, active: 0);
        var responses = await batcher.ExecuteAsync([3, 1, 2]).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { 30, 10, 20 }, responses);
        Assert.Equal(new[] { 1, 2, 3 }, probe.Handled.Order());
        Assert.All(probe.Handled.GroupBy(static request => request), group => Assert.Single(group));
    }

    [Fact]
    public async Task AddDelegateRequestBatcher_ReloadedResponseOptions_UpdatesRunningDefaultBatcher()
    {
        using var configuration = new TestConfiguration("delegate", "MaxConcurrency", "2");
        var services = new ServiceCollection();
        services.AddDelegateRequestBatcher<int, int>(options =>
        {
            options.BatchSize = 1;
            options.MaxConcurrency = 2;
            options.BindReloadableOptions(configuration.Root.GetSection("delegate"));
        });
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var batcher = provider.GetRequiredService<IRequestBatcher<int, int>>();
        var coordinator = GetCoordinatorFromBatcher(batcher);
        var limiter = GetLimiter(coordinator);

        configuration.Set("delegate:MaxConcurrency", "4");
        AssertLimiter(limiter, target: 4, active: 0);

        var responses = await batcher.ExecuteAsync(
                [3, 1, 2],
                static (IReadOnlyList<RequestBatchEntry<int, int>> entries) =>
                    entries.SetResponses(static request => request * 10))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { 30, 10, 20 }, responses);
    }

    [Fact]
    public async Task ExecuteAsync_MixedResponseSubmissionsDuringRepeatedReloads_PreservesEveryResultOnce()
    {
        using var configuration = new TestConfiguration("response", "MaxConcurrency", "2");
        var probe = new ResponseStressProbe();
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddRequestBatcher<int, int, ResponseStressHandler>(ServiceLifetime.Singleton, options =>
        {
            options.BatchSize = 1;
            options.MaxConcurrency = 2;
            options.BindReloadableOptions(configuration.Root.GetSection("response"));
        });
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var batcher = provider.GetRequiredService<IRequestBatcher<int, int>>();
        var singleRequests = Enumerable.Range(100, 16).ToArray();
        var explicitRequests = Enumerable.Range(200, 8)
            .Select(index => new[] { index * 10 + 3, index * 10 + 1, index * 10 + 2 })
            .ToArray();
        var singleSubmissions = singleRequests.Select(request => batcher.ExecuteAsync(request)).ToArray();
        var explicitSubmissions = explicitRequests.Select(requests => batcher.ExecuteAsync(requests)).ToArray();

        try
        {
            await probe.TwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var update = 0; update < 8; update++)
            {
                configuration.Set("response:MaxConcurrency", update % 2 == 0 ? "8" : "2");
                await Task.Yield();
            }

            configuration.Set("response:MaxConcurrency", "8");
            await probe.EightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            probe.ReleaseAll();
        }

        await Task.WhenAll(
                singleSubmissions.Cast<Task>().Concat(explicitSubmissions))
            .WaitAsync(TimeSpan.FromSeconds(5));

        for (var index = 0; index < singleRequests.Length; index++)
        {
            Assert.Equal(singleRequests[index] * 10, await singleSubmissions[index]);
        }

        for (var index = 0; index < explicitRequests.Length; index++)
        {
            Assert.Equal(
                explicitRequests[index].Select(static request => request * 10),
                await explicitSubmissions[index]);
        }

        var expectedRequests = singleRequests.Concat(explicitRequests.SelectMany(static requests => requests)).Order();
        Assert.Equal(expectedRequests, probe.Handled.Order());
        Assert.All(probe.Handled.GroupBy(static request => request), group => Assert.Single(group));
    }

    private static ServiceProvider CreateProvider(
        TestConfiguration configuration,
        HandlerProbe probe,
        int registeredConcurrency)
    {
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddRequestBatcher<int, ControlledHandler>(ServiceLifetime.Singleton, options =>
        {
            options.BatchSize = 1;
            options.MaxConcurrency = registeredConcurrency;
            options.BindReloadableOptions(configuration.Root.GetSection("batcher"));
        });
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static object GetLimiter(object coordinator)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var loop = coordinator.GetType().GetField("_batchDispatchLoop", flags)!.GetValue(coordinator)!;
        return loop.GetType().GetField("_concurrencyLimiter", flags)!.GetValue(loop)!;
    }

    private static object GetCoordinatorFromBatcher(object batcher)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var fields = batcher.GetType().GetFields(flags);
        foreach (var field in fields)
        {
            if (field.FieldType.Name.StartsWith("RequestBatchCoordinator`1", StringComparison.Ordinal))
            {
                return field.GetValue(batcher)!;
            }
        }

        foreach (var field in fields)
        {
            if (field.FieldType.Name.StartsWith("ResponseRequestBatcher`2", StringComparison.Ordinal))
            {
                var responseBatcher = field.GetValue(batcher)!;
                var coordinatorField = responseBatcher.GetType().GetFields(flags)
                    .Single(candidate => candidate.FieldType.Name.StartsWith(
                        "RequestBatchCoordinator`1", StringComparison.Ordinal));
                return coordinatorField.GetValue(responseBatcher)!;
            }
        }

        throw new InvalidOperationException($"No response coordinator field exists on '{batcher.GetType()}'.");
    }

    private static void AssertLimiter(object limiter, int target, int active)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var lockObject = limiter.GetType().GetField("_gate", flags)!.GetValue(limiter)!;
        lock (lockObject)
        {
            Assert.Equal(target, (int)limiter.GetType().GetField("_target", flags)!.GetValue(limiter)!);
            Assert.Equal(active, (int)limiter.GetType().GetField("_active", flags)!.GetValue(limiter)!);
        }
    }

    private static async Task ObservePendingWaitAsync(BatchDispatchLoop<int> loop)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var limiter = typeof(BatchDispatchLoop<int>).GetField("_concurrencyLimiter", flags)!.GetValue(loop)!;
        await ObservePendingWaitAsync(limiter);
    }

    private static async Task ObservePendingWaitAsync(object limiter)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var lockObject = limiter.GetType().GetField("_gate", flags)!.GetValue(limiter)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            lock (lockObject)
            {
                if ((bool)limiter.GetType().GetField("_hasWaiter", flags)!.GetValue(limiter)!)
                {
                    return;
                }
            }

            timeout.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class HandlerProbe
    {
        private int _active;
        private int _maximumActive;

        public ConcurrentQueue<int> Handled { get; } = new();

        public TaskCompletionSource[] Started { get; } = Enumerable.Range(0, 16)
            .Select(static _ => NewSignal())
            .ToArray();

        public TaskCompletionSource[] Releases { get; } = Enumerable.Range(0, 16)
            .Select(static _ => NewSignal())
            .ToArray();

        public int Active => Volatile.Read(ref _active);

        public int MaximumActive => Volatile.Read(ref _maximumActive);

        public void Release(int request) => Releases[request].TrySetResult();

        public void ReleaseAll()
        {
            foreach (var release in Releases)
            {
                release.TrySetResult();
            }
        }

        public async ValueTask HandleAsync(IReadOnlyList<int> requests)
        {
            var request = Assert.Single(requests);
            Handled.Enqueue(request);
            var active = Interlocked.Increment(ref _active);
            UpdateMaximum(ref _maximumActive, active);
            Started[request].TrySetResult();
            try
            {
                await Releases[request].Task;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public async Task WaitForStartedAsync(int request, int expectedCount)
        {
            for (var item = 0; item < expectedCount; item++)
            {
                await Started[item].Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            await Started[request].Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class ControlledHandler(HandlerProbe probe) : IRequestBatchHandler<int>
    {
        public ValueTask HandleAsync(IReadOnlyList<int> requests, CancellationToken cancellationToken = default) =>
            probe.HandleAsync(requests);
    }

    private sealed class ResponseProbe
    {
        public ConcurrentQueue<int> Handled { get; } = new();
    }

    private sealed class ResponseHandler(ResponseProbe probe) : IRequestBatchHandler<int, int>
    {
        public ValueTask HandleAsync(
            IReadOnlyList<RequestBatchEntry<int, int>> entries,
            CancellationToken cancellationToken = default)
        {
            foreach (var entry in entries)
            {
                probe.Handled.Enqueue(entry.Request);
                entry.SetResponse(entry.Request * 10);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ResponseStressProbe
    {
        private int _started;

        public TaskCompletionSource TwoStarted { get; } = NewSignal();

        public TaskCompletionSource EightStarted { get; } = NewSignal();

        public TaskCompletionSource Release { get; } = NewSignal();

        public ConcurrentQueue<int> Handled { get; } = new();

        public async ValueTask HandleAsync(IReadOnlyList<RequestBatchEntry<int, int>> entries)
        {
            var count = Interlocked.Increment(ref _started);
            if (count >= 2)
            {
                TwoStarted.TrySetResult();
            }

            if (count >= 8)
            {
                EightStarted.TrySetResult();
            }

            await Release.Task;
            foreach (var entry in entries)
            {
                Handled.Enqueue(entry.Request);
                entry.SetResponse(entry.Request * 10);
            }
        }

        public void ReleaseAll() => Release.TrySetResult();
    }

    private sealed class ResponseStressHandler(ResponseStressProbe probe) : IRequestBatchHandler<int, int>
    {
        public ValueTask HandleAsync(
            IReadOnlyList<RequestBatchEntry<int, int>> entries,
            CancellationToken cancellationToken = default) =>
            probe.HandleAsync(entries);
    }

    private sealed class TestConfiguration : IDisposable
    {
        private readonly ReloadableConfigurationProvider _provider = new();

        public TestConfiguration(params (string Section, string Key, string Value)[] values)
        {
            Root = new ConfigurationRoot([_provider]);
            foreach (var (section, key, value) in values)
            {
                _provider.SetValue($"{section}:{key}", value, reload: false);
            }
        }

        public TestConfiguration(string section, string key, string value)
            : this((section, key, value))
        {
        }

        public ConfigurationRoot Root { get; }

        public void Set(string key, string? value) => _provider.SetValue(key, value, reload: true);

        public void Remove(string key) => _provider.RemoveValue(key);

        public void Dispose() => Root.Dispose();
    }

    private sealed class ReloadableConfigurationProvider : ConfigurationProvider
    {
        public void SetValue(string key, string? value, bool reload)
        {
            if (value is null)
            {
                Data.Remove(key);
            }
            else
            {
                Data[key] = value;
            }

            if (reload)
            {
                OnReload();
            }
        }

        public void RemoveValue(string key) => SetValue(key, null, reload: true);
    }

    private static void UpdateMaximum(ref int maximum, int candidate)
    {
        var current = Volatile.Read(ref maximum);
        while (candidate > current)
        {
            var previous = Interlocked.CompareExchange(ref maximum, candidate, current);
            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }
}
