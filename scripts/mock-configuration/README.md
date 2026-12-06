# Comparing RequestBatcher configurations with a mock Handler

[简体中文](README.zh-CN.md)

Use this experiment to see how a candidate setting trades caller latency for fewer downstream calls. The comparison runs the public response API in one process per case on .NET 10. Its reference path sends each submission directly through the same mock Handler logic. Both paths can split a submission into several downstream calls.

## Run an example

From the repository root:

```bash
dotnet run --configuration Release --file scripts/mock-configuration/CompareMockConfigurations.cs -- \
  --profile scripts/mock-configuration/example.json --rate 100 \
  --concurrencies 2,4,8 --batch-size 120 --downstream-batch-size 60
```

The numbers illustrate the command. Choose the per-instance submission rate, candidates and child-call limit for your service. The runner prints the output directory for the summary CSV, raw JSON and per-submission latency samples. Use `--help` for timing, seed and output options.

## Model the workload

Before comparing settings, run the current configuration and see whether the mock yields similar item counts, child-call times and batch sizes to the observed service. A large discrepancy can point to missing behavior in the model.

- **Traffic.** `--rate` counts submissions per second. If a request submits once, divide per-instance HTTP RPM by 60. If only some requests submit, use the observed submission rate. Each submission uses the collection overload and contains one or more items.
- **Item counts and call times.** Copy the [example profile](example.json). Supply observed items per submission in `submissionSizes` and durations of individual downstream calls in `downstreamDelaysMs`. The probe draws samples with replacement. Repeated values increase their weight. If only the mean and P95 are available, describe the assumed distribution and try another plausible tail if it might change the choice.
- **Arrivals.** Set both `burstPeriodMs` and `burstActiveMs` to zero for uniform spacing. A period of 1000 and active window of 250 deliver each second's submissions in its first quarter. Choose a window that reflects measured traffic, or label it as a hypothetical burst. Pick a measurement duration covering several complete cycles when comparing bursts. For a fixed-size, fixed-delay run, omit the profile and supply `--submission-size` and `--delay-ms`.
- **Handler behavior.** The editable [MockBatchHandler.cs](Model/MockBatchHandler.cs) is shared by the direct and batched paths. `ExecuteAsync` starts a measured query for each chunk and awaits them together. For a service that calls its dependencies sequentially, await each `query(chunk)` in turn. `SimulateCallAsync` receives item count, active downstream calls and the sampled delay. A service with size-dependent RT can use separate measured delays for small and large calls here. After editing, rerun the same baseline and candidates.
- **Scope.** The built-in workload uses one partition, wait-on-full admission and unique item IDs. It validates response values, order, exactly-once item handling and completion after draining. Cache hits, duplicate business keys, connection limits and retries need a model matching the service if they matter. To model repeated keys, keep a distinct submission-item identity for the correctness checks and count backend operations separately.

## Read the results

Compare each candidate with the direct case for the same seed, rate, arrival profile and child-call limit. The runner checks that the ordered input sizes match. The submission P95 includes admission, queueing, Handler work and response completion. Compare `submission_p95_difference_vs_child_ms` with the allowed gap above downstream P95. The separate `submission_p95_difference_vs_direct_ms` column compares submission P95 with the direct baseline. Use `first_handle_wait_p95_ms` to investigate the wait from submission to its **first** Handler start. A submission spanning several Handler batches may still wait for a later batch.

Call savings are `1 − candidate downstream calls / direct downstream calls`. Look at the measured downstream peak concurrency alongside savings and caller P95. A candidate can reduce total calls while increasing the peak number in flight. Check the generator's lateness, final drain and repeatability across seeds, particularly for short runs. Changing batch size, child-call size or pending capacity calls for a new comparison with those options. A production trial can then test the most promising candidates against actual downstream limits.

## Prompt for an agent

> Use my per-instance traffic, items per submission, downstream behavior and latency target to build a representative mock. State which inputs were measured and which you assumed. Follow `scripts/mock-configuration/README.md` and run direct and batched cases for settings relevant to my service. Compare caller P95, downstream calls saved and downstream peak concurrency. Explain which candidates are worth testing in production and which missing measurements could change the result.

