using System.Globalization;
using System.Text.Json.Serialization;

namespace LuminThread.Benchmarks;

public sealed record MatrixOptions(string Workload, int Workers, int WarmupSeconds, int WindowSeconds, int Windows,
    int Burst, int SampleEvery, long MaxGrowthBytes)
{
    public static MatrixOptions Parse(ReadOnlySpan<string> args)
    {
        if (args.Length > 8) throw new ArgumentException("Too many matrix options.");
        var options = new MatrixOptions(args.Length == 0 ? "burst" : args[0], Read(args, 1, 1),
            Read(args, 2, 4), Read(args, 3, 2), Read(args, 4, 3), Read(args, 5, 32),
            Read(args, 6, 4), args.Length > 7 ? long.Parse(args[7], CultureInfo.InvariantCulture) : 65536);
        if (options.Workload is not ("burst" or "handoff") || options.Workers is < 1 or > 256 ||
            options.WarmupSeconds < 1 || options.WindowSeconds < 1 || options.Windows is < 3 or > 720 ||
            options.Burst is < 1 or > 512 || options.SampleEvery < 1 ||
            (long)options.Workers * options.Burst * (options.Workload == "handoff" ? 2 : 1) >= 32767 ||
            options.MaxGrowthBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(args), "Invalid matrix dimensions or slot demand.");
        return options;
    }

    private static int Read(ReadOnlySpan<string> args, int index, int fallback) =>
        index < args.Length ? int.Parse(args[index], CultureInfo.InvariantCulture) : fallback;
}

public sealed record RuntimeProfile(string Host, string Os, string Architecture, string Framework, int AvailableProcessors,
    string? Affinity, string Pinning, bool ServerGc, string GcLatency, string? TieredCompilation, string? GcDynamicAdaptationMode,
    bool DynamicCodeCompiled, string Configuration, int StopwatchFrequencyHz, long IdleBudgetBytes, string? TieredPgo);

public sealed record StorageSample(int ActiveSlots, int BackedSlots, int PeakActiveSlots, long SlotBytes, long DirectoryBytes,
    long IdleObjectBytes, long IdleIndexBytes, long SchedulerBytes, long OwnedBytes,
    long ManagedBytes, long? ResidentBytes);

public sealed record WindowSample(int Index, double Seconds, long Operations, double OperationsPerSecond,
    long LatencySamples, double P50Ns, double P95Ns, double P99Ns, double P999Ns, double MaxNs,
    long AllocatedBytes, double AllocatedBytesPerOperation, int Gen0, int Gen1, int Gen2, StorageSample Storage);

public sealed record MatrixReport(int Version, DateTimeOffset StartedUtc, RuntimeProfile Runtime, MatrixOptions Options,
    StorageSample Warmed, List<WindowSample> Samples, StorageSample? Trimmed, long? OwnedGrowthBytes, string[] Violations);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(MatrixReport))]
internal partial class MatrixJson : JsonSerializerContext;
