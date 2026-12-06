# Reloadable concurrency evaluation

This evaluation used RequestBatcher main `743b3ef0cfd3da140119707ca2ed2234ad4fe782` as the fixed-configuration
baseline and the working implementation of reloadable options. Measurements ran in Release on .NET 10.0.0,
macOS Arm64, with 12 logical processors. Results describe this machine and workload.

## Live changes

The [mock configuration probe](../../../scripts/mock-configuration/MeasurePacedBatchFanout.cs) ran a single
response batcher with one partition, `BatchSize=120`, downstream chunks of at most 60, and a scheduled
`2 → 8 → 2` concurrency sequence. Each run used 133.333 submissions per second for 12 seconds. The two
profiles used the same seed, submission-size samples, and simulated downstream-delay samples. One had uniform
arrivals; the other compressed each second's arrivals into 250 ms. These samples are examples and are not
measurements of a production dependency.

Each run completed 1,600 submissions and 5,295 items. The probe checked each response, explicit response order,
exactly-once item handling, and eventual drain. Applied-limit log events confirmed both changes. For the uniform
run, phase Execute P95 was 41.20 / 35.52 / 40.37 ms and first-Handler wait P95 was 14.09 / 0.10 / 14.70 ms.
The corresponding mean Handler batch sizes were 3.91 / 3.43 / 4.06 and downstream call counts were
441 / 529 / 432. For the burst run, Execute P95 was 51.35 / 35.12 / 42.28 ms, first-Handler wait P95 was
21.12 / 3.02 / 17.69 ms, mean batch sizes were 13.16 / 3.76 / 12.43, and downstream call counts were
135 / 473 / 142.

Handler peak concurrency during the eight-slot phase was four for uniform and eight for burst; downstream peaks
were also four and eight. Phase boundaries use the emitted application log, which follows adoption, so a Handler can
start under the new limit just before the boundary. Phase peaks also include work carried across a boundary. Short,
unwarmed four-second phases demonstrate the update mechanism and do not establish a production benefit.

The [probe guide](../../../scripts/mock-configuration/README.md#measure-live-concurrency-reload) includes commands.
For matched profiles, copy `example.json`, set both burst values to zero in the copy, and use the same seed for
both runs. The measurements above used `--rate 133.333 --phase-seconds 4 --batch-size 120 --concurrency 2
--downstream-batch-size 60` with `--reload-phases 2,8,2`. Keep generated JSON and per-submission CSV outside
the repository.

## Fixed-limit overhead

A local comparison reused the synchronous workload in
[`DispatchLoopOverheadBenchmarks`](../../../tests/RequestBatcher.Benchmarks/InMemory/DispatchLoopOverheadBenchmarks.cs).
Each case processed 500 measured waves of 1,024 distinct items after 50 warmup waves. Three separate processes per
configuration ran in alternating order. Every wave checked item identity, exactly-once handling, batch limits, and
concurrency. The reported numbers are the median process throughput and process allocations per item, including the
workload's validation and measurement overhead.

With the latest working implementation, explicit submissions at `BatchSize=1` measured median throughput of
1.685 / 1.684 / 1.369 million items per second for main, unbound, and bound respectively, with 185 bytes per item
in all three cases. The bound process results ranged from 1.365 to 1.682 million items per second, so this short
comparison shows a potential overhead with substantial variation. At `BatchSize=32`, explicit submissions
measured 7.84 / 7.13 / 8.72 million items per second with 140 bytes per item, and their process ranges overlapped.

The same local probe was adapted to await a 20 ms delay in each Handler, while keeping concurrency at eight. Each
process used five warmup waves and 24 measured waves of 1,024 requests. For explicit submissions with a configured
`BatchSize=120`, the median throughput was 24,108 / 24,064 / 23,953 items per second for main, unbound, and bound.
Median process allocation was approximately 143 bytes per item in all three cases. Every wave checked request
identity, exactly-once handling, batch limits, and peak Handler concurrency. These fixed-limit measurements did
not issue configuration changes. They use an in-process delay and do not establish the effect in a real service.

The benchmark now exposes `Reloadable=false/true` for a repeatable within-version comparison. Run
`dotnet run --project tests/RequestBatcher.Benchmarks/RequestBatcher.Benchmarks.csproj --configuration Release -- --filter '*DispatchLoopOverheadBenchmarks*' --artifacts /tmp/requestbatcher-dispatch-benchmarks`
to measure time and allocation with BenchmarkDotNet. Its measurement protocol differs from the local wave comparison.
The [reload tests](../../../tests/RequestBatcher.Tests/Scheduling/ReloadableConcurrencyTests.cs) additionally verify
blocked growth, shrink, invalid input, fallback, request/response correlation, and shutdown.

## Single-reader wait allocation

A Release probe on .NET 10.0.0 (macOS Arm64) compared the TCS-based reloadable reader with the reusable
`ManualResetValueTaskSourceCore<bool>` reader. Both used a limit of one and a cancelable token. On each iteration
the reader verified that its capacity wait was pending, a second task released one slot, and the reader awaited
the signal and claimed the slot again. Each version ran in three processes
with 10,000 warmup waits and seven trials of 250,000 waits per process. Median process allocations were 520
and 312 bytes per wait respectively. The median of the process median times was 1.58 and 1.43 µs per wait.
The probe initialized the relevant limiter fields directly and included the reader and releaser in its
process-wide allocation measurements. This isolates sustained contention and includes
the async wait machinery. It excludes queueing, Handler work, DI resolution, and the fixed limiter.
