# Package Comparison

Run from the repository root with two different stable package versions:

```bash
dotnet run --file scripts/package-comparison/ComparePackagePerformance.cs -- <baseline-version> <candidate-version> [artifact-parent] [--prepare-only]
```

The runner accepts major.minor.patch versions. It restores each exact `RequestBatcher` package into an isolated package
cache, then builds identical .NET 10 workloads for typed and delegate handlers across single, explicit, and mixed
submissions with 0 ms and 20 ms simulated downstream delay. Use `--prepare-only` to validate restore and build without
running measurements.

The optional artifact parent defaults to the system temporary directory under
`requestbatcher-package-performance`. Each run creates a unique directory with environment metadata, isolated project
sources, package and workload hashes, command logs, benchmark reports, `validation.json`, `samples.csv`, and
`comparison.csv`. The workloads and correctness checks are in
[`PackageComparisonBenchmarks`](../../tests/RequestBatcher.Benchmarks/InMemory/PackageComparisonBenchmarks.cs).
See the [evaluation index](../../docs/evaluations/README.md) for the limits on interpreting local measurements.
