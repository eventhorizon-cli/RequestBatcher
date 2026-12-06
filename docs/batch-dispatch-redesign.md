# Parallel Batch Dispatch Redesign

**English** | [简体中文](batch-dispatch-redesign.zh-CN.md)

## Scope

This document defines the current queue topology, dispatch flow, lifecycle, and
validation contract. Queue partitioning supports batching and key affinity;
handler concurrency is controlled independently by a global execution window.

## Goals

- Bound handler-batch concurrency by `MaxConcurrency` without creating the
  same number of BufferQueue partitions.
- Begin a pull only when a handler execution slot is available. A concurrent limit decrease can leave one pulled
  snapshot waiting for a slot.
- Do not add an application-owned handoff queue between BufferQueue and handler
  execution.
- Permit work from any readable partition to use any free execution slot.
- Keep accepted request completion, caller-cancellation, failure, and shutdown
  semantics exact.
- Treat `MaxPendingRequests` as queue-resident capacity, rather than a combined
  count of queued and executing requests.

## Ordering and Queue Progress

RequestBatcher does not promise request ordering. This includes
`MaxConcurrency = 1`: concurrent callers have no stable append order, and a
partition key is a routing hint only. `UsePartitionKey` continues to select a
deterministic BufferQueue partition for equal keys, but it does not guarantee
serial handler execution or per-key ordering.

The queue uses BufferQueue auto-commit. Once a batch has been pulled, it is no
longer queue-resident and cannot be replayed by the queue. RequestBatcher still
finishes every accepted request exactly once from the handler result, caller
cancellation before dispatch, or an infrastructure failure.

## Topology

Within a BufferQueue consumer group, each partition belongs to one consumer, which owns pulling and consumption
progress. RequestBatcher keeps that ownership model and uses one pull consumer for all its partitions. A separate
execution window limits concurrent Handler batches through `MaxConcurrency`, so one partition can supply several
concurrent batches. This builds in-process request batching on BufferQueue's partition ownership model while managing
Handler execution independently.

![Partition ownership and Handler concurrency](diagrams/partition-handler-decoupling.svg)

Solid arrows show request flow; dashed arrows show execution-slot control. `P` is the queue partition count and
`H = MaxConcurrency` is the maximum number of active Handler batches. The diagram shows fixed concurrency, where the
loop acquires a slot before pulling. Each completed batch returns its slot independently. It omits cancellation and
shutdown paths.

At service registration, RequestBatcher resolves a fixed partition count:

```text
effectivePartitionCount = PartitionKey is configured
    ? PartitionKey.PartitionCount
    : 1
```

`UsePartitionKey(selector, partitionCount)` requires `partitionCount` to be at
least one. A count of one disables keyed routing, clears any previously configured
partition key, and uses the same single queue partition as the default configuration.
The selector must still be non-null, but it is not invoked in this mode. Counts below
one throw `ArgumentOutOfRangeException` for both numeric and string selectors.
Options cloning and request/response projection preserve this unpartitioned mode.
Public signatures and routing for counts greater than one remain unchanged.
Tests cover both selector overloads, invalid counts, resetting an existing key,
and single and explicit batch submissions without selector invocation.

The count is fixed for the coordinator lifetime; changing configuration at runtime does not reshape a live BufferQueue topic. A keyed
partition count is independent of `MaxConcurrency` and process-visible CPU
count so I/O-bound services can choose enough key-local queues for their
workload.

BufferQueue has `effectivePartitionCount` memory partitions. RequestBatcher
creates one pull consumer through `CreatePullConsumer` for the group, allowing that consumer to own all
partitions. BufferQueue chooses the readable partition for each pull, which
lets one global execution window balance work across partitions instead of
reserving one handler task per partition.

```text
producers -> BufferQueue P partitions -> BatchDispatchLoop -> H handler batches
                                         (only pulls with a free slot)

P = effectivePartitionCount
H = MaxConcurrency
```

Without a partition key, single requests and explicit submissions use one queue
partition so adjacent queued items are not split solely for round-robin routing.
That partition can supply multiple concurrently executing handler batches. After a decrease in `MaxConcurrency`,
already claimed batches finish and new batches wait until the active count falls below the new limit.
There is no collection window or requirement to fill a batch.
With a numeric or string partition key, equal keys route consistently through
the configured partition topology; separate batches for a key may execute
concurrently. A partition count greater than one is only available together
with a key selector. Without a key selector, all requests use one partition.
Both request-only and request/response registration use the same policy.

