# Repository scripts

Choose a directory by the question you want to answer. Each guide lists its commands, arguments, outputs and how to interpret them.

| Task | Guide | What you get |
| --- | --- | --- |
| Compare fixed settings or measure live reload | [Mock configuration](mock-configuration/README.md) · [中文手册](mock-configuration/README.zh-CN.md) | Matched direct and batcher cases, or one batcher under uniform or periodic-burst traffic across live concurrency changes. Reports caller P95, first-Handler wait, batch sizes and downstream calls/peaks. |
| Compare package versions | [Package comparison](package-comparison/README.md) | Time and allocation for identical workloads against two specified NuGet versions. |
| Measure instrumentation costs or inspect an allocation trace | [Observability](observability/README.md) | Tracing and metrics comparisons, plus allocation capture and analysis. |
| Summarize partition benchmark results | [Partition submissions](partition-submissions/README.md) | Validated CSV and JSONL from the benchmark export and its diagnostic records. |
| Investigate dispatch scheduling | [Burst scheduling](scheduling-evaluation/README.md) · [HTTP scheduling](scheduling-evaluation/README.io.md) · [Paced arrivals](scheduling-evaluation/README.arrival.md) | Isolated builds for comparing scheduling behavior and downstream work. |

Run commands from the repository root with the SDK selected by [global.json](../global.json). Script entry points are file-based C# 12 applications targeting .NET 10. For example:

```bash
dotnet run --file scripts/mock-configuration/CompareMockConfigurations.cs -- --help
```

Use Release for measurements. When running a file-based probe directly after editing a referenced project, add `--no-cache` to rebuild it. A run with new packages requires access to the configured NuGet sources. Each guide describes its own prerequisites and output paths. Keep per-run exports, logs, traces and generated projects in a temporary directory outside the checkout.

[Common](Common/RequestBatcher.ScriptUtilities.csproj) contains cross-workflow helpers such as [SampleSummary](Common/SampleSummary.cs), which computes nearest-rank percentiles. Keep workflow-specific models and templates with their runner. Benchmark workloads live in the [benchmark project](../tests/RequestBatcher.Benchmarks/README.md), and retained results in the [evaluation index](../docs/evaluations/README.md). Update this index and the relevant workflow guide when an entry point changes.
