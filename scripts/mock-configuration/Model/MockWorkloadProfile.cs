using System.Text.Json;
using System.Text.Json.Serialization;

namespace RequestBatcher.MockModel;

/// <summary>
/// Describes empirical submission-size and downstream-delay samples for mock workloads.
/// </summary>
public sealed class MockWorkloadProfile
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>
    /// Initializes a profile from empirical samples and optional periodic burst settings.
    /// </summary>
    /// <param name="submissionSizes">Supported submission sizes, each from 1 through 65,536.</param>
    /// <param name="downstreamDelaysMs">Downstream delay samples in milliseconds, each from 0 through 60,000.</param>
    /// <param name="burstPeriodMs">The burst cycle period in milliseconds, or zero for uniform arrivals.</param>
    /// <param name="burstActiveMs">The active portion of each burst cycle in milliseconds, or zero for uniform arrivals.</param>
    /// <exception cref="ArgumentNullException">Either sample array is null.</exception>
    /// <exception cref="ArgumentException">A sample array is empty or contains an unsupported value, or burst settings are invalid.</exception>
    public MockWorkloadProfile(int[] submissionSizes, int[] downstreamDelaysMs, int burstPeriodMs, int burstActiveMs)
    {
        ArgumentNullException.ThrowIfNull(submissionSizes);
        ArgumentNullException.ThrowIfNull(downstreamDelaysMs);
        Validate(submissionSizes, downstreamDelaysMs, burstPeriodMs, burstActiveMs);

        SubmissionSizes = (int[])submissionSizes.Clone();
        DownstreamDelaysMs = (int[])downstreamDelaysMs.Clone();
        BurstPeriodMs = burstPeriodMs;
        BurstActiveMs = burstActiveMs;
    }

    /// <summary>
    /// Gets the empirical submission-size samples; repeated values represent their frequency.
    /// </summary>
    public int[] SubmissionSizes { get; }

    /// <summary>
    /// Gets the empirical downstream-delay samples in milliseconds; repeated values represent their frequency.
    /// </summary>
    public int[] DownstreamDelaysMs { get; }

    /// <summary>
    /// Gets the burst cycle period in milliseconds, or zero when arrivals are uniform.
    /// </summary>
    public int BurstPeriodMs { get; }

    /// <summary>
    /// Gets the active portion of each burst cycle in milliseconds, or zero when arrivals are uniform.
    /// </summary>
    public int BurstActiveMs { get; }

    /// <summary>
    /// Loads and validates a profile from a JSON file.
    /// </summary>
    /// <param name="path">The path to a profile JSON file.</param>
    /// <returns>The validated profile.</returns>
    /// <exception cref="ArgumentException">The file contains values outside the supported ranges.</exception>
    /// <exception cref="ArgumentNullException">The path is null.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="JsonException">
    /// The file contains malformed JSON, unknown or duplicate properties, missing properties, or null or wrongly typed values.
    /// </exception>
    public static MockWorkloadProfile Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return JsonSerializer.Deserialize<MockWorkloadProfile>(File.ReadAllText(path), _jsonOptions)
            ?? throw new JsonException("The workload profile cannot be null.");
    }

    /// <summary>
    /// Maps a nominal arrival time into the configured active window of its burst cycle.
    /// </summary>
    /// <param name="nominalSeconds">The nonnegative nominal arrival time in seconds.</param>
    /// <returns>The arrival time in seconds, compressed evenly into each active burst window when configured.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The nominal time is negative or not finite.</exception>
    public double ArrivalSeconds(double nominalSeconds)
    {
        if (!double.IsFinite(nominalSeconds) || nominalSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nominalSeconds), "The nominal time must be finite and nonnegative.");
        }

        if (BurstPeriodMs == 0)
        {
            return nominalSeconds;
        }

        var nominalMilliseconds = nominalSeconds * 1000d;
        var cycle = Math.Floor(nominalMilliseconds / BurstPeriodMs);
        var phaseMilliseconds = nominalMilliseconds - cycle * BurstPeriodMs;
        var activePhaseMilliseconds = phaseMilliseconds * (BurstActiveMs / (double)BurstPeriodMs);
        return (cycle * BurstPeriodMs + activePhaseMilliseconds) / 1000d;
    }

    private static void Validate(int[] submissionSizes, int[] downstreamDelaysMs, int burstPeriodMs, int burstActiveMs)
    {
        if (submissionSizes.Length == 0 || submissionSizes.Any(size => size is < 1 or > 65536))
        {
            throw new ArgumentException("Submission-size samples must be nonempty and between 1 and 65,536.", nameof(submissionSizes));
        }

        if (downstreamDelaysMs.Length == 0 || downstreamDelaysMs.Any(delay => delay is < 0 or > 60000))
        {
            throw new ArgumentException("Downstream-delay samples must be nonempty and between 0 and 60,000 milliseconds.", nameof(downstreamDelaysMs));
        }

        if (burstPeriodMs < 0 || burstActiveMs < 0 ||
            (burstPeriodMs == 0 && burstActiveMs != 0) ||
            (burstPeriodMs != 0 && (burstActiveMs == 0 || burstActiveMs > burstPeriodMs)))
        {
            throw new ArgumentException("Burst settings must both be zero or satisfy 1 <= active milliseconds <= period milliseconds.");
        }
    }
}