The selected keyed partition count changes batch composition and locality. It
does not promise higher throughput, ordering, or one invocation per explicit
submission. Public capacity limits, cancellation boundaries, and lifecycle
behavior remain unchanged.

`BatchSize` remains the BufferQueue pull batch size and the maximum number of
items passed to one handler invocation. It is not multiplied by `H`.

Even with one partition, an explicit submission can span multiple Handler batches: pulls take at most `BatchSize`
currently queued requests and do not preserve caller grouping boundaries. Single-partition routing therefore does
not guarantee one Handler call or one reverse trace link per explicit submission.

## Queue Dependency Contract

The pipeline uses BufferQueue 2.2.0 with its memory storage. The single pull
consumer scans assigned partitions in a ring and resumes after the partition
that supplied the last batch. Notifications wake the consumer without giving
the notifying partition priority. This balances pull opportunities between
readable partitions; it does not guarantee equal processing time, per-key
fairness, or handler execution order.

String partition keys are routed using XXH3-64 over the complete UTF-16 key on
the supported little-endian .NET targets. BufferQueue supplies this through its
transitive System.IO.Hashing 10.0.9 dependency. Equal keys retain partition
affinity; shared prefixes do not force otherwise different keys together.
Numeric keys retain their existing mapping within the selected topology.
Exact partition assignments are internal and are not stable across dependency
versions. Handler batch composition and batch-level deduplication opportunities
may therefore change when the dependency changes.

No public API or target framework changes are required. RequestBatcher uses no
persistent queue storage: pending requests cannot be recovered after process
failure, and there are no stored partition assignments to migrate. Cancellation,
capacity, exception fan-out, and shutdown retain the lifecycle contract below.

Dependency integration tests must verify balanced pulls across sparsely readable
partitions in both commit modes and full-string routing through RequestBatcher's
key adapter for single-item and explicit batch production. Existing coordinator
tests continue to verify that equal-key batches can execute concurrently. The
complete unit-test project, Release solution build, formatting verification, and
package creation validate the dependency upgrade.

The pull API returns `IReadOnlyList<T>` batches with a count and indexed access.
Returned batches remain valid after later pulls and commits, so dispatch passes
them directly to request selection without enumerating or materializing another
collection. RequestBatcher's public handler signatures remain unchanged, and
handler-facing request arrays remain independent of pending-request state.
Tests cover batch lifetime across overlapping executions, cancellation filtering,
consumer failures, capacity handoff, routing, and shutdown on both target frameworks.

## BatchDispatchLoop

`BatchDispatchLoop` is the queue-facing scheduling loop. With fixed concurrency, a semaphore with `H`
permits both bounds execution and accounts for batches that have not finished cleanup.

1. Wait for one execution permit.
2. Advance the BufferQueue async enumerator once. The consumer has
   `AutoCommit = true`, so this succeeds only after queue progress has advanced.
3. Hand BufferQueue's `IReadOnlyList` snapshot directly to an execution task.
4. Invoke the handler-batch async method on the dispatch call path. Return to
   step 1 when it completes or reaches its first incomplete asynchronous wait.
5. The execution task completes each request from the handler outcome and
   releases its permit in `finally`, after completion and failure handling.

For reloadable concurrency, the loop checks capacity before advancing the enumerator and acquires a slot after the
pull. A decrease during the pull can leave one auto-committed snapshot waiting for a slot. The dispatch concurrency limiter owns
the options subscription, current limit, active slots and wakeup. See the [reloadable options design](reloadable-options-design.md).

When `RequestBatchConsumer.ExecuteAsync` returns a synchronously completed
`ValueTask`, the dispatch loop completes the execution inline and releases the
permit without creating an additional async `Task` wrapper. An incomplete
`ValueTask` uses the asynchronous completion path. Both paths keep the same
exactly-once request completion, failure propagation, and
permit-release behavior.

There is no `Task.WhenAll` in the normal dispatch path and no per-superbatch
barrier. A handler suspended on an incomplete asynchronous wait holds only its
own execution permit; batches already running in other slots complete normally.
Synchronous work before that suspension, including handler construction and
scope resolution, delays the next pull even if other execution slots are free.
The dispatch loop does not offload each handler to the ThreadPool.

