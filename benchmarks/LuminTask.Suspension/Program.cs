using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LuminThread;
using LuminThread.Utility;
using LuminTaskBenchmarks;

if (args.Length != 1) throw new ArgumentException("Specify order, runner, delay or adapter.");
switch (args[0])
{
    case "order":
        Console.WriteLine("depth,crossThread,bindNs,inventoryNs,paymentNs,totalNs,bytesPerOrder,gen0,ownedBytes");
        using (var fixture = new OrderDepth())
        foreach (bool cross in new[] { false, true })
        foreach (int depth in new[] { 0, 1, 2, 4, 8 })
        {
            LuminTaskSource.Trim();
            fixture.Measure(depth, cross, 512);
            for (int i = 0; i < 5; i++) Console.WriteLine(fixture.Measure(depth, cross, 1024));
        }
        break;
    case "runner":
        foreach (int width in new[] { 32, 512, 1024 }) MeasureRunnerBatches(width);
        break;
    case "adapter":
        MeasureAdapters(8192, true);
        MeasureAdapters(8192, false);
        MeasureAdapters(8192, true);
        break;
    case "delay":
        using (var fixture = new DelayBatch(256))
        {
            fixture.Run(1, 0);
            fixture.Run(64, 15);
            using var process = Process.GetCurrentProcess();
            using (var idle = new DelayBatch(4096))
            {
                idle.Run(32, 15);
                idle.Start(3200, 15);
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                long idleStart = Stopwatch.GetTimestamp();
                Thread.Sleep(2500);
                process.Refresh();
                Console.WriteLine($"idle CPU ms={(process.TotalProcessorTime - cpu).TotalMilliseconds:F3} wall ms={Stopwatch.GetElapsedTime(idleStart).TotalMilliseconds:F1}");
                Console.WriteLine($"long-wait scheduler bytes={LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes}");
                idle.Drain();
                Console.WriteLine($"3200..3215 ms lateness p99 ms={idle.LastP99():F3}");
            }
            for (int i = 0; i < 8; i++) fixture.Run(64, 15);
            Console.WriteLine($"64..79 ms lateness p99 ms={fixture.P99():F3}");
            long start = Stopwatch.GetTimestamp();
            const int shortBatches = 512;
            for (int i = 0; i < shortBatches; i++) fixture.Run(1, 0);
            Console.WriteLine($"1 ms waits/second={shortBatches * 256 / Stopwatch.GetElapsedTime(start).TotalSeconds:F0}");
            Console.WriteLine($"scheduler bytes={LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes}");
        }
        LuminTaskSource.Trim();
        Console.WriteLine($"trimmed scheduler bytes={LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes}");
        break;
    default: throw new ArgumentException(args[0]);
}

static async LuminTask<int> Echo(LuminTask<int> input) => await input;

static void MeasureRunnerBatches(int width)
{
    var inputs = new ulong[width];
    var jobs = new LuminTask<int>[width];
    long Batch()
    {
        for (int i = 0; i < width; i++) LuminTaskSource.Rent<int>(out inputs[i]);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < width; i++) jobs[i] = Echo(LuminTaskSource.ToTask<int>(inputs[i]));
        long bindBytes = GC.GetAllocatedBytesForCurrentThread() - start;
        for (int i = 0; i < width; i++)
        {
            LuminTaskSource.SetResult(inputs[i], i);
            if (jobs[i].GetResult() != i) throw new InvalidOperationException();
        }
        return bindBytes;
    }

    LuminTaskSource.Trim();
    Batch(); // Prime slot pages and compile the exact state machine before counting allocation.
    int budget = LuminTaskIdleCache.MaxIdleObjectBytes;
    LuminTaskIdleCache.MaxIdleObjectBytes = 0;
    LuminTaskIdleCache.MaxIdleObjectBytes = budget;
    long cold = Batch();
    for (int i = 0; i < 32; i++) Batch();
    long warm = 0;
    for (int i = 0; i < 128; i++) warm += Batch();
    var storage = LuminTaskSource.GetStorageStatistics();
    if (storage.ActiveSlots != 0 || LuminTaskIdleCache.RetainedBytes > budget)
        throw new InvalidOperationException("Runner batch did not drain within its idle budget.");
    Console.WriteLine(FormattableString.Invariant(
        $"width={width} emptyCache={cold / (double)width:F3} warm={warm / (128.0 * width):F3} B/bind idleCharge={LuminTaskIdleCache.RetainedBytes} B"));
}

