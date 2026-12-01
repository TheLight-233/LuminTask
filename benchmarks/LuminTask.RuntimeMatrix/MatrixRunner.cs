using System.Diagnostics;
using System.Numerics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using LuminThread.Utility;

namespace LuminThread.Benchmarks;

public static class MatrixRunner
{
    public static int RunToFile(MatrixOptions options, string output, string host, string? flavor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        string destination = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var runtime = new RuntimeProfile(host, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(),
            flavor == null ? RuntimeInformation.FrameworkDescription : $"{RuntimeInformation.FrameworkDescription} ({flavor})",
            Environment.ProcessorCount, ReadAffinity(), Environment.GetEnvironmentVariable("LUMINTASK_MATRIX_PINNING") ?? "worker-scaling",
            GCSettings.IsServerGC, GCSettings.LatencyMode.ToString(),
            Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            Environment.GetEnvironmentVariable("DOTNET_GCDynamicAdaptationMode"), RuntimeFeature.IsDynamicCodeCompiled,
#if DEBUG
            "Debug",
#else
            "Release",
#endif
            checked((int)Stopwatch.Frequency), LuminTaskIdleCache.MaxIdleObjectBytes,
            Environment.GetEnvironmentVariable("DOTNET_TieredPGO"));
        var violations = new List<string>();
        using var workload = new MatrixWorkload(options);
        workload.RunWindow(options.WarmupSeconds);
        QuiesceGc();
        var report = new MatrixReport(1, DateTimeOffset.UtcNow, runtime, options, Storage(), [], null, null, []);
        GuardStorage(report.Warmed, "warmup", violations);
        for (int window = 0; window < options.Windows; window++)
        {
            var sample = workload.RunWindow(options.WindowSeconds) with { Index = window };
            report.Samples.Add(sample);
            GuardStorage(sample.Storage, $"window {window}", violations);
            if (sample.LatencySamples == 0) violations.Add($"window {window} collected no latency samples");
            Write(destination + ".partial", report with { Violations = violations.ToArray() });
        }

        // Compare all steady-state windows against the highest owned total during warmup and
        // the first two samples, which accommodate high-water marks emerging under contention.
        long initial = Math.Max(report.Warmed.OwnedBytes, report.Samples.Take(2).Max(s => s.Storage.OwnedBytes));
        long growth = Math.Max(0, report.Samples.Skip(2).Max(s => s.Storage.OwnedBytes) - initial);
        if (growth > options.MaxGrowthBytes) violations.Add($"owned storage grew by {growth} bytes, budget {options.MaxGrowthBytes}");

        LuminTaskSource.Trim();
        QuiesceGc();
        var trimmed = Storage();
        GuardStorage(trimmed, "trim", violations);
        if (trimmed.OwnedBytes != 0) violations.Add($"trim retained {trimmed.OwnedBytes} runtime-owned bytes");
        report = report with { Trimmed = trimmed, OwnedGrowthBytes = growth, Violations = violations.ToArray() };
        Write(destination, report);
        File.Delete(destination + ".partial");
        Console.WriteLine($"{options.Workload}: {options.Workers} workers, {options.Windows} windows, owned growth {growth} B, violations {violations.Count}.");
        return violations.Count == 0 ? 0 : 1;
    }

    internal static StorageSample Storage()
    {
        var s = LuminTaskSource.GetStorageStatistics();
        long owned = s.SlotArrayBytes + s.DirectoryArrayBytes + s.IdleObjectBytes + s.IdleIndexBytes + s.SchedulerArrayBytes;
        long? resident = null;
        try
        {
            long workingSet = Environment.WorkingSet;
            if (workingSet > 0) resident = workingSet;
        }
        catch (PlatformNotSupportedException) { }
        return new StorageSample(s.ActiveSlots, s.BackedSlots, s.PeakActiveSlots, s.SlotArrayBytes, s.DirectoryArrayBytes,
            s.IdleObjectBytes, s.IdleIndexBytes, s.SchedulerArrayBytes, owned, GC.GetTotalMemory(false), resident);
    }

    internal static void PinWindows(int count)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var process = Process.GetCurrentProcess();
        ulong available = unchecked((ulong)(nuint)process.ProcessorAffinity);
        if (count < 1 || count > BitOperations.PopCount(available))
            throw new InvalidOperationException($"Cannot pin {count} logical CPUs from process mask 0x{available:x}.");
        ulong selected = 0;
        for (int i = 0; i < count; i++)
        {
            ulong next = available & unchecked(0UL - available);
            selected |= next;
            available ^= next;
        }
        process.ProcessorAffinity = unchecked((nint)(nuint)selected);
        if (unchecked((ulong)(nuint)process.ProcessorAffinity) != selected)
            throw new InvalidOperationException("The requested Windows processor mask was not applied.");
    }

    private static string? ReadAffinity()
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            return File.ReadLines("/proc/self/status").FirstOrDefault(line =>
                line.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))?.Split(':')[1].Trim();
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            return $"0x{unchecked((ulong)(nuint)process.ProcessorAffinity):x}";
        }
        return null;
    }

    private static void GuardStorage(StorageSample sample, string phase, List<string> violations)
    {
        if (sample.ActiveSlots != 0) violations.Add($"{phase} has {sample.ActiveSlots} active slots at quiescence");
        if (sample.IdleObjectBytes + sample.IdleIndexBytes > LuminTaskIdleCache.MaxIdleObjectBytes)
            violations.Add($"{phase} exceeded the shared idle budget");
    }

    private static void QuiesceGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void Write(string path, MatrixReport report)
    {
        using (var file = File.Create(path + ".tmp"))
            JsonSerializer.Serialize(file, report, MatrixJson.Default.MatrixReport);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
