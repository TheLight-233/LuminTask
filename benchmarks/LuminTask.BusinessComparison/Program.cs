using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

// The same benchmark DLL is loaded alongside each version of Core. Set up each
// case once, then rotate the order of the windows on the same measurement thread.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 2)
    throw new ArgumentException("Usage: LuminTask.BusinessComparison <benchmark.dll> <output-directory> [previous-Core.dll|-] [case-filter] [windows] [orders-per-window] [max-ratio|-] [current-Core.dll|-] [measure-cpu|-]");

string fixturePath = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
string currentCorePath = args.Length > 7 && args[7] != "-" ? Path.GetFullPath(args[7])
    : Path.Combine(Path.GetDirectoryName(fixturePath)!, "LuminTask.dll");
string? previous = args.Length > 2 && args[2] != "-" ? Path.GetFullPath(args[2]) : null;
string filter = args.Length > 3 ? args[3] : "";
int windows = args.Length > 4 ? int.Parse(args[4]) : 12;
int orders = args.Length > 5 ? int.Parse(args[5]) : 160_000;
double? maxRatio = args.Length > 6 && args[6] != "-" ? double.Parse(args[6]) : null;
int? measureCpu = args.Length > 8 && args[8] != "-" ? int.Parse(args[8]) : null;
if (windows < 3 || orders < 32 || maxRatio is <= 0)
    throw new ArgumentOutOfRangeException(nameof(args));

var current = new Fixture(fixturePath, currentCorePath);
var baseline = previous == null ? null : new Fixture(fixturePath, previous);
if (measureCpu is int cpu) MeasureThread.PinWindows(cpu);

Directory.CreateDirectory(output);
using var raw = new StreamWriter(Path.Combine(output, "windows.csv"));
using var report = new StreamWriter(Path.Combine(output, "comparison.md"));
using var storage = new StreamWriter(Path.Combine(output, "storage.txt"));
report.WriteLine("# CoreCLR business comparison");
report.WriteLine();
report.WriteLine($".NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture}), {RuntimeInformation.OSDescription}, {Environment.ProcessorCount} logical CPUs available. GC server={System.Runtime.GCSettings.IsServerGC}.");
if (measureCpu.HasValue) report.WriteLine($"The measuring thread is pinned to logical CPU {measureCpu}.");
report.WriteLine($"`{fixturePath}`");
report.WriteLine($"Current Core SHA-256: `{Hash(currentCorePath)}`.");
if (previous != null) report.WriteLine($"Previous Core SHA-256: `{Hash(previous)}`.");
report.WriteLine($"Windows per case {windows}, orders per window {orders}, warmup windows 6. Durations and allocations are per batch. Ratios are medians of ratios from matching windows.");
report.WriteLine();
report.WriteLine("| Case | In flight | LuminTask | Runtime Async | UniTask | LuminTask / Runtime Async | LuminTask / previous | LuminTask max B | Runtime Async B | UniTask B |");
report.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
raw.WriteLine("case,in_flight,window,arm,ns_per_batch,bytes_per_batch,gen0,gen1,gen2,checksum");

bool selected = false;
bool passed = true;
foreach (string scenario in current.Scenarios)
foreach (int width in new[] { 1, 32 })
{
    if (scenario == "Frame" && filter.Length == 0) continue;
    if (!$"{scenario}/{width}".Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
    selected = true;
    var business = current.Open(scenario, width);
    var oldBusiness = baseline?.Open(scenario, width);
    try
    {
        int calls = orders / width;
        var currentRun = business.Bind("LuminTask");
        var runtimeRun = business.Bind("RuntimeAsync");
        var runners = new List<(string Label, Func<int> Run)>
        {
            ("lumin", currentRun), ("runtime", runtimeRun), ("uni", business.Bind("UniTask"))
        };
        if (oldBusiness != null) runners.Add(("previous", oldBusiness.Bind("LuminTask")));
        int expected = business.Expected;
        foreach (var (_, run) in runners)
            if (run() != expected) throw new InvalidOperationException($"{scenario}/{width} has mismatched results.");
        var all = runners.ToDictionary(arm => arm.Label, _ => new Window[windows]);
        // Rotate by one position per round. Every arm occupies each measurement
        // position equally often when the count is divisible by the arm count.
        for (int i = -6; i < windows; i++)
        {
            for (int position = 0; position < runners.Count; position++)
            {
                var (label, run) = runners[(position + i + 6) % runners.Count];
                var sample = Measure(run, calls);
                if (sample.Checksum != (long)expected * calls)
                    throw new InvalidOperationException($"{scenario}/{width}/{label} has an incorrect checksum.");
                if (i < 0) continue;
                all[label][i] = sample;
                raw.WriteLine($"{scenario},{width},{i},{label},{sample.Nanoseconds:F2},{sample.Bytes:F5},{sample.Gen0},{sample.Gen1},{sample.Gen2},{sample.Checksum}");
            }
        }
        var lumin = all["lumin"];
        var runtime = all["runtime"];
        var uni = all["uni"];
        double ratio = Median(lumin.Zip(runtime, (l, r) => l.Nanoseconds / r.Nanoseconds));
        string previousRatio = all.TryGetValue("previous", out var old)
            ? $"{Median(lumin.Zip(old, (l, r) => l.Nanoseconds / r.Nanoseconds)):F3}×" : "—";
        double maxBytes = lumin.Max(row => row.Bytes);
        passed &= maxBytes == 0 && (!maxRatio.HasValue || ratio <= maxRatio.Value);
        string entry = $"| {scenario} | {width} | {Median(lumin.Select(w => w.Nanoseconds)):F2} ns | {Median(runtime.Select(w => w.Nanoseconds)):F2} ns | {Median(uni.Select(w => w.Nanoseconds)):F2} ns | {ratio:F3}× | {previousRatio} | {maxBytes:F4} | {Median(runtime.Select(w => w.Bytes)):F2} | {Median(uni.Select(w => w.Bytes)):F2} |";
        report.WriteLine(entry);
        Console.WriteLine(entry);
        current.WriteStorage(storage, scenario, width);
        baseline?.WriteStorage(storage, scenario, width);
    }
    finally
    {
        oldBusiness?.Dispose();
        business.Dispose();
    }
}
if (!selected) throw new ArgumentException($"No cases matched '{filter}'.");
report.WriteLine();
report.WriteLine(maxRatio.HasValue
    ? $"Acceptance requires 0 B of steady managed thread allocations and a matched ratio at most {maxRatio:F3}× in every selected case."
    : "Acceptance requires 0 B of steady managed thread allocations. A maximum runtime ratio can be selected on the command line.");
return passed ? 0 : 2;

static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

static Window Measure(Func<int> run, int calls)
{
    int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
    long sum = 0;
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < calls; i++) sum += run();
    long elapsed = Stopwatch.GetTimestamp() - start;
    return new Window(elapsed * (1e9 / Stopwatch.Frequency) / calls,
        (GC.GetAllocatedBytesForCurrentThread() - bytes) / (double)calls,
        GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2, sum);
}

