using System.Diagnostics;
using System.Numerics;

namespace LuminThread.Benchmarks;

internal sealed class MatrixWorkload : IDisposable
{
    private readonly Barrier _barrier;
    private readonly Lane[] _lanes;
    private long _deadline;
    private bool _stop;

    public MatrixWorkload(MatrixOptions options)
    {
        _barrier = new Barrier(options.Workers + 1);
        _lanes = Enumerable.Range(0, options.Workers).Select(_ => new Lane(this, options)).ToArray();
    }

    public WindowSample RunWindow(int seconds)
    {
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long start = Stopwatch.GetTimestamp();
        _deadline = start + seconds * Stopwatch.Frequency;
        _barrier.SignalAndWait();
        _barrier.SignalAndWait();
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        bytes = GC.GetTotalAllocatedBytes(precise: true) - bytes;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;

        var histogram = new LatencyHistogram();
        long operations = 0;
        foreach (var lane in _lanes)
        {
            if (lane.Error != null) throw new InvalidOperationException("Benchmark worker failed.", lane.Error);
            operations += lane.Operations;
            histogram.Merge(lane.Latency);
        }
        return new WindowSample(0, elapsed, operations, operations / elapsed, histogram.Count,
            histogram.Percentile(.50), histogram.Percentile(.95), histogram.Percentile(.99),
            histogram.Percentile(.999), histogram.MaxNs, bytes, (double)bytes / operations,
            gen0, gen1, gen2, MatrixRunner.Storage());
    }

    public void Dispose()
    {
        _stop = true;
        _barrier.SignalAndWait();
        foreach (var lane in _lanes) lane.Dispose();
        _barrier.Dispose();
    }

    private readonly record struct Payload(int Sequence, object Owner);

    private sealed class Lane : IDisposable
    {
        private readonly MatrixWorkload _owner;
        private readonly MatrixOptions _options;
        private readonly object _payloadOwner = new();
        private readonly Thread _worker;
        private readonly Thread? _producer;
        private readonly AutoResetEvent? _requested, _published;
        private readonly LuminTask<Payload>[] _tasks;
        private readonly ulong[] _handles;
        private bool _done;
        private Exception? _producerError;

        public long Operations { get; private set; }
        public LatencyHistogram Latency { get; } = new();
        public Exception? Error { get; private set; }

        public Lane(MatrixWorkload owner, MatrixOptions options)
        {
            _owner = owner;
            _options = options;
            _tasks = new LuminTask<Payload>[options.Burst];
            _handles = new ulong[options.Burst];
            if (options.Workload == "handoff")
            {
                _requested = new(false);
                _published = new(false);
                _producer = Start(Produce);
            }
            _worker = Start(Work);
        }

        private static Thread Start(ThreadStart entry)
        {
            var thread = new Thread(entry) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private void Work()
        {
            while (true)
            {
                _owner._barrier.SignalAndWait();
                if (_owner._stop) return;
                Operations = 0;
                Latency.Reset();
                try
                {
                    int untilSample = 0, nextSample = 0;
                    do
                    {
                        if (untilSample-- == 0)
                        {
                            Batch(nextSample);
                            untilSample = _options.SampleEvery - 1;
                            nextSample = (nextSample + 1) % _tasks.Length;
                        }
                        else Batch(-1);
                        Operations += _tasks.Length;
                    } while (Stopwatch.GetTimestamp() < _owner._deadline);
                }
                catch (Exception error) { Error = error; }
                finally { _owner._barrier.SignalAndWait(); }
            }
        }

        private void Batch(int sampleIndex)
        {
            long started = 0;
            for (int i = 0; i < _tasks.Length; i++)
            {
                if (i == sampleIndex) started = Stopwatch.GetTimestamp();
                var task = LuminTaskSource.Create<Payload>(out _handles[i]);
                _tasks[i] = _producer == null ? task : AwaitPayload(task);
            }
            if (_producer == null) CompleteBatch();
            else
            {
                _requested!.Set();
                if (!_published!.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("Producer did not publish.");
                if (_producerError != null) throw new InvalidOperationException("Producer failed.", _producerError);
            }
            for (int i = 0; i < _tasks.Length; i++)
            {
                var payload = _tasks[i].GetResult();
                if (i == sampleIndex) Latency.Add(Stopwatch.GetTimestamp() - started);
                if (payload.Sequence != i || !ReferenceEquals(payload.Owner, _payloadOwner))
                    throw new InvalidOperationException("A completed payload was corrupted.");
                _tasks[i] = default;
                _handles[i] = default;
            }
        }

        private void Produce()
        {
            while (_requested!.WaitOne())
            {
                if (_done) return;
                try { CompleteBatch(); }
                catch (Exception error) { _producerError = error; }
                finally { _published!.Set(); }
            }
        }

        private void CompleteBatch()
        {
            for (int i = 0; i < _handles.Length; i++)
                if (!LuminTaskSource.SetResult(_handles[i], new Payload(i, _payloadOwner)))
                    throw new InvalidOperationException("The producer lost ownership.");
        }

        private static async LuminTask<Payload> AwaitPayload(LuminTask<Payload> task) => await task;

        public void Dispose()
        {
            _worker.Join();
            if (_producer == null) return;
            _done = true;
            _requested!.Set();
            if (_producer.Join(TimeSpan.FromSeconds(30)))
            {
                _requested.Dispose();
                _published!.Dispose();
            }
        }
    }
}

internal sealed class LatencyHistogram
{
    // 16 subdivisions per power of two bound quantile rounding to the bucket width.
    private readonly long[] _bins = new long[64 * 16];
    private long _max;
    public long Count { get; private set; }
    public double MaxNs => ToNs(_max);

    public void Add(long ticks)
    {
        int power = BitOperations.Log2((ulong)Math.Max(1, ticks));
        long leading = 1L << power;
        int sub = power >= 4 ? (int)((ticks - leading) >> (power - 4)) : (int)((ticks - leading) << (4 - power));
        _bins[power * 16 + Math.Max(0, sub)]++;
        Count++;
        _max = Math.Max(_max, ticks);
    }

    public double Percentile(double fraction)
    {
        if (Count == 0) return 0;
        long rank = (long)Math.Ceiling(fraction * Count);
        for (int i = 0; i < _bins.Length; i++)
        {
            rank -= _bins[i];
            if (rank > 0) continue;
            int power = i / 16, sub = i % 16;
            double upper = Math.ScaleB(1d + (sub + 1) / 16d, power);
            return ToNs(Math.Min(_max, Math.Ceiling(upper) - 1));
        }
        throw new InvalidOperationException("Invalid latency histogram.");
    }

    public void Merge(LatencyHistogram other)
    {
        for (int i = 0; i < _bins.Length; i++) _bins[i] += other._bins[i];
        Count += other.Count;
        _max = Math.Max(_max, other._max);
    }

    public void Reset()
    {
        Array.Clear(_bins);
        Count = 0;
        _max = 0;
    }

    private static double ToNs(double ticks) => ticks * (1e9 / Stopwatch.Frequency);
}