After stopping admission and waiting for accepted requests to finish, the
coordinator cancels and awaits `RunAsync` before disposing the dispatch loop.
`BatchDispatchLoop.DisposeAsync` in the fixed path then acquires all `H` permits without a
cancellation token and disposes the semaphore and failure cancellation source.
No new batch can acquire a permit once the loop has exited, so obtaining every
permit proves that all started executions have finished using those resources.
Disposal retains the permits until the semaphore is disposed. The coordinator's
public disposal operation already serializes concurrent and repeated calls and
disposes its dispatcher exactly once. The internal dispatcher therefore needs
no disposal lock or cached disposal task. The reloadable gate instead waits for its active slot count to reach zero
after the loop exits.

The linked dispatch token is created once per `RunAsync`, combining the owner's
stop token with infrastructure-failure cancellation. It wakes a loop waiting
for a permit or queue data. Cancellation is a notification, not an execution
join: a batch may still be completing requests or reporting failure after the
loop exits. Handler exceptions are delivered to their requests and do not stop
dispatch; an unexpected execution failure records the original exception and
cancels the loop. Handler invocations retain the owner's token, so an unrelated
infrastructure failure does not cancel already-dispatched handlers.

`RequestBatchConsumer` reads the queue's immutable pending-item snapshot by index,
without allocating an interface enumerator, and reuses it when all requests
enter processing. On the first skipped request, it creates a
filtered list containing the requests already started, then appends any later
requests that enter processing. The returned collection contains only active
requests, and its `Count` always represents the number to process; callers do
not maintain a separate valid length. Batches without skipped items do not
allocate a second pending-item collection, and fully canceled batches do not
invoke the handler. Handler-facing request arrays remain independently
allocated; no buffers, tasks, or request objects are pooled. Request selection
and handler-input construction use synchronous helpers, leaving the execution
method responsible for invoking the handler and propagating its outcome. Public APIs,
cancellation boundaries, failure fan-out, and shutdown behavior are unchanged.
Tests cover skipped items at the start, middle, and end, overlapping batches
with different outcomes, exactly-once finish callbacks, and handler inputs
retained across subsequent dispatches. The delayed-downstream benchmark checks
allocation and timing under both sustained single/batch submissions and bursts.

The coordinator keeps accepted requests in a concurrent pending registry so
terminal request completion does not take the lifecycle lock.
Admission and stop transitions still use the lifecycle lock. A finished item
is removed from the registry and decrements the pending count atomically.
The pending-request drain signal uses one completion source for the coordinator's
entire lifetime and is signaled only after admission stops and the pending count reaches zero.
Disposal publishes the stopping state with an interlocked exchange before
checking the count; a last-item callback checks
it again after observing the stopped admission state. This recheck prevents a
delayed callback from an earlier idle interval from signaling while newer
accepted requests remain. Idle-to-active transitions allocate no drain source.
Consumer-failure snapshots may
observe requests that finish concurrently, and each request's terminal state
still prevents duplicate completion or capacity release.

Each coordinator creates one bound `OnRequestFinished` delegate before consumer
startup and keeps it in a readonly field. Single and explicit-group admission
pass that same delegate to every pending item. The callback remains specific to
its owning coordinator; it removes only that coordinator's pending state and
signals its drain source. Pending items retain their exactly-once finish guard,
so sharing the delegate does not share item state or change cancellation,
capacity release, partition routing, or handler ordering. Public APIs and
lifetime contracts are unchanged, and no task or pending object is pooled.

Each pending item retains its request, completion, finish callback, and
cancellation registration, but does not retain a second copy of the caller's
`CancellationToken`. The registration uses
`CancellationToken.UnsafeRegister(Action<object?, CancellationToken>, object?)`,
so the cancellation callback receives the original token supplied by the caller.
This also covers the synchronous callback made while registering an already-
canceled token. Cancellation still changes only queued items; after
`TryStartProcessing` succeeds, the handler's terminal result remains authoritative.
The existing state transitions, exactly-once completion, and capacity release
contracts are unchanged.

Direct pending-item tests cover synchronous registration of an already-canceled
token, queued cancellation with one finish notification, and cancellation after
dispatch with both successful and failed handler outcomes.