static double Median(IEnumerable<double> values)
{
    double[] ordered = values.Order().ToArray();
    return (ordered[ordered.Length / 2] + ordered[(ordered.Length - 1) / 2]) / 2;
}

readonly record struct Window(double Nanoseconds, double Bytes, int Gen0, int Gen1, int Gen2, long Checksum);

sealed class Fixture
{
    private readonly Type _fixture;
    private readonly string _corePath;
    private readonly MethodInfo _storage, _trim;

    public Fixture(string fixturePath, string corePath)
    {
        _corePath = corePath;
        var context = new FixtureContext(fixturePath, corePath);
        var assembly = context.LoadFromAssemblyPath(fixturePath);
        _fixture = assembly.GetType("BusinessBenchmark", true)!;
        var core = context.LoadFromAssemblyName(new AssemblyName("LuminTask"));
        var taskSource = core.GetType("LuminThread.LuminTaskSource", true)!;
        _storage = taskSource.GetMethod("GetStorageStatistics")!;
        _trim = taskSource.GetMethod("Trim")!;
    }

    public IEnumerable<string> Scenarios => Enum.GetNames(_fixture.GetProperty("Scenario")!.PropertyType);

    public BusinessBatch Open(string scenario, int width)
    {
        _trim.Invoke(null, null);
        object instance = Activator.CreateInstance(_fixture)!;
        _fixture.GetProperty("InFlight")!.SetValue(instance, width);
        var property = _fixture.GetProperty("Scenario")!;
        property.SetValue(instance, Enum.Parse(property.PropertyType, scenario));
        _fixture.GetMethod("Setup")!.Invoke(instance, null);
        return new BusinessBatch(instance);
    }

    public void WriteStorage(TextWriter report, string scenario, int width)
    {
        object result = _storage.Invoke(null, null)!;
        Type type = result.GetType();
        report.WriteLine($"{_corePath} {scenario}/{width} {string.Join(' ', type.GetFields().Select(field => $"{field.Name}={field.GetValue(result)}"))}");
        if ((int)type.GetField("ActiveSlots")!.GetValue(result)! != 0)
            throw new InvalidOperationException($"{scenario}/{width} leaked slots.");
    }

    public sealed class BusinessBatch(object instance) : IDisposable
    {
        public int Expected => (int)instance.GetType().GetProperty("Expected")!.GetValue(instance)!;
        public Func<int> Bind(string method) => instance.GetType().GetMethod(method)!.CreateDelegate<Func<int>>(instance);
        public void Dispose() => instance.GetType().GetMethod("Cleanup")?.Invoke(instance, null);
    }
}

sealed class FixtureContext(string fixturePath, string corePath) : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver = new(fixturePath);

    protected override Assembly? Load(AssemblyName name)
    {
        string? path = name.Name == "LuminTask" ? corePath : _resolver.ResolveAssemblyToPath(name);
        return path == null ? null : LoadFromAssemblyPath(path);
    }
}

static class MeasureThread
{
    public static void PinWindows(int cpu)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Measuring-thread affinity is available on Windows.");
        if ((uint)cpu >= (uint)(IntPtr.Size * 8)) throw new ArgumentOutOfRangeException(nameof(cpu));
        if (SetThreadAffinityMask(GetCurrentThread(), (nuint)1 << cpu) == 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint SetThreadAffinityMask(nint thread, nuint mask);
}
