#:property TargetFramework=net10.0
#:property PublishAot=false
#:property LangVersion=12.0

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

internal static class CompareMockConfigurations
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine("""
                CompareMockConfigurations [--output-dir PATH] [--concurrencies 2,4,8] [--seeds 17,29]
                  [--rate RATE] [--submission-size N] [--delay-ms N] [--batch-size N]
                  [--downstream-batch-size N] [--pending-capacity N] [--profile PATH]
                  [--seconds 5] [--warmup-seconds 1]
                Runs one direct baseline per seed and a batcher case for each concurrency.
                The default workload is 100 submissions/s for 5 seconds after 1 second warmup.
                Raw reports and samples plus summary.csv go into a unique run directory.
                """);
            return 0;
        }

        try
        {
            var options = Options.Parse(args);
            var repoRoot = FindRepositoryRoot(Environment.CurrentDirectory);
            var outputDirectory = CreateOutputDirectory(options.OutputDirectory);
            var rows = new List<SummaryRow>();

            for (var seedIndex = 0; seedIndex < options.Seeds.Length; seedIndex++)
            {
                var seed = options.Seeds[seedIndex];
                var direct = await RunCaseAsync(repoRoot, outputDirectory, options, seed, null, "direct").ConfigureAwait(false);
                rows.Add(SummaryRow.From(direct, null));

                var candidateOrder = options.Concurrencies.ToArray();
                if (seedIndex % 2 == 1)
                {
                    Array.Reverse(candidateOrder);
                }

                foreach (var concurrency in candidateOrder)
                {
                    var candidate = await RunCaseAsync(repoRoot, outputDirectory, options, seed, concurrency, "batcher").ConfigureAwait(false);
                    ValidatePair(direct, candidate);
                    rows.Add(SummaryRow.From(candidate, direct));
                }
            }

            var summaryPath = Path.Combine(outputDirectory, "summary.csv");
            await File.WriteAllTextAsync(summaryPath, WriteCsv(rows), new UTF8Encoding(false)).ConfigureAwait(false);
            Console.WriteLine($"Wrote {summaryPath}");
            Console.WriteLine($"Raw reports and samples: {outputDirectory}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static async Task<Report> RunCaseAsync(
        string repoRoot,
        string outputDirectory,
        Options options,
        int seed,
        int? concurrency,
        string mode)
    {
        var name = $"seed-{seed}-{mode}{(concurrency is null ? "" : $"-concurrency-{concurrency.Value}")}";
        var reportPath = Path.Combine(outputDirectory, $"{name}.json");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("--configuration");
        start.ArgumentList.Add("Release");
        start.ArgumentList.Add("--no-cache");
        start.ArgumentList.Add("--file");
        start.ArgumentList.Add("scripts/mock-configuration/MeasurePacedBatchFanout.cs");
        start.ArgumentList.Add("--");
        Add(start, "--mode", mode);
        Add(start, "--seed", seed.ToString(CultureInfo.InvariantCulture));
        Add(start, "--output", reportPath);
        Add(start, "--seconds", options.Seconds.ToString(CultureInfo.InvariantCulture));
        Add(start, "--warmup-seconds", options.WarmupSeconds.ToString(CultureInfo.InvariantCulture));
        Add(start, "--rate", options.Rate);
        if (concurrency is not null)
        {
            Add(start, "--concurrency", concurrency.Value.ToString(CultureInfo.InvariantCulture));
        }
        foreach (var option in options.ChildOptions)
        {
            var value = option.Name == "--profile" ? Path.GetFullPath(option.Value) : option.Value;
            Add(start, option.Name, value);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Could not start child process for {name}. Raw report path: {reportPath}");
            }
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"Could not start {name}: {error.Message}. Raw report path: {reportPath}", error);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var timeout = TimeSpan.FromSeconds(options.Seconds + options.WarmupSeconds + 270);
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Child {name} exceeded its {timeout.TotalSeconds:F0}s bound.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}\nRaw report path: {reportPath}");
        }

        var childStdout = await stdoutTask.ConfigureAwait(false);
        var childStderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Child {name} exited with code {process.ExitCode}.\nSTDOUT:\n{childStdout}\nSTDERR:\n{childStderr}\nRaw report path: {reportPath}");
        }
        if (!File.Exists(reportPath))
        {
            throw new InvalidOperationException(
                $"Child {name} succeeded without producing its report.\nSTDOUT:\n{childStdout}\nSTDERR:\n{childStderr}\nExpected raw report path: {reportPath}");
        }

        Report report;
        try
        {
            report = Report.Read(reportPath, seed, concurrency, mode);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"Could not validate child report: {error.Message}. Raw report path: {reportPath}", error);
        }

        Console.WriteLine($"Completed {name}: {reportPath}");
        return report;
    }

    private static void ValidatePair(Report direct, Report candidate)
    {
        if (direct.Seed != candidate.Seed ||
            direct.Submissions != candidate.Submissions ||
            direct.CompletedSubmissions != direct.Submissions ||
            candidate.CompletedSubmissions != candidate.Submissions ||
            direct.Items != candidate.Items ||
            !StringComparer.Ordinal.Equals(direct.InputFingerprint, candidate.InputFingerprint) ||
            !StringComparer.Ordinal.Equals(direct.Runtime, candidate.Runtime))
        {
            throw new InvalidOperationException(
                $"Input, completion, or runtime validation failed for seed {candidate.Seed}, concurrency {candidate.Concurrency}. Reports: {direct.Path}; {candidate.Path}");
        }
    }

    private static void Add(ProcessStartInfo start, string option, string value)
    {
        start.ArgumentList.Add(option);
        start.ArgumentList.Add(value);
    }

    private static string CreateOutputDirectory(string? requested)
    {
        var parent = requested is null
            ? Path.Combine(Path.GetTempPath(), "requestbatcher-mock-configurations")
            : Path.GetFullPath(requested);
        Directory.CreateDirectory(parent);
        var runDirectory = Path.Combine(parent, $"run-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(runDirectory);
        return runDirectory;
    }

    private static string FindRepositoryRoot(string start)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(start));
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "scripts", "mock-configuration", "MeasurePacedBatchFanout.cs")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Run this command from the RequestBatcher repository or one of its subdirectories.");
    }

    private static string WriteCsv(List<SummaryRow> rows)
    {
        var builder = new StringBuilder(
            "seed,mode,concurrency,submissions,items,submission_p95_ms,child_p95_ms,submission_p95_difference_vs_child_ms,submission_p95_difference_vs_direct_ms,handler_mean_batch_size,downstream_call_count,downstream_calls_saved_percent,max_child_concurrency,producer_p95_lateness_ms,first_handle_wait_p95_ms,runtime,raw_report\n");
        foreach (var row in rows)
        {
            builder.AppendLine(string.Join(',',
                row.Seed.ToString(CultureInfo.InvariantCulture),
                row.Mode,
                row.Concurrency?.ToString(CultureInfo.InvariantCulture) ?? "",
                N(row.Submissions),
                N(row.Items),
                N(row.SubmissionP95),
                N(row.ChildP95),
                N(row.SubmissionP95DifferenceVsChild),
                N(row.SubmissionP95DifferenceVsDirect),
                N(row.HandlerMeanBatchSize),
                N(row.DownstreamCalls),
                N(row.DownstreamCallsSavedPercent),
                N(row.MaxChildConcurrency),
                N(row.ProducerP95Lateness),
                N(row.FirstHandleWaitP95),
                Csv(row.Runtime),
                Csv(row.Path)));
        }

        return builder.ToString();
    }

    private static string N(double? value) => value?.ToString("F6", CultureInfo.InvariantCulture) ?? "";
    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Csv(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private sealed record Options(
        string? OutputDirectory,
        int[] Concurrencies,
        int[] Seeds,
        int Seconds,
        int WarmupSeconds,
        string Rate,
        List<ChildOption> ChildOptions)
    {
        private static readonly HashSet<string> ChildOptionNames = new(StringComparer.Ordinal)
        {
            "--submission-size",
            "--delay-ms",
            "--batch-size",
            "--downstream-batch-size",
            "--pending-capacity",
            "--profile"
        };

        public static Options Parse(string[] args)
        {
            if (args.Length % 2 != 0)
            {
                throw new ArgumentException("Arguments must be --name value pairs. Use --help.");
            }

            string? outputDirectory = null;
            string? concurrencyList = null;
            string? seedList = null;
            var seconds = 5;
            var warmupSeconds = 1;
            string? rate = null;
            var childOptions = new List<ChildOption>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (var index = 0; index < args.Length; index += 2)
            {
                var name = args[index];
                var value = args[index + 1];
                if (!seen.Add(name))
                {
                    throw new ArgumentException($"Duplicate argument: {name}");
                }

                switch (name)
                {
                    case "--output-dir":
                        outputDirectory = value;
                        break;
                    case "--concurrencies":
                        concurrencyList = value;
                        break;
                    case "--seeds":
                        seedList = value;
                        break;
                    case "--seconds":
                        seconds = ParseTimeoutValue(name, value);
                        break;
                    case "--warmup-seconds":
                        warmupSeconds = ParseTimeoutValue(name, value);
                        break;
                    case "--rate":
                        rate = value;
                        break;
                    default:
                        if (!ChildOptionNames.Contains(name))
                        {
                            throw new ArgumentException($"Unknown argument: {name}");
                        }
                        childOptions.Add(new ChildOption(name, value));
                        break;
                }
            }

            if (seconds is < 1 or > 300 || warmupSeconds is < 0 or > 30)
            {
                throw new ArgumentException("--seconds must be 1..300 and --warmup-seconds must be 0..30.");
            }

            return new Options(
                outputDirectory,
                ParseList("--concurrencies", concurrencyList, [2, 4, 8], 1, 256),
                ParseList("--seeds", seedList, [17, 29], int.MinValue, int.MaxValue),
                seconds,
                warmupSeconds,
                rate ?? "100",
                childOptions);
        }

        private static int ParseTimeoutValue(string name, string value)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new ArgumentException($"{name} must be an integer.");
            }
            return parsed;
        }

        private static int[] ParseList(string name, string? value, int[] fallback, int minimum, int maximum)
        {
            if (value is null)
            {
                return fallback;
            }

            var parts = value.Split(',', StringSplitOptions.None);
            var values = new int[parts.Length];
            for (var index = 0; index < parts.Length; index++)
            {
                if (!int.TryParse(parts[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[index]) ||
                    values[index] < minimum || values[index] > maximum)
                {
                    throw new ArgumentException($"Each value in {name} must be an integer between {minimum} and {maximum}.");
                }
            }
            if (values.Length == 0 || values.Distinct().Count() != values.Length)
            {
                throw new ArgumentException($"{name} must contain at least one unique value.");
            }
            return values;
        }
    }

    private sealed record ChildOption(string Name, string Value);

    private sealed record Report(
        string Path,
        int Seed,
        string Mode,
        int Concurrency,
        int Submissions,
        int CompletedSubmissions,
        int Items,
        double SubmissionP95,
        double? ChildP95,
        double HandlerMeanBatchSize,
        long DownstreamCalls,
        double MaxChildConcurrency,
        double ProducerP95Lateness,
        double? FirstHandleWaitP95,
        string Runtime,
        string InputFingerprint)
    {
        public static Report Read(string path, int expectedSeed, int? expectedConcurrency, string expectedMode)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var options = root.GetProperty("Options");
            var seed = options.GetProperty("Seed").GetInt32();
            var mode = options.GetProperty("Mode").GetString() ?? "";
            var concurrency = options.GetProperty("Concurrency").GetInt32();
            var runtime = root.GetProperty("Runtime").GetString() ?? "";
            var fingerprint = root.GetProperty("InputFingerprint").GetString() ?? "";
            var submissions = root.GetProperty("Submissions").GetInt32();
            var completedSubmissions = root.GetProperty("CompletedSubmissions").GetInt32();
            var items = root.GetProperty("Items").GetInt32();

            if (seed != expectedSeed || mode != expectedMode ||
                expectedConcurrency is not null && concurrency != expectedConcurrency.Value ||
                !runtime.StartsWith(".NET 10", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(fingerprint) ||
                submissions <= 0 || completedSubmissions != submissions || items <= 0)
            {
                throw new InvalidOperationException(
                    $"Expected seed={expectedSeed}, mode={expectedMode}, concurrency={expectedConcurrency?.ToString(CultureInfo.InvariantCulture) ?? "any"}, .NET 10, nonempty fingerprint, and complete nonempty work; report had seed={seed}, mode={mode}, concurrency={concurrency}, runtime='{runtime}', submissions={submissions}, completed={completedSubmissions}, items={items}.");
            }

            return new Report(
                path,
                seed,
                mode,
                concurrency,
                submissions,
                completedSubmissions,
                items,
                GetNumber(root, "LatencyMilliseconds", "P95"),
                GetP95(root, "Downstream", "DurationMilliseconds"),
                GetNumber(root, "Handler", "MeanSize"),
                (long)GetNumber(root, "Downstream", "Calls"),
                GetNumber(root, "Downstream", "PeakConcurrency"),
                GetNumber(root, "ProducerLatenessMilliseconds", "P95"),
                GetP95(root, "FirstHandleWaitMilliseconds"),
                runtime,
                fingerprint);
        }

        private static double GetNumber(JsonElement root, string section, string property) =>
            root.GetProperty(section).GetProperty(property).GetDouble();

        private static double? GetP95(JsonElement root, string summaryName, string? nestedSummaryName = null)
        {
            if (!root.TryGetProperty(summaryName, out var summary) || summary.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (nestedSummaryName is not null)
            {
                if (!summary.TryGetProperty(nestedSummaryName, out var nestedSummary) || nestedSummary.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }
                summary = nestedSummary;
            }
            return summary.TryGetProperty("P95", out var percentile) && percentile.ValueKind == JsonValueKind.Number
                ? percentile.GetDouble()
                : null;
        }
    }

    private sealed record SummaryRow(
        int Seed,
        string Mode,
        int? Concurrency,
        int Submissions,
        int Items,
        double SubmissionP95,
        double? ChildP95,
        double? SubmissionP95DifferenceVsChild,
        double? SubmissionP95DifferenceVsDirect,
        double HandlerMeanBatchSize,
        long DownstreamCalls,
        double DownstreamCallsSavedPercent,
        double MaxChildConcurrency,
        double ProducerP95Lateness,
        double? FirstHandleWaitP95,
        string Runtime,
        string Path)
    {
        public static SummaryRow From(Report report, Report? direct)
        {
            var saved = direct is null || direct.DownstreamCalls == 0
                ? 0
                : (direct.DownstreamCalls - report.DownstreamCalls) / (double)direct.DownstreamCalls * 100;
            return new SummaryRow(
                report.Seed,
                report.Mode,
                report.Mode == "direct" ? null : report.Concurrency,
                report.Submissions,
                report.Items,
                report.SubmissionP95,
                report.ChildP95,
                report.ChildP95 is null ? null : report.SubmissionP95 - report.ChildP95.Value,
                direct is null ? null : report.SubmissionP95 - direct.SubmissionP95,
                report.HandlerMeanBatchSize,
                report.DownstreamCalls,
                saved,
                report.MaxChildConcurrency,
                report.ProducerP95Lateness,
                report.FirstHandleWaitP95,
                report.Runtime,
                report.Path);
        }
    }
}
