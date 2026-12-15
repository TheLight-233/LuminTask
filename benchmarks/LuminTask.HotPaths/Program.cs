using System.Diagnostics;
using System.Globalization;
using LuminThread;
using LuminThread.AsyncEx;
using LuminThread.Utility;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length == 1 && OperatingSystem.IsWindows())
    Process.GetCurrentProcess().ProcessorAffinity = (nint)1 << int.Parse(args[0]);
Console.WriteLine("case,window,iterations,nsPerOp,bytesPerOp,gen0,gen1,gen2,idleBytes,slotBytes,directoryBytes,schedulerBytes");

var tasks = new LuminTask[32];
var values = Enumerable.Range(1, 32).Select(LuminTask.FromResult).ToArray();
Measure("InlineJoins32", 32768, 1, () =>
{
    LuminTask.WhenAll(tasks).GetResult();
    return LuminTask.WhenAny(values).GetResult().result;
});
Measure("InlineRace", 32768, 1, () =>
{
    var race = LuminTask.WhenAny(values[0], values[1], values[2], values[3]);
    return race.GetResult().result1;
});
Measure("WhenEach4", 32768, 10, () =>
{
    var iterator = LuminTask.WhenEach(values[0], values[1], values[2], values[3]).GetAsyncEnumerator();
    int sum = 0;
    while (iterator.MoveNextAsync().GetResult()) sum += iterator.Current.Result;
    iterator.DisposeAsync().GetResult();
    return sum;
});
using var source = new CancellationTokenSource();
var local = new AsyncLocal<int> { Value = 1 };
Measure("RegisterPair", 65536, 1, () =>
{
    using var first = source.Token.RegisterWithoutCaptureExecutionContext(static () => { });
    using var second = source.Token.RegisterWithoutCaptureExecutionContext(static _ => { }, local);
    return local.Value;
});
using var pump = new ManagedPlayerLoop();
PlayerLoopHelper.SetStrategy(PlayerLoopTiming.Update, pump);
Measure("ImmediateYield", 32768, 1, () =>
{
    var task = LuminTask.Yield(PlayerLoopTiming.Update, source.Token, cancelImmediately: true);
    pump.RunCore();
    task.GetResult();
    return 1;
});
Measure("GameLoop", 32768, 1, () =>
{
    var frame = LuminTask.DelayFrame(1, PlayerLoopTiming.Update);
    var input = LuminTask.WaitUntil(local, static value => value.Value == 1, PlayerLoopTiming.Update);
    pump.RunCore();
    frame.GetResult();
    input.GetResult();
    return 1;
});
int completed = 0;
bool LastStep(in LuminTaskState _) { completed++; return false; }
LuminThread.Interface.MoveNext finish = LastStep;
bool FirstStep(in LuminTaskState _)
{
    pump.AddAction(default, finish);
    return false;
}
LuminThread.Interface.MoveNext begin = FirstStep;
Measure("ReentrantFrame", 32768, 1, () =>
{
    completed = 0;
    pump.AddAction(default, begin);
    pump.RunCore();
    if (completed != 0) throw new InvalidOperationException("Admission ran during its own pass.");
    pump.RunCore();
    return completed;
});
Measure("ChainPair", 32768, 9, () =>
{
    var first = LuminTask.FromResult(2).ContinueWith(static n => n * 2, PlayerLoopTiming.Update);
    var second = LuminTask.FromResult(3).ContinueWith(static n => LuminTask.FromResult(n + 2), PlayerLoopTiming.Update);
    pump.RunCore();
    return first.GetResult() + second.GetResult();
});
Measure("Cell", 65536, 17, () =>
{
    var input = LuminTaskSource.Create<(string, int)>(out var handle);
    LuminTaskSource.SetResult(handle, ("value", 17));
    return input.GetResult().Item2;
});
using var deque = new LuminDeque<int>();
Measure("RemoveRange", 1024, 128, () =>
{
    deque.Clear();
    deque.Fill(1, 256);
    deque.RemoveRange(64, 128);
    return deque.Count;
});

static void Measure(string name, int count, int expected, Func<int> run)
{
    LuminTaskSource.Trim();
    for (int window = -3; window < 9; window++)
    {
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long mark = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        int sum = 0;
        for (int i = 0; i < count; i++) sum += run();
        long elapsed = Stopwatch.GetTimestamp() - start;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - mark;
        g0 = GC.CollectionCount(0) - g0;
        g1 = GC.CollectionCount(1) - g1;
        g2 = GC.CollectionCount(2) - g2;
        var storage = LuminTaskSource.GetStorageStatistics();
        if (sum != count * expected || storage.ActiveSlots != 0)
            throw new InvalidOperationException($"{name} checksum or slot ownership failure");
        if (window < 0) continue;
        Console.WriteLine($"{name},{window},{count},{elapsed * (1e9 / Stopwatch.Frequency) / count:F2}," +
            $"{(double)bytes / count:F4},{g0},{g1},{g2},{storage.IdleIndexBytes + storage.IdleObjectBytes}," +
            $"{storage.SlotArrayBytes},{storage.DirectoryArrayBytes},{storage.SchedulerArrayBytes}");
    }
}