static void MeasureAdapters(int count, bool useSchedulingContext)
{
    var tasks = new LuminTask[count];
    var typed = new LuminTask<int>[count];
    var values = new ValueTask[count];
    var typedValues = new ValueTask<int>[count];
    var handles = new ulong[count];
    var typedHandles = new ulong[count];
    for (int i = 0; i < count; i++)
    {
        tasks[i] = LuminTaskSource.Create(out handles[i]);
        typed[i] = LuminTaskSource.Create<int>(out typedHandles[i]);
    }
    Action noop = static () => { };
    long start = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < count; i++) values[i] = tasks[i].AsValueTask();
    long split = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < count; i++) typedValues[i] = typed[i].AsValueTask();
    long end = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < count; i++)
    {
        values[i].ConfigureAwait(useSchedulingContext).GetAwaiter().UnsafeOnCompleted(noop);
        typedValues[i].ConfigureAwait(useSchedulingContext).GetAwaiter().UnsafeOnCompleted(noop);
    }
    long registration = GC.GetAllocatedBytesForCurrentThread() - end;
    for (int i = 0; i < count; i++)
    {
        LuminTaskSource.SetResult(handles[i]);
        LuminTaskSource.SetResult(typedHandles[i], i);
        values[i].GetAwaiter().GetResult();
        if (typedValues[i].Result != i) throw new InvalidOperationException();
    }
    Console.WriteLine($"N={count} useSchedulingContext={useSchedulingContext} pending void={(split - start) / (double)count:F2} typed={(end - split) / (double)count:F2} B/adapter, registration incl. lazy slot columns={registration / (2.0 * count):F2} B");
}

sealed class DelayBatch : IDisposable
{
    private readonly CountdownEvent _done = new(0);
    private readonly Action[] _callbacks;
    private readonly long[] _due;
    private readonly LuminTask[] _tasks;
    private readonly double[] _samples;
    private int _window;

    public DelayBatch(int width)
    {
        _callbacks = new Action[width];
        _tasks = new LuminTask[width];
        _due = new long[width];
        _samples = new double[8 * width];
        for (int i = 0; i < width; i++)
        {
            int index = i;
            _callbacks[i] = () =>
            {
                _samples[_window * width + index] = (Stopwatch.GetTimestamp() - _due[index]) * 1000.0 / Stopwatch.Frequency;
                _done.Signal();
            };
        }
    }

    public void Start(int milliseconds, int spreadMask)
    {
        _done.Reset(_tasks.Length);
        for (int i = 0; i < _tasks.Length; i++)
        {
            int duration = milliseconds + (i & spreadMask);
            _due[i] = Stopwatch.GetTimestamp() + duration * Stopwatch.Frequency / 1000;
            _tasks[i] = LuminTask.Delay(duration);
            _tasks[i].UnsafeOnCompleted(_callbacks[i]);
        }
    }

    public void Drain()
    {
        if (!_done.Wait(10000)) throw new TimeoutException();
        foreach (var task in _tasks) task.GetResult();
        _window = (_window + 1) % 8;
    }

    public void Run(int milliseconds, int spreadMask) { Start(milliseconds, spreadMask); Drain(); }
    public double LastP99()
    {
        int offset = ((_window + 7) % 8) * _tasks.Length;
        Array.Sort(_samples, offset, _tasks.Length);
        return _samples[offset + (int)Math.Ceiling(_tasks.Length * .99) - 1];
    }
    public double P99() { Array.Sort(_samples); return _samples[(int)Math.Ceiling(_samples.Length * .99) - 1]; }
    public void Dispose() => _done.Dispose();
}