Validation uses the existing success, failure, cancellation, consumer-failure,
and concurrent disposal regressions. Identical before/after public-pipeline
benchmarks cover singles, explicit groups of different sizes, mixed submissions,
and partition routing; allocation and timing benefits are assessed separately.

Each explicit submission owns a `BatchSubmissionCompletion` that derives from
`TaskCompletionSource` and implements the request-completion contract. Its task
uses `RunContinuationsAsynchronously`; all pending items in the submitted group
share it. The object tracks remaining items, caller cancellation, and distinct
exception references. The final item publishes failure before cancellation
before success. It never publishes while other items remain outstanding. This
avoids a separate TCS wrapper allocation per group without changing public APIs,
per-item routing, terminal guards, capacity handling, or response collection.
There is no task pooling. Existing completion, partial-cancellation, producer
failure, and lifecycle regressions apply to both supported target frameworks.
Primitive allocation measurements attribute the fixed per-group saving, while
identical public-pipeline benchmarks compare small/large groups, success,
failure, partial cancellation, capacity waits, and mixed single/group workloads.

Error accounting records the first exception reference atomically. Repeated
reports of that same object require neither a lock nor a set lookup. Only a
different exception creates a reference-equality set; concurrent writers publish
one shared set and lock it while adding distinct failures. The set itself is
the lock, so successful groups and groups with one distinct failure do not
allocate a separate synchronization object. Exceptions are never compared using
user-defined equality. This changes no public contract or per-item state:
every item still performs its terminal transition, remaining-count decrement,
and capacity release exactly once. The last decrement observes all preceding
error writes before publishing the complete set of original failures.

Deterministic tests cover repeated failures, equal-valued but distinct exception
objects, concurrent first-error publication and set creation, mixed cancellation
and failure, and a final held item that prevents early publication. Identical
before/after benchmarks isolate repeated and distinct error accounting and
exercise the public success, failure, partial-cancellation, capacity-waiting,
and mixed-submission paths for small and large groups. Timing and allocation
results must both be reported; primitive wins alone do not establish an
end-to-end throughput gain.

With all handler slots occupied, the loop waits before requesting another batch. The bounded
BufferQueue then holds up to `MaxPendingRequests` queued requests and applies
the configured wait/fail admission behavior directly. A pull already in progress when the limit decreases can return
one snapshot that waits outside the queue.

## Background Execution Context

The dispatch loop and its coordinator-owned monitoring method start on the ThreadPool without capturing
the execution context of the caller that constructs the coordinator. Startup
suppresses execution-context flow only while scheduling each background task,
restores the caller's original flow state synchronously, and supports callers
that have already suppressed flow. The task boundary isolates even the
synchronous prefix of consumer enumeration and monitoring. Normal context flow
inside background tasks remains enabled, including across handler awaits.

The coordinator monitors its single dispatch task directly. It waits for completion without propagating the task's
exception from the monitoring method, then handles any exit that occurs before cancellation is requested as a failure.
Faulted tasks retain their original base exception; unexpected successful or canceled completion receives an
infrastructure-failure exception. No collection of consumer tasks or separate monitor object is needed. Shutdown awaits
the monitoring task before inspecting the recorded failure and releasing resources. Unexpected cancellation reports
the same infrastructure failure to queued submissions and disposal, rather than a separate canceled-task exception.
Public APIs and routing remain unchanged; regressions
cover synchronous/deferred faults, unexpected success/cancellation, normal shutdown and caller-context isolation.

Consequently, handlers and consumer-failure supervision do not inherit the
initializing HTTP request's `Activity.Current`, logging scopes, or other
`AsyncLocal` state. Submissions do not transfer the submitting caller's ambient
context either. Callers retain their own context after resolution and after
awaiting completion. Application data such as tenant identifiers must travel
explicitly in requests. Singleton services remain subject to normal DI creation
semantics and must not capture request-specific state in their constructors.

This adds one scheduling boundary per long-lived task, not per batch. Batch
dispatch, handler scope ownership, admission, cancellation, and draining retain
their existing contracts. Public APIs and target frameworks are unchanged. The
optional tracing contract is defined in [Observability](observability-design.md):
each dispatched batch may create an independent `RequestBatcher.Handle`
Consumer span with links to the submission spans that contributed requests.

