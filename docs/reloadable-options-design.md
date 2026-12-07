# Reloadable batcher options

## Contract

Each default or named batcher may bind a reloadable configuration section with
`RequestBatchOptions<TRequest>.BindReloadableOptions`. The section currently supports only `MaxConcurrency`.
The registration-time value remains mandatory, is validated independently, and supplies the initial and fallback value.
An absent `MaxConcurrency` key in the effective configuration restores that value. A positive integer overrides it.
The binder ignores other keys and their children. An invalid, empty, or nested `MaxConcurrency` value leaves the
last applied limit in place.
An invalid initial candidate uses the registration value. An update is applied only to the batcher whose registration
bound the section. One configuration source can intentionally be shared among batchers.

The application must provide a configuration provider that emits reload notifications and is responsible for choosing
which process receives the change. Log the batcher identity and old and new limits after adoption, and log rejected
values without changing the effective limit. Notifications may coalesce to the latest configuration. An application
can restore its previous limit by publishing it, or by removing the override when all configuration layers then
resolve the key as absent. The existing request and response submission contracts are unchanged.

## Internal flow

Registration validates the callback settings once and records the startup values and configuration section on the batcher. Response
and delegate registration propagate the section to the coordinator for the original logical registration.
Every batcher has a unique internal `BatcherId`, which also identifies its named
`RequestBatchReloadableOptions`. A fresh snapshot is initialized with the validated registration limit and then
bound to the section. The binding path records invalid candidates without throwing through a shared
`IOptionsMonitor` change notification. DI registers one internal `IDispatchConcurrencyLimiter<TRequest>` per
batcher, with its startup dependencies registered under the same DI key. Registration selects `DispatchConcurrencyLimiter<TRequest>` for a fixed
limit and `ReloadableDispatchConcurrencyLimiter<TRequest>` when a reloadable section is bound. The reloadable
limiter receives the startup options, batcher metadata, and options monitor through constructor injection. It subscribes
to the monitor and reads the latest snapshot for its batcher ID after subscribing. The coordinator
freezes updates through the limiter when it stops admission. An invalid update leaves the current limit unchanged.
The registration snapshot is still used for startup-only options such as BatchSize and queue topology.

The dispatch loop uses the limiter selected at registration. With a fixed limit, the limiter
reserves a semaphore permit before each pull and returns it if the pull ends without starting a batch.
With reload enabled, the limiter owns the effective limit, active claims,
a reusable wakeup backed by `ManualResetValueTaskSourceCore<bool>` for the single dispatch reader, and a
separate one-time drain signal. The reader checks capacity and arms the wakeup under the same lock used by
release and reload. Cancellation wakes the reader to recheck its token. Each wait consumes its result and
removes its cancellation registration before the reader resets the source for the next wait.

The limiter starts at the validated registration limit and applies only valid snapshots. When no capacity is available, the reader
waits before pulling. After a pull, the reader atomically checks and claims capacity again. A limit decrease during a pending pull can therefore
temporarily leave one already pulled and auto-committed snapshot waiting for a claim. Canceled entries remain
cancelable until the existing per-entry dispatch transition.

Increasing the limit wakes the reader so queued requests can form additional batches without waiting for running
Handlers to complete. Decreasing it permits already claimed executions to finish; no new execution starts while the
number of claims is at least the new limit. Handler completion, failure, and cancellation return each claim once.
On disposal, the coordinator rejects new submissions and freezes the last applied limit, drains accepted work, stops
the pull loop, and waits for all execution bookkeeping to finish. The DI container then disposes the limiter and its
semaphore or options subscription with the rest of the registered batcher. Dispatch failures continue to fail queued requests and
unblock capacity waiters through the existing supervision path.

The fixed-configuration path retains its existing execution semaphore when reload is not enabled. BatchSize remains
the maximum items requested per BufferQueue pull and is fixed for the lifetime of the consumer. The business Handler
may apply a separate downstream sub-batch limit. RequestBatcher remains in-process and does not recover pending
requests after a process failure.

## Compatibility and verification

The API supports .NET 8 and .NET 10. Configuration binding introduces the Microsoft configuration options
dependency. Registration no longer configures public `IOptions<RequestBatchOptions<TRequest>>` instances.
Caller cancellation, result ordering, queue capacity and handler lifetime semantics
remain applicable. Test default, named, response, and delegate registrations with independently reloadable sections.
Use controlled Handlers and a controlled pull to verify growth with backlog, shrink with active work, a pending pull,
invalid changes, removal and recovery, simultaneous updates and shutdown, ordered responses, exactly-once handling,
and draining. Run the response stress suite and compare fixed configurations on the same runtime, including a
reloadable registration with a constant value. Exercise a single running instance with continuous paced and burst
submissions using the mock-configuration workload and record actual batch sizes, wait, downstream calls, and peaks.