## Run a single case

The comparison invokes [MeasurePacedBatchFanout.cs](MeasurePacedBatchFanout.cs) for each case. You can also run it on its own. For example, this reproduces the fixed-size workload with 500 submissions/s and 20 items per submission:

```bash
dotnet run --no-cache --configuration Release --file scripts/mock-configuration/MeasurePacedBatchFanout.cs -- \
  --mode batcher --rate 500 --submission-size 20 --batch-size 120 --concurrency 2 \
  --downstream-batch-size 30 --delay-ms 20 --pending-capacity 65536 \
  --seconds 20 --warmup-seconds 3 --output /tmp/paced-fanout/custom.json
```

Use `--mode direct` with a separate output file, such as `--output /tmp/paced-fanout/direct.json`, for the corresponding baseline. Direct mode has no shared concurrency or admission limit. The JSON contains runtime, configuration and latency summaries. The companion `.samples.csv` records scheduled, actual and completion times per submission. A run supports up to 500,000 submissions and 10,000,000 items, with a 120-second drain timeout after its arrival window. See the [paced fan-out evaluation](../../docs/evaluations/paced-batch-fanout/README.md) for earlier measurements with fixed delays.

## Measure live concurrency reload

Run the reload probe twice to compare uniform arrivals with periodic bursts. Each run uses one registered Batcher instance while `MaxConcurrency` changes through `2,8,2`; the uniform run omits `--profile`, and the burst run uses a profile with a periodic burst window. Each case sustains its selected arrival schedule across the whole reload sequence. Reload mode has no warmup; it defaults to zero and rejects a nonzero `--warmup-seconds` value.

```bash
dotnet run --no-cache --configuration Release --file scripts/mock-configuration/MeasurePacedBatchFanout.cs -- \
  --mode batcher --reload-phases 2,8,2 --phase-seconds 4 --rate 500 \
  --batch-size 120 \
  --concurrency 2 --downstream-batch-size 30 --pending-capacity 65536 \
  --output /tmp/paced-fanout/reload-uniform-2-8-2.json
```

Run a separate periodic-burst case:

```bash
dotnet run --no-cache --configuration Release --file scripts/mock-configuration/MeasurePacedBatchFanout.cs -- \
  --mode batcher --reload-phases 2,8,2 --phase-seconds 4 --rate 500 \
  --profile scripts/mock-configuration/example.json --batch-size 120 \
  --concurrency 2 --downstream-batch-size 30 --pending-capacity 65536 \
  --output /tmp/paced-fanout/reload-burst-2-8-2.json
```

The run changes the same in-memory configuration section used by the batcher's reload binding. Phase boundaries and the reported adoption times come from the coordinator's structured `MaxConcurrencyChanged` log event, including its `PreviousLimit` and `NewLimit` fields; a configuration write alone does not mark a phase as adopted. The event is emitted after the limiter update, so a Handler may start at the new limit just before the logged boundary. Calls around the boundary can therefore overlap phases, and a phase peak can include work from either side of the transition. During a decrease, already claimed batches continue to run and can keep the peak above the new limit until they finish. The runner fails if the expected transitions are not observed. The report has per-phase Execute P95, submission-to-first-Handler wait P95, Handler batch-size histograms and counts/peak concurrency, downstream call counts/peak concurrency, and a validation result. Validation checks each response value and submission order, exactly-once item handling, response completion, and zero active Handler/downstream work after drain. The `.samples.csv` sidecar records each submission's adopted phase and timing.

Every adjacent value in `--reload-phases` must differ because identical values produce no reload event. A sequence such as `2,2,8` is rejected before the workload begins; `2,8,2` is valid.

`--rate` is the nominal submissions per second in either case. In the burst case, the profile compresses submissions from each period into its active window. Use empirical submission sizes, downstream delays, burst period and active window to match the service. Both runs use one partition and unique request IDs; downstream calls use `Task.Delay`, so measurements describe this mock workload rather than a real dependency.

For a comparison that changes only the arrival schedule, copy the burst profile and set both `burstPeriodMs` and
`burstActiveMs` to zero for the uniform run. Keep the submission-size samples, downstream-delay samples, seed and
other options the same.