Deterministic regressions cover initialization under an Activity and AsyncLocal,
later submissions under another Activity and without one, preservation of caller
context, handler-owned context across awaits, already-suppressed startup, and
consumer-failure monitoring after both immediate and deferred failures. Existing
lifecycle tests cover disposal before background startup and subsequent drain.

## Lifecycle and Errors

- A request cancelled before dispatch is finished as cancelled and is never
  passed to the handler.
- Once a batch starts handler dispatch, caller cancellation does not replace the
  actual handler result.
- A handler exception completes every active request in that batch with the
  same exception, releases its slot, and does not terminate the dispatch loop.
- An enumeration, auto-commit, or other queue infrastructure failure terminates
  the loop. The coordinator fails every queued request, stops admission, and
  records the failure for `DisposeAsync` to report after cleanup.
- `DisposeAsync` first stops admission, waits until all accepted requests have a
  terminal result, then cancels the dispatch loop. A loop blocked waiting for an
  execution permit observes this cancellation. Running handlers are allowed to
  report their actual outcome before shutdown completes. Disposal then waits for
  the dispatch loop and consumer supervision to finish, and asynchronously
  disposes the dispatcher after every execution permit has been returned.
  Only then are coordinator-owned resources released.
- `DisposeAsync` is the sole public shutdown entry point. Concurrent and repeated
  calls share one task, including its failure. DI owns disposal in registered
  applications; no separate stop or restart operation is exposed.
- A consumer failure immediately stops admission and fails queued work. Resource
  cleanup runs when the owner disposes the coordinator.
- Callers use async disposal for shutdown; there is no separate cancellable
  shutdown-wait API. Submission signatures and processing semantics are unchanged.
- Tests cover concurrent/repeated disposal, rejection after disposal begins,
  draining active and capacity-waiting submissions, and failure cleanup.

## Tests

The implementation must add or adjust deterministic tests for:

- one global consumer and auto-commit configuration;
- one partition without a key for all concurrency inputs;
- explicit keyed partition-count configuration independent of process CPU count;
- unkeyed requests forming one preloaded batch across multiple execution slots;
- multiple batches from the single unkeyed partition executing concurrently;
- request/response registration preserving the same partition policy;
- waiting before a pull when all slots are occupied, and holding at most one pulled snapshot if the limit decreases
  during a pull;
- a slow batch not blocking a later batch that can use a different free slot;
- queue backpressure while every execution slot is occupied;
- handler failure, enumeration failure, cancellation, and stop/drain behavior;
- cancellation while all execution permits are occupied, with disposal still
  waiting for handlers and completion callbacks after the loop exits;
- original infrastructure-failure reporting without waiting for unrelated
  active handlers, followed by asynchronous cleanup and repeated coordinator disposal;
- repeated idle/active admission cycles followed by disposal with pending work;
- indexed batch selection failures and exactly-once completion of the started prefix;
- removal of ordering guarantees from the public contract and tests.

Framework targets, capacity limits, cancellation boundaries, and in-process durability remain as described above.
Validation compares the same synchronous
single/explicit submission workloads before and after the change, plus the
existing 4,096-request dispatch-capacity matrix with synchronous and 20 ms
handlers. Response stress tests cover concurrent single, explicit, and mixed
submissions, response correlation, collection order, and exactly-once handling.

## Evaluation Evidence

The [partition submission evaluation](evaluations/partition-submissions/README.md)
varies partition count independently for single and explicit submissions while
holding batch size and handler concurrency fixed. The
[queue pull evaluation](evaluations/queue-pull-capacity/README.md) checks dispatch
capacity with asynchronous workloads.
These measurements are evidence for tradeoffs, not throughput guarantees.
The [paced-arrival evaluation](evaluations/arrival-scheduling/README.md) adds
caller latency, occupied-slot wall time, batch formation, and PostgreSQL/Redis
checks. It supports retaining direct dispatch for asynchronous workloads;
bounded offloading does not show a consistent benefit in those cases.

## Acceptance Criteria

- The topology follows the partition formula and creates exactly one pull
  consumer.
- No batch is pulled while the execution window is full.
- No internal application queue or superbatch `Task.WhenAll` joins handler
  dispatches.
- Public documentation describes the revised ordering and capacity semantics.
- Unit tests cover the stated lifecycle and concurrency contracts.
- Deterministic tests verify the selected topology and batch execution contracts.
