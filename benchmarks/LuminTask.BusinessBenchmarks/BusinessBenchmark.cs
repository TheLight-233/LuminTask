using BenchmarkDotNet.Attributes;
using LuminTaskBenchmarks;
using LuminThread;

[MemoryDiagnoser]
public class BusinessBenchmark
{
    [Params(1, 32)] public int InFlight { get; set; }

    [Params(BusinessScenario.Order, BusinessScenario.Mixed, BusinessScenario.FanOut)]
    public BusinessScenario Scenario { get; set; }

    private TaskBusiness _classic = null!;
    private RuntimeBusiness _runtime = null!;
    private LuminBusiness _lumin = null!;
    private UniBusiness _uni = null!;

    public int Expected => BusinessWorkload.Expected(Scenario, InFlight);

    [GlobalSetup]
    public void Setup()
    {
        if (SynchronizationContext.Current != null || TaskScheduler.Current != TaskScheduler.Default)
            throw new InvalidOperationException("Business timing requires a thread without a synchronization context or custom TaskScheduler.");

        _classic = new TaskBusiness(InFlight);
        _runtime = new RuntimeBusiness(InFlight);
        _lumin = new LuminBusiness(InFlight);
        _uni = new UniBusiness(InFlight);
        if (Scenario == BusinessScenario.Frame)
        {
            _classic.EnableFrames();
            _runtime.EnableFrames();
            _lumin.EnableFrames();
            _uni.EnableFrames();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _uni.Dispose();
        _lumin.Dispose();
        _runtime.Dispose();
        _classic.Dispose();
        if (LuminTaskSource.GetStorageStatistics().ActiveSlots != 0)
            throw new InvalidOperationException($"{Scenario}/{InFlight} leaked a LuminTask slot.");
    }

    public int Classic() => _classic.Run(Scenario);
    [Benchmark(Baseline = true)] public int RuntimeAsync() => _runtime.Run(Scenario);
    [Benchmark] public int LuminTask() => _lumin.Run(Scenario);
    [Benchmark] public int UniTask() => _uni.Run(Scenario);

    public void Verify()
    {
        int expected = Expected;
        if (_classic.Run(Scenario, verify: true) != expected ||
            _runtime.Run(Scenario, verify: true) != expected ||
            _lumin.Run(Scenario, verify: true) != expected ||
            _uni.Run(Scenario, verify: true) != expected)
            throw new InvalidOperationException($"{Scenario}/{InFlight} checksum did not match {expected}.");

        const int windows = 4096;
        for (int i = 0; i < windows; i++) LuminTask();
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long before = GC.GetAllocatedBytesForCurrentThread();
        long checksum = 0;
        for (int i = 0; i < windows; i++) checksum += LuminTask();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        var end = LuminTaskSource.GetStorageStatistics();
        if (bytes != 0 || checksum != (long)expected * windows || end.ActiveSlots != 0)
            throw new InvalidOperationException($"{Scenario}/{InFlight} measured {bytes} bytes and checksum {checksum}.");
        Console.WriteLine($"{Scenario}/{InFlight}: checksum={expected} allocation={bytes} B across {windows} batches, " +
            $"active={end.ActiveSlots} pooled={end.IdleObjectBytes} B index={end.IdleIndexBytes} B " +
            $"slots={end.SlotArrayBytes} B loop={end.SchedulerArrayBytes} B " +
            $"collections={gen0}/{gen1}/{gen2}");
    }
}

// Diagnostic fixture for the library's scheduler. .NET Task uses the matching
// manual FIFO frame driver, since it has no native frame timer or player loop.
[MemoryDiagnoser]
public class ManagedLoopBenchmark
{
    [Params(1, 32)] public int InFlight { get; set; }

    private BusinessBenchmark _fixture = null!;

    [GlobalSetup]
    public void Setup()
    {
        _fixture = new BusinessBenchmark { InFlight = InFlight, Scenario = BusinessScenario.Frame };
        _fixture.Setup();
    }

    [GlobalCleanup]
    public void Cleanup() => _fixture.Cleanup();

    [Benchmark(Baseline = true)] public int RuntimeAsync() => _fixture.RuntimeAsync();
    [Benchmark] public int LuminTask() => _fixture.LuminTask();
    [Benchmark] public int UniTask() => _fixture.UniTask();
    [Benchmark] public int Classic() => _fixture.Classic();
}
