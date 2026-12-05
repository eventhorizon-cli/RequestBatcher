# Observability experiments

Run these file-based tools from the repository root with .NET 10. Each script accepts `--help`.

| Entry point | When to use it | Inputs and outputs |
| --- | --- | --- |
| [CompareTracingOverhead.cs](CompareTracingOverhead.cs) | Compare the tracing cost of a lightweight Handler against version 0.2.4. | Optional artifact parent and `--prepare-only`. Keeps isolated package evidence and BenchmarkDotNet reports under a unique run directory. |
| [CompareTracingIoOverhead.cs](CompareTracingIoOverhead.cs) | Compare tracing modes with 20 ms of simulated downstream I/O. | Compare published versions or use `--compare-source`, optionally with `--baseline-source PATH`. Writes per-scenario reports under the artifact parent. |
| [ProfileTracingAllocations.cs](ProfileTracingAllocations.cs) | Produce a marked workload for allocation tracing. | Accepts `Disabled`, `Sample0` or `Sample100` and an optional wave count. Use the capture command in the guide below. |
| [AnalyzeAllocationTrace.cs](AnalyzeAllocationTrace.cs) | Analyze a captured allocation trace. | Takes a nettrace and output prefix. Writes `.types.csv`, `.stacks.csv` and `.summary.txt`. |
| [MeasureMetricsOverhead.cs](MeasureMetricsOverhead.cs) | Compare disabled and aggregated Metrics for single or explicit submissions. | Takes a mode, submission kind, output JSON and an optional wave count. Run each mode in a separate process. |

For example, to measure aggregation during explicit submissions:

```bash
dotnet run --configuration Release --file scripts/observability/MeasureMetricsOverhead.cs -- \
  AggregationOnly multi /tmp/requestbatcher-metrics.json 30
```

The tracing comparisons restore their baseline packages from NuGet. Capturing a nettrace requires `dotnet-trace`.
See the [tracing and allocation guide](../../docs/evaluations/tracing-io-overhead/README.md) for commands and the
[Metrics evaluation](../../docs/evaluations/metrics-io-overhead/README.md) for measurement boundaries.
