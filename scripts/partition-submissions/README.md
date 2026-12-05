# Partition Submission Summary

Summarize one BenchmarkDotNet CSV report and its corresponding log:

```bash
dotnet run --file scripts/partition-submissions/SummarizePartitionSubmissions.cs -- <benchmark-report.csv> <benchmark.log> <output-directory>
```

The CSV must contain one submission API across six cases: `SmallBurst`, `Backlog`, and `RepeatedKeys`, each with one
or four partitions. The log must contain two successful `PARTITION_DIAGNOSTICS_JSON` records per case. Run the tool
separately for `SingleSubmissions` and `ExplicitSubmissions`. It validates case coverage, request and batch counts,
response correctness flags, and diagnostic histograms before writing `summary.csv` and `diagnostics.jsonl` to the
output directory.

See the [partition submission evaluation](../../docs/evaluations/partition-submissions/README.md) for workload
definitions, historical results, and reproduction context.
