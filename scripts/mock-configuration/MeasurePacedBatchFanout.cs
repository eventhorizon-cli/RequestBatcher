#:property TargetFramework=net10.0
#:property PublishAot=false
#:property LangVersion=12.0
#:project ../../src/RequestBatcher/RequestBatcher.csproj
#:project ../Common/RequestBatcher.ScriptUtilities.csproj
#:project Model/RequestBatcher.MockModel.csproj

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RequestBatcher;
using RequestBatcher.MockModel;
using RequestBatcher.ScriptUtilities;

internal static class MeasurePacedBatchFanout
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine("""
                MeasurePacedBatchFanout --mode direct|batcher --output PATH
                  [--rate 500] [--seconds 20] [--warmup-seconds 3]
                  [--submission-size 20] [--batch-size 120] [--concurrency 2]
                  [--downstream-batch-size 30] [--delay-ms 20] [--pending-capacity 65536]
                  [--profile PATH] [--seed 1]
                  [--reload-phases 2,8,2] [--phase-seconds 4]
                A JSON profile supplies empirical submission sizes, downstream delays, and burst timing.
                It replaces --submission-size and --delay-ms. Rate is submissions/second (fractional values supported).
                Open-loop submissions of unique items; queries simulate I/O using Task.Delay.
                Direct mode queries each submission, splitting it into parallel calls only if it exceeds
                --downstream-batch-size. Batcher mode combines queued items before applying the same limit.
                Reload mode runs one batcher through each configured limit with uniform arrivals, or profile-driven
                periodic bursts. Reload runs have no warmup. Phase boundaries use MaxConcurrencyChanged events after adoption.
                Writes JSON and a .samples.csv sidecar. Requires .NET 10; use --configuration Release.
                Bounds: rate (0,10000], seconds 1..300, warmup 0..30, concurrency 1..256,
                sizes/capacity 1..65536, delay 0..60000 ms, at most 500000 submissions and
                10000000 items per run and a 120-second drain timeout after its arrival window.
                Without a profile, arrivals are uniform and each downstream query uses the fixed delay.
                """);
            return 0;
        }

        try
        {
            var options = Options.Parse(args);
            var holder = new StateHolder();
            ServiceProvider? provider = null;
            IRequestBatcher<int, long>? batcher = null;
            IConfigurationRoot? reloadConfiguration = null;
            var concurrencyChanges = new ConcurrentQueue<string>();
            if (options.Mode == "batcher")
            {
                if (options.ReloadPhases is { } phases)
                {
                    reloadConfiguration = new ConfigurationBuilder()
                        .Add(new MutableMemoryConfigurationSource(
                            "ProbeOverride:MaxConcurrency", phases[0].ToString(CultureInfo.InvariantCulture)))
                        .Build();
                }
                var services = new ServiceCollection();
                if (reloadConfiguration is not null)
                {
                    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Information)
                        .AddProvider(new ConcurrencyChangeLoggerProvider(concurrencyChanges, holder)));
                }
                services.AddSingleton(holder);
                services.AddRequestBatcher<int, long, ProbeHandler>(ServiceLifetime.Singleton, settings =>
                {
                    settings.BatchSize = options.BatchSize;
                    settings.MaxConcurrency = options.Concurrency;
                    settings.MaxPendingRequests = options.PendingCapacity;
                    if (reloadConfiguration is not null)
                    {
                        settings.BindReloadableOptions(reloadConfiguration.GetSection("ProbeOverride"));
                    }
                });
                provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
                batcher = provider.GetRequiredService<IRequestBatcher<int, long>>();
            }

            try
            {
                if (options.ReloadPhases is not null)
                {
                    var run = await RunReloadAsync(options, holder, batcher!, reloadConfiguration!, concurrencyChanges).ConfigureAwait(false);
                    var report = CreateReport(options, run);
                    var output = Path.GetFullPath(options.Output);
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
                    await WriteSamplesAsync(Path.ChangeExtension(output, ".samples.csv"), run).ConfigureAwait(false);
                    Console.WriteLine(JsonSerializer.Serialize(report));
                }
                else
                {
                    if (options.WarmupSeconds > 0)
                    {
                        await RunAsync(options, options.WarmupSeconds, holder, batcher).ConfigureAwait(false);
                    }

                    var run = await RunAsync(options, options.Seconds, holder, batcher).ConfigureAwait(false);
                    var report = CreateReport(options, run);
                    var output = Path.GetFullPath(options.Output);
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
                    await WriteSamplesAsync(Path.ChangeExtension(output, ".samples.csv"), run).ConfigureAwait(false);
                    Console.WriteLine(JsonSerializer.Serialize(report));
                }
            }
            finally
            {
                if (provider is not null)
                {
                    await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task<Run> RunAsync(Options options, int seconds, StateHolder holder, IRequestBatcher<int, long>? batcher)
    {
        var count = (int)Math.Ceiling(options.Rate * seconds);
        var state = new Run(count, options);
        holder.Current = state;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 120));
        state.CancellationToken = cancellation.Token;
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new Thread(() =>
        {
            try
            {
                for (var index = 0; index < count; index++)
                {
                    var arrivalSeconds = GetArrivalSeconds(index, options);
                    var target = state.StartTicks + (long)Math.Round(arrivalSeconds * Stopwatch.Frequency);
                    state.Scheduled[index] = target;
                    WaitUntil(target, cancellation.Token);
                    state.Sent[index] = Stopwatch.GetTimestamp();
                    state.SubmissionPhases[index] = state.PhaseAt(state.Sent[index]);
                    state.Tasks[index] = CompleteSubmissionAsync(state, index, batcher);
                }
                submitted.SetResult();
            }
            catch (Exception error)
            {
                submitted.SetException(error);
            }
        })
        { IsBackground = true, Name = "Paced batch producer" };

        // Setup and request/sample arrays are excluded; producer and observation overhead remain included.
        state.AllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        using var process = Process.GetCurrentProcess();
        state.CpuBefore = process.TotalProcessorTime;
        state.StartTicks = Stopwatch.GetTimestamp();
        producer.Start();
        try
        {
            await submitted.Task.WaitAsync(cancellation.Token).ConfigureAwait(false);
            await Task.WhenAll(state.Tasks).WaitAsync(cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            cancellation.Cancel();
        }
        state.FinishTicks = state.Completed.Max();
        state.AllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - state.AllocatedBefore;
        state.CpuMilliseconds = (process.TotalProcessorTime - state.CpuBefore).TotalMilliseconds;
        if (state.QueryCounts.Any(value => value != 1) || state.Completed.Any(value => value == 0) ||
            state.Downstream.Active != 0 || state.Handler.Active != 0 ||
            state.Downstream.Items != state.QueryCounts.Length ||
            state.Downstream.MaximumSize > options.DownstreamBatchSize ||
            (batcher is not null && (state.Handler.Items != state.QueryCounts.Length || state.Handler.Peak > options.Concurrency ||
                state.HandlerCounts.Any(value => value != 1) ||
                state.Handler.MaximumSize > options.BatchSize ||
                state.Downstream.Peak > options.Concurrency * (int)Math.Ceiling(options.BatchSize / (double)options.DownstreamBatchSize))))
        {
            throw new InvalidOperationException("Response, exactly-once, item-count, drain, or concurrency validation failed.");
        }
        return state;
    }

    private static double GetArrivalSeconds(int index, Options options)
    {
        var nominalSeconds = index / options.Rate;
        return options.Profile?.ArrivalSeconds(nominalSeconds) ?? nominalSeconds;
    }

    private static async Task<Run> RunReloadAsync(
        Options options,
        StateHolder holder,
        IRequestBatcher<int, long> batcher,
        IConfigurationRoot configuration,
        ConcurrentQueue<string> concurrencyChanges)
    {
        var phases = options.ReloadPhases!;
        var seconds = phases.Length * options.PhaseSeconds;
        var count = (int)Math.Ceiling(options.Rate * seconds);
        var state = new Run(count, options);
        holder.Current = state;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 120));
        state.CancellationToken = cancellation.Token;
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = Process.GetCurrentProcess();
        state.AllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        state.CpuBefore = process.TotalProcessorTime;
        state.StartTicks = Stopwatch.GetTimestamp();
        state.SetPhaseStart(0, state.StartTicks);
        state.WindowEndTicks = state.StartTicks + seconds * Stopwatch.Frequency;
        var producer = new Thread(() =>
        {
            try
            {
                for (var index = 0; index < count; index++)
                {
                    var arrivalSeconds = GetArrivalSeconds(index, options);
                    var target = state.StartTicks + (long)Math.Round(arrivalSeconds * Stopwatch.Frequency);
                    state.Scheduled[index] = target;
                    WaitUntil(target, cancellation.Token);
                    state.Sent[index] = Stopwatch.GetTimestamp();
                    state.SubmissionPhases[index] = state.PhaseAt(state.Sent[index]);
                    state.Tasks[index] = CompleteSubmissionAsync(state, index, batcher);
                }
                submitted.SetResult();
            }
            catch (Exception error)
            {
                submitted.SetException(error);
            }
        })
        { IsBackground = true, Name = "Paced reload probe producer" };

        var reloadTask = Task.Run(async () =>
        {
            for (var phase = 1; phase < phases.Length; phase++)
            {
                var target = state.StartTicks + (long)phase * options.PhaseSeconds * Stopwatch.Frequency;
                await WaitUntilAsync(target, cancellation.Token).ConfigureAwait(false);
                configuration["ProbeOverride:MaxConcurrency"] = phases[phase].ToString(CultureInfo.InvariantCulture);
                configuration.Reload();
                await state.WaitForAdoptionAsync(phase, cancellation.Token).ConfigureAwait(false);
            }
        }, cancellation.Token);

        producer.Start();
        try
        {
            await submitted.Task.WaitAsync(cancellation.Token).ConfigureAwait(false);
            await Task.WhenAll(state.Tasks).WaitAsync(cancellation.Token).ConfigureAwait(false);
            await reloadTask.ConfigureAwait(false);
        }
        finally
        {
            cancellation.Cancel();
        }
        state.FinishTicks = state.Completed.Max();
        state.ConcurrencyChanges = concurrencyChanges.ToArray();
        state.AllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - state.AllocatedBefore;
        state.CpuMilliseconds = (process.TotalProcessorTime - state.CpuBefore).TotalMilliseconds;
        if (state.QueryCounts.Any(value => value != 1) || state.Completed.Any(value => value == 0) ||
            state.Downstream.Active != 0 || state.Handler.Active != 0 ||
            state.Downstream.Items != state.QueryCounts.Length ||
            state.Downstream.MaximumSize > options.DownstreamBatchSize ||
            state.Handler.Items != state.QueryCounts.Length || state.HandlerCounts.Any(value => value != 1) ||
            state.Handler.MaximumSize > options.BatchSize ||
            state.Handler.Peak > phases.Max() ||
            state.Downstream.Peak > phases.Max() * (int)Math.Ceiling(options.BatchSize / (double)options.DownstreamBatchSize))
        {
            throw new InvalidOperationException("Response, exactly-once, item-count, drain, or concurrency validation failed.");
        }
        return state;
    }

    private static async Task WaitUntilAsync(long target, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingMilliseconds = (target - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remainingMilliseconds <= 0)
            {
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remainingMilliseconds, 10)), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CompleteSubmissionAsync(Run state, int index, IRequestBatcher<int, long>? batcher)
    {
        var requests = state.Requests[index];
        IReadOnlyList<long> responses;
        if (batcher is null)
        {
            var values = await MockBatchHandler.ExecuteAsync(requests, state.Options.DownstreamBatchSize, state.Query)
                .ConfigureAwait(false);
            responses = values.Select(value => value.Value).ToArray();
        }
        else
        {
            responses = await batcher.ExecuteAsync(requests, state.CancellationToken).ConfigureAwait(false);
        }
        state.Completed[index] = Stopwatch.GetTimestamp();
        if (responses.Count != requests.Length)
        {
            throw new InvalidOperationException("Response count mismatch.");
        }
        for (var item = 0; item < requests.Length; item++)
        {
            if (responses[item] != Transform(requests[item]))
            {
                throw new InvalidOperationException($"Response value/order mismatch for submission {index}, item {item}.");
            }
        }
    }

    private static async Task<KeyValuePair<int, long>[]> QueryAsync(Run state, int[] requests)
    {
        if (requests.Length < 1 || requests.Length > state.Options.DownstreamBatchSize)
        {
            throw new InvalidOperationException("Invalid downstream query size.");
        }
        var start = state.Downstream.Start(requests.Length, state, out var activeCalls);
        try
        {
            foreach (var request in requests)
            {
                if (Interlocked.Increment(ref state.QueryCounts[request]) != 1)
                {
                    throw new InvalidOperationException($"Duplicate handling for item {request}.");
                }
            }
            await MockBatchHandler.SimulateCallAsync(requests.Length, activeCalls, state.NextDelay(), state.CancellationToken)
                .ConfigureAwait(false);
            return requests.Select(request => new KeyValuePair<int, long>(request, Transform(request))).ToArray();
        }
        finally
        {
            state.Downstream.End(start);
        }
    }

    private static long Transform(int id) => (long)id * 17 + 3;

    private static void WaitUntil(long target, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingMilliseconds = (target - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remainingMilliseconds <= 0)
            {
                return;
            }
            if (remainingMilliseconds > 1.5)
            {
                Thread.Sleep(Math.Max(1, (int)remainingMilliseconds - 1));
            }
            else
            {
                Thread.SpinWait(64);
            }
        }
    }

    private static object CreateReport(Options options, Run run)
    {
        var wallSeconds = (run.FinishTicks - run.StartTicks) / (double)Stopwatch.Frequency;
        var issueSpanSeconds = (run.Sent[^1] - run.Sent[0]) / (double)Stopwatch.Frequency;
        var actualLatency = run.Completed.Zip(run.Sent, Milliseconds).ToArray();
        var scheduledLatency = run.Completed.Zip(run.Scheduled, Milliseconds).ToArray();
        var lateness = run.Sent.Zip(run.Scheduled, Milliseconds).ToArray();
        var intervals = run.Sent.Skip(1).Zip(run.Sent, Milliseconds).ToArray();
        var quarter = Math.Max(1, actualLatency.Length / 4);
        var sizes = Array.ConvertAll(run.Requests, items => items.Length);
        var firstHandleStarts = run.FirstHandleStarts;
        return new
        {
            Runtime = RuntimeInformation.FrameworkDescription,
            OperatingSystem = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            ProcessorCount = Environment.ProcessorCount,
#if DEBUG
            Configuration = "Debug",
#else
            Configuration = "Release",
#endif
            Options = options.ReloadPhases is null
                ? options
                : options with { Seconds = options.ReloadPhases.Length * options.PhaseSeconds, WarmupSeconds = 0 },
            SubmissionSize = options.Profile is null ? (int?)options.SubmissionSize : null,
            SubmissionSizes = Describe(sizes.Select(size => (double)size).ToArray()),
            InputFingerprint = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(sizes.AsSpan()))),
            FirstHandleWaitMilliseconds = firstHandleStarts is null ? null :
                Describe(run.Requests.Select((items, index) => Milliseconds(items.Min(id => firstHandleStarts[id]), run.Sent[index])).ToArray()),
            options.DownstreamBatchSize,
            SimulatedDownstreamMilliseconds = options.Profile is null ? (int?)options.DelayMilliseconds : null,
            PartitionCount = 1,
            options.PendingCapacity,
            Observability = "No ActivityListener, MeterListener, or OpenTelemetry provider",
            Validation = "Every response value and explicit response order checked; every item queried exactly once; all calls drained",
            Submissions = run.Requests.Length,
            CompletedSubmissions = run.Completed.Count(value => value != 0),
            Items = run.QueryCounts.Length,
            IssueSpanSeconds = issueSpanSeconds,
            ActualSubmissionRate = run.Requests.Length > 1 ? (run.Requests.Length - 1) / issueSpanSeconds : (double?)null,
            CompletionSecondsIncludingDrain = wallSeconds,
            CompletedSubmissionsPerSecond = run.Requests.Length / wallSeconds,
            CompletedItemsPerSecond = run.QueryCounts.Length / wallSeconds,
            DrainMillisecondsAfterLastSubmission = Milliseconds(run.FinishTicks, run.Sent[^1]),
            LatencyMilliseconds = Describe(actualLatency),
            ScheduledLatencyMilliseconds = Describe(scheduledLatency),
            FirstQuarterLatencyMilliseconds = Describe(actualLatency.Take(quarter).ToArray()),
            LastQuarterLatencyMilliseconds = Describe(actualLatency.TakeLast(quarter).ToArray()),
            ProducerLatenessMilliseconds = Describe(lateness),
            InterarrivalMilliseconds = Describe(intervals),
            Handler = run.Handler.Snapshot(wallSeconds),
            Downstream = run.Downstream.Snapshot(wallSeconds),
            ProcessAllocatedBytes = run.AllocatedBytes,
            AllocatedBytesPerItem = run.AllocatedBytes / (double)run.QueryCounts.Length,
            ProcessCpuMilliseconds = run.CpuMilliseconds,
            ObservedConcurrencyChanges = run.ConcurrencyChanges,
            ReloadPhases = run.ReloadPhasesReport,
            MeasurementNotes = "In-process Task.Delay models I/O, not a real database. Allocation/CPU include the generator, timers, instrumentation and validation. Actual latency starts immediately before ExecuteAsync or direct query; scheduled latency also includes generator lateness. Nearest-rank percentiles. No deduplication savings: all item IDs are unique."
        };
    }

    private static double Milliseconds(long end, long start) => (end - start) * 1000.0 / Stopwatch.Frequency;

    private static SampleSummary Describe(double[] values) => SampleSummary.Calculate(values);

    private static async Task WriteSamplesAsync(string path, Run run)
    {
        var builder = new StringBuilder("submission,phase,configured_concurrency,scheduled_ms,sent_ms,completed_ms,latency_ms,scheduled_latency_ms,lateness_ms\n");
        for (var index = 0; index < run.Requests.Length; index++)
        {
            builder.AppendLine(FormattableString.Invariant($"{index},{run.SubmissionPhases[index]},{run.PhaseConcurrency[run.SubmissionPhases[index]]},{Milliseconds(run.Scheduled[index], run.StartTicks):F6},{Milliseconds(run.Sent[index], run.StartTicks):F6},{Milliseconds(run.Completed[index], run.StartTicks):F6},{Milliseconds(run.Completed[index], run.Sent[index]):F6},{Milliseconds(run.Completed[index], run.Scheduled[index]):F6},{Milliseconds(run.Sent[index], run.Scheduled[index]):F6}"));
        }
        await File.WriteAllTextAsync(path, builder.ToString()).ConfigureAwait(false);
    }

    private sealed record Options(
        string Mode, string Output, double Rate = 500, int Seconds = 20, int WarmupSeconds = 3,
        int BatchSize = 120, int Concurrency = 2, int SubmissionSize = 20, int DownstreamBatchSize = 30,
        int DelayMilliseconds = 20, int PendingCapacity = 65_536, int Seed = 1, MockWorkloadProfile? Profile = null,
        int[]? ReloadPhases = null, int PhaseSeconds = 4)
    {
        public static Options Parse(string[] args)
        {
            if (args.Length % 2 != 0)
            {
                throw new ArgumentException("Arguments must be --name value pairs. Use --help.");
            }
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 0; index < args.Length; index += 2)
            {
                if (args[index] is not ("--mode" or "--output" or "--rate" or "--seconds" or "--warmup-seconds" or
                    "--batch-size" or "--concurrency" or "--submission-size" or "--downstream-batch-size" or
                    "--delay-ms" or "--pending-capacity" or "--seed" or "--profile" or "--reload-phases" or "--phase-seconds") || !values.TryAdd(args[index], args[index + 1]))
                {
                    throw new ArgumentException($"Unknown or duplicate argument: {args[index]}");
                }
            }
            int Number(string name, int fallback) => values.TryGetValue(name, out var value) ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
            MockWorkloadProfile? profile = null;
            if (values.TryGetValue("--profile", out var profilePath))
            {
                if (values.ContainsKey("--submission-size") || values.ContainsKey("--delay-ms"))
                {
                    throw new ArgumentException("Use either --profile or the fixed --submission-size and --delay-ms options.");
                }
                profile = MockWorkloadProfile.Load(profilePath);
            }
            var rate = double.Parse(values.GetValueOrDefault("--rate", "500"), CultureInfo.InvariantCulture);
            var result = new Options(
                values.GetValueOrDefault("--mode", "batcher"), values.GetValueOrDefault("--output", ""),
                rate, Number("--seconds", 20), values.ContainsKey("--reload-phases")
                    ? Number("--warmup-seconds", 0)
                    : Number("--warmup-seconds", 3),
                Number("--batch-size", 120), Number("--concurrency", 2), Number("--submission-size", 20),
                Number("--downstream-batch-size", 30), Number("--delay-ms", 20), Number("--pending-capacity", 65_536),
                Number("--seed", 1), profile,
                values.TryGetValue("--reload-phases", out var phaseList)
                    ? phaseList.Split(',', StringSplitOptions.None).Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray()
                    : null,
                Number("--phase-seconds", 4));
            if (result.ReloadPhases is { } phases && HasAdjacentDuplicatePhases(phases))
            {
                throw new ArgumentException("--reload-phases must change MaxConcurrency at every phase boundary; adjacent values must differ.");
            }
            if (result.ReloadPhases is not null && values.TryGetValue("--warmup-seconds", out var requestedWarmup) &&
                int.Parse(requestedWarmup, CultureInfo.InvariantCulture) != 0)
            {
                throw new ArgumentException("Reload mode has no warmup; omit --warmup-seconds or set it to 0.");
            }
            var totalPhaseSeconds = result.ReloadPhases is null ? 0 : result.ReloadPhases.Length * result.PhaseSeconds;
            if (result.Mode is not ("direct" or "batcher") || string.IsNullOrWhiteSpace(result.Output) ||
                !double.IsFinite(rate) || rate is <= 0 or > 10_000 || result.Seconds is < 1 or > 300 || result.WarmupSeconds is < 0 or > 30 ||
                result.BatchSize is < 1 or > 65_536 || result.Concurrency is < 1 or > 256 ||
                result.SubmissionSize is < 1 or > 65_536 || result.DownstreamBatchSize is < 1 or > 65_536 ||
                result.DelayMilliseconds is < 0 or > 60_000 || result.PendingCapacity is < 1 or > 65_536 ||
                result.PhaseSeconds is < 1 or > 30 ||
                result.ReloadPhases is { Length: < 2 } ||
                result.ReloadPhases is { } reloadPhases && (result.Mode != "batcher" || reloadPhases.Any(value => value is < 1 or > 256) || reloadPhases[0] != result.Concurrency || totalPhaseSeconds > 300) ||
                Math.Ceiling(rate * Math.Max(result.ReloadPhases is null ? result.Seconds : totalPhaseSeconds, result.WarmupSeconds)) > 500_000)
            {
                throw new ArgumentException("Invalid mode, output or numeric range. Use --help for limits.");
            }
            return result;
        }

        private static bool HasAdjacentDuplicatePhases(int[] phases)
        {
            for (var index = 1; index < phases.Length; index++)
            {
                if (phases[index] == phases[index - 1])
                {
                    return true;
                }
            }
            return false;
        }
    }

    private sealed class Run
    {
        public Run(int submissions, Options options)
        {
            Options = options;
            var phaseCount = options.ReloadPhases?.Length ?? 1;
            _phaseStarts = new long[phaseCount];
            PhaseConcurrency = options.ReloadPhases ?? [options.Concurrency];
            _adoptionSignals = new TaskCompletionSource[phaseCount];
            for (var phase = 0; phase < phaseCount; phase++)
            {
                _adoptionSignals[phase] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            SubmissionPhases = new int[submissions];
            Handler = new CallMetrics();
            Downstream = new CallMetrics();
            _delays = new Random(options.Seed ^ 0x15B87E);
            Query = ids => QueryAsync(this, ids);
            var sizes = new Random(options.Seed);
            var samples = options.Profile?.SubmissionSizes;
            Requests = new int[submissions][];
            var totalItems = 0;
            for (var index = 0; index < submissions; index++)
            {
                var size = samples is null ? options.SubmissionSize : samples[sizes.Next(samples.Length)];
                if (totalItems + size > 10_000_000)
                {
                    throw new ArgumentException("The phase exceeds 10,000,000 request items.");
                }
                Requests[index] = Enumerable.Range(totalItems, size).ToArray();
                totalItems += size;
            }
            Tasks = new Task[submissions];
            Scheduled = new long[submissions];
            Sent = new long[submissions];
            Completed = new long[submissions];
            QueryCounts = new int[totalItems];
            HandlerCounts = new int[totalItems];
            FirstHandleStarts = options.Mode == "batcher" ? new long[totalItems] : null;
        }
        private readonly Random _delays;
        private readonly object _adoptionLock = new();
        private readonly TaskCompletionSource[] _adoptionSignals;
        private int _adoptedPhase;
        private string? _adoptionError;
        public Func<int[], Task<KeyValuePair<int, long>[]>> Query { get; }
        public long[]? FirstHandleStarts { get; }
        public int NextDelay()
        {
            if (Options.Profile is not { } profile)
            {
                return Options.DelayMilliseconds;
            }
            lock (_delays)
            {
                return profile.DownstreamDelaysMs[_delays.Next(profile.DownstreamDelaysMs.Length)];
            }
        }

        public Options Options { get; }
        public int[][] Requests { get; }
        public Task[] Tasks { get; }
        public long[] Scheduled { get; }
        public long[] Sent { get; }
        public long[] Completed { get; }
        public int[] QueryCounts { get; }
        public int[] HandlerCounts { get; }
        public int[] SubmissionPhases { get; }
        public int[] PhaseConcurrency { get; }
        private readonly long[] _phaseStarts;
        public CallMetrics Handler { get; }
        public CallMetrics Downstream { get; }
        public CancellationToken CancellationToken { get; set; }
        public long StartTicks { get; set; }
        public long FinishTicks { get; set; }
        public long WindowEndTicks { get; set; }
        public long AllocatedBefore { get; set; }
        public long AllocatedBytes { get; set; }
        public TimeSpan CpuBefore { get; set; }
        public double CpuMilliseconds { get; set; }
        public string[] ConcurrencyChanges { get; set; } = [];
        public object[]? ReloadPhasesReport => Options.ReloadPhases is null ? null : CreatePhaseReports();

        public int PhaseAt(long ticks)
        {
            var phase = 0;
            for (var index = 1; index < _phaseStarts.Length; index++)
            {
                var start = Volatile.Read(ref _phaseStarts[index]);
                if (start == 0 || ticks < start) break;
                phase = index;
            }
            return phase;
        }

        public void SetPhaseStart(int phase, long ticks) => Volatile.Write(ref _phaseStarts[phase], ticks);

        public void RecordConcurrencyChange(int previousLimit, int newLimit, string message, long ticks)
        {
            lock (_adoptionLock)
            {
                var phase = _adoptedPhase + 1;
                if (phase >= PhaseConcurrency.Length ||
                    previousLimit != PhaseConcurrency[phase - 1] || newLimit != PhaseConcurrency[phase])
                {
                    _adoptionError = $"Unexpected MaxConcurrencyChanged event: {previousLimit} to {newLimit}.";
                    for (var index = 1; index < _adoptionSignals.Length; index++)
                    {
                        _adoptionSignals[index].TrySetResult();
                    }
                    return;
                }

                Volatile.Write(ref _phaseStarts[phase], ticks);
                _adoptedPhase = phase;
                ConcurrencyChanges = [.. ConcurrencyChanges, message];
                _adoptionSignals[phase].TrySetResult();
            }
        }

        public async Task WaitForAdoptionAsync(int phase, CancellationToken cancellationToken)
        {
            await _adoptionSignals[phase].Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_adoptionLock)
            {
                if (_adoptionError is not null)
                {
                    throw new InvalidOperationException(_adoptionError);
                }
                if (_adoptedPhase < phase)
                {
                    throw new InvalidOperationException($"The dispatcher did not adopt phase {phase}.");
                }
            }
        }

        public long PhaseStart(int phase) => Volatile.Read(ref _phaseStarts[phase]);
        public long PhaseEnd(int phase) => phase + 1 < _phaseStarts.Length
            ? PhaseStart(phase + 1)
            : WindowEndTicks == 0 ? FinishTicks : WindowEndTicks;

        private object[] CreatePhaseReports()
        {
            var phaseCount = PhaseConcurrency.Length;
            var reports = new object[phaseCount];
            for (var phase = 0; phase < phaseCount; phase++)
            {
                var start = PhaseStart(phase);
                var end = PhaseEnd(phase);
                var selected = Enumerable.Range(0, Requests.Length).Where(index => SubmissionPhases[index] == phase).ToArray();
                var latency = selected.Select(index => Milliseconds(Completed[index], Sent[index])).ToArray();
                var firstHandle = selected.Select(index =>
                    Milliseconds(Requests[index].Min(id => FirstHandleStarts![id]), Sent[index])).ToArray();
                reports[phase] = new
                {
                    ConfiguredMaxConcurrency = PhaseConcurrency[phase],
                    PhaseStartMilliseconds = Milliseconds(start, StartTicks),
                    PhaseEndMilliseconds = Milliseconds(end, StartTicks),
                    ReloadAppliedAtMilliseconds = phase == 0 ? (double?)null : Milliseconds(start, StartTicks),
                    Submissions = selected.Length,
                    ExecuteLatencyMilliseconds = Describe(latency),
                    FirstHandleWaitMilliseconds = Describe(firstHandle),
                    Handler = Handler.SnapshotPhase(this, phase),
                    Downstream = Downstream.SnapshotPhase(this, phase)
                };
            }
            return reports;
        }
    }

    private sealed class StateHolder
    {
        public Run Current { get; set; } = null!;
    }

    private sealed class ProbeHandler(StateHolder holder) : IRequestBatchHandler<int, long>
    {
        public async ValueTask HandleAsync(IReadOnlyList<RequestBatchEntry<int, long>> entries, CancellationToken cancellationToken = default)
        {
            var state = holder.Current;
            var start = state.Handler.Start(entries.Count, holder.Current, out _);
            try
            {
                foreach (var entry in entries)
                {
                    state.FirstHandleStarts![entry.Request] = start.StartTicks;
                    if (Interlocked.Increment(ref state.HandlerCounts[entry.Request]) != 1)
                    {
                        throw new InvalidOperationException($"Duplicate Handler entry for item {entry.Request}.");
                    }
                }
                var ids = entries.Select(entry => entry.Request).Distinct().ToArray();
                var responses = await MockBatchHandler.ExecuteAsync(ids, state.Options.DownstreamBatchSize, state.Query)
                    .ConfigureAwait(false);
                var byId = responses.ToDictionary(result => result.Key, result => result.Value);
                entries.SetResponses(request => byId[request]);
            }
            finally
            {
                state.Handler.End(start);
            }
        }
    }

    private sealed class CallMetrics
    {
        private readonly object _gate = new();
        private readonly List<double> _durations = [];
        private readonly SortedDictionary<int, int> _sizes = new();
        private readonly List<Call> _calls = [];
        private long _ticks;
        public int Active { get; private set; }
        public int Peak { get; private set; }
        public long Items { get; private set; }
        public int MaximumSize => _sizes.Count == 0 ? 0 : _sizes.Keys.Last();

        public Call Start(int size, Run state, out int activeCalls)
        {
            lock (_gate)
            {
                activeCalls = ++Active;
                Peak = Math.Max(Peak, Active);
                Items += size;
                _sizes[size] = _sizes.GetValueOrDefault(size) + 1;
                var startTicks = Stopwatch.GetTimestamp();
                return new Call(startTicks, state.PhaseAt(startTicks), size, state.Options.ReloadPhases is not null);
            }
        }

        public void End(Call call)
        {
            var end = Stopwatch.GetTimestamp();
            var elapsed = end - call.StartTicks;
            call.EndTicks = end;
            lock (_gate)
            {
                Active--;
                _ticks += elapsed;
                _durations.Add(elapsed * 1000.0 / Stopwatch.Frequency);
                if (call.RecordPhase)
                {
                    _calls.Add(call);
                }
            }
        }

        public object Snapshot(double seconds) => new
        {
            Calls = _durations.Count,
            Items,
            MeanSize = _durations.Count == 0 ? 0 : Items / (double)_durations.Count,
            SizeHistogram = _sizes,
            PeakConcurrency = Peak,
            MeanConcurrency = _ticks / (double)Stopwatch.Frequency / seconds,
            CallsPerSecond = _durations.Count / seconds,
            DurationMilliseconds = Describe(_durations.ToArray())
        };

        public object SnapshotPhase(Run run, int phase)
        {
            var calls = _calls.ToArray();
            var start = run.PhaseStart(phase);
            var end = run.PhaseEnd(phase);
            var spanSeconds = (end - start) / (double)Stopwatch.Frequency;
            var selected = calls.Where(call => call.Phase == phase).ToArray();
            var items = selected.Sum(call => call.Size);
            var histogram = new SortedDictionary<int, int>();
            foreach (var call in selected)
            {
                histogram[call.Size] = histogram.GetValueOrDefault(call.Size) + 1;
            }
            var events = new SortedDictionary<long, int>();
            var active = 0;
            foreach (var call in calls)
            {
                if (call.StartTicks < start && call.EndTicks > start)
                {
                    active++;
                }
                if (call.StartTicks >= start && call.StartTicks < end)
                {
                    events[call.StartTicks] = events.GetValueOrDefault(call.StartTicks) + 1;
                }
                if (call.EndTicks > start && call.EndTicks < end)
                {
                    events[call.EndTicks] = events.GetValueOrDefault(call.EndTicks) - 1;
                }
            }
            var peak = active;
            foreach (var change in events.Values)
            {
                active += change;
                peak = Math.Max(peak, active);
            }
            return new
            {
                Calls = selected.Length,
                Items = items,
                MeanSize = selected.Length == 0 ? 0 : items / (double)selected.Length,
                SizeHistogram = histogram,
                PeakConcurrency = peak,
                CallsPerSecond = selected.Length / spanSeconds,
                DurationMilliseconds = Describe(selected.Select(call => (call.EndTicks - call.StartTicks) * 1000.0 / Stopwatch.Frequency).ToArray())
            };
        }

        public struct Call(long startTicks, int phase, int size, bool recordPhase)
        {
            public long StartTicks { get; } = startTicks;
            public int Phase { get; } = phase;
            public int Size { get; } = size;
            public bool RecordPhase { get; } = recordPhase;
            public long EndTicks { get; set; }
        }
    }

    private sealed class ConcurrencyChangeLoggerProvider(ConcurrentQueue<string> changes, StateHolder holder) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ConcurrencyChangeLogger(changes, holder);
        public void Dispose() { }
    }

    private sealed class ConcurrencyChangeLogger(ConcurrentQueue<string> changes, StateHolder holder) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != 1010 || eventId.Name != "MaxConcurrencyChanged" ||
                state is not IEnumerable<KeyValuePair<string, object?>> properties)
            {
                return;
            }

            int? previousLimit = null;
            int? newLimit = null;
            foreach (var property in properties)
            {
                if (property.Key == "PreviousLimit")
                {
                    previousLimit = Convert.ToInt32(property.Value, CultureInfo.InvariantCulture);
                }
                else if (property.Key == "NewLimit")
                {
                    newLimit = Convert.ToInt32(property.Value, CultureInfo.InvariantCulture);
                }
            }
            if (previousLimit is null || newLimit is null)
            {
                return;
            }

            var message = formatter(state, exception);
            changes.Enqueue(message);
            holder.Current?.RecordConcurrencyChange(previousLimit.Value, newLimit.Value, message, Stopwatch.GetTimestamp());
        }
    }

    private sealed class MutableMemoryConfigurationSource(string key, string value) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new MutableMemoryConfigurationProvider(key, value);
    }

    private sealed class MutableMemoryConfigurationProvider : ConfigurationProvider
    {
        public MutableMemoryConfigurationProvider(string key, string value) => Set(key, value);

        public override void Load() { }
    }
}
